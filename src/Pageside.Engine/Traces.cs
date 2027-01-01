using System.Reflection;
using System.Text;

namespace Pageside.Engine;

/// <summary>Where a function that is running has come. Each has one, after the one of the function that called it, in memory that belongs to the realm.</summary>
public struct Spot
{
    /// <summary>Where in the source it is.</summary>
    public int Position;

    /// <summary>Which of the scripts in the process it is in.</summary>
    public int Script;
}

/// <summary>
/// Knows where in the source of a script things are, so that errors can tell. The script has it with it in a short form, and it is only read when there is an error.
/// </summary>
internal sealed class Traces
{
    /// <summary>The method in the script that gives the short form, and the field that says which script it is.</summary>
    public const string Places = "Places", Number = "Number";

    /// <summary>As many as Node shows.</summary>
    private const int Most = 10;

    private static readonly List<WeakReference<Type>> s_scripts = [];
    private static Stack<int> s_free = [];
    private static int s_most = 1000;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, Traces> s_read = [];

    private readonly string _file;
    private readonly int[] _lines;
    private readonly (int Start, int End, int Around, string Name)[] _functions;

    /// <summary>Gives a script that is loaded its number.</summary>
    public static void Add(Type script)
    {
        lock (s_scripts)
        {
            if (s_free.Count == 0 && s_scripts.Count >= s_most)
            {
                // Those that have left the memory aren't running, so others can have their numbers.
                s_free = new(Enumerable.Range(0, s_scripts.Count).Where(i => !s_scripts[i].TryGetTarget(out _)));
                s_most = Math.Max(s_most, (s_scripts.Count - s_free.Count) * 2);
            }

            if (s_free.TryPop(out var number))
            {
                s_scripts[number].SetTarget(script);
            }
            else
            {
                number = s_scripts.Count;
                s_scripts.Add(new(script));
            }

            script.GetField(Number)!.SetValue(null, number);
        }
    }

    /// <summary>Two bytes in each character. A number is in as many bytes as it needs, with seven bits in each.</summary>
    public static string Write(string source, List<FunctionScope> functions)
    {
        var bytes = new List<byte>();
        var ends = Enumerable.Range(0, source.Length).Where(i => source[i] == '\n').ToList();
        Add(ends.Count);
        var before = -1;
        foreach (var end in ends)
        {
            Add(end - before);
            before = end;
        }

        // Those that are around others come first.
        before = 0;
        foreach (var (function, i) in functions.Select((f, i) => (f, i)).Skip(1).OrderBy(f => f.f.Node.Start).ThenBy(f => -f.f.Node.End).ThenBy(f => f.i))
        {
            Add(i);
            Add(function.Node.Start - before);
            Add(function.Node.End - function.Node.Start);
            before = function.Node.Start;
        }

        bytes.Add(0);
        bytes.Add(0);
        return string.Create(bytes.Count / 2, bytes, (text, all) =>
        {
            for (var i = 0; i < text.Length; i++)
            {
                text[i] = (char)(all[i * 2] | all[i * 2 + 1] << 8);
            }
        });

        void Add(int number)
        {
            for (; number > 127; number >>= 7)
            {
                bytes.Add((byte)(number | 128));
            }

            bytes.Add((byte)number);
        }
    }

    private Traces(Type script)
    {
        _file = script.Assembly.GetName().Name!;
        var text = (string)script.GetMethod(Places)!.Invoke(null, null)!;
        var at = 0;
        _lines = new int[Read() + 1];
        for (var i = 1; i < _lines.Length; i++)
        {
            _lines[i] = _lines[i - 1] + Read();
        }

        var names = new Dictionary<int, string>();
        foreach (var method in script.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            var end = method.Name.LastIndexOf('_');
            if (end > 0 && int.TryParse(method.Name.AsSpan(end + 1), out var index))
            {
                names[index] = method.Name[..end] is not Emitter.NoName and var name ? name : "";
            }
        }

        var functions = new List<(int Start, int End, int Around, string Name)> { (0, int.MaxValue, -1, "") };
        var (start, around) = (0, 0);
        while (Read() is > 0 and var index)
        {
            start += Read();
            var end = start + Read();
            while (functions[around].End < end || functions[around].End <= start)
            {
                around = functions[around].Around;
            }

            functions.Add((start, end, around, names.GetValueOrDefault(index, "")));
            around = functions.Count - 1;
        }

        _functions = [.. functions];

        int Read()
        {
            var number = 0;
            for (var shift = 0; ; shift += 7)
            {
                var next = text[at / 2] >> at % 2 * 8 & 255;
                at++;
                number |= (next & 127) << shift;
                if (next < 128)
                {
                    return number;
                }
            }
        }
    }

    private void Write(int position, StringBuilder text)
    {
        var line = Array.BinarySearch(_lines, position);
        line = line < 0 ? ~line - 1 : line;
        var (first, last) = (0, _functions.Length - 1);
        while (first < last)
        {
            var middle = (first + last + 1) / 2;
            (first, last) = _functions[middle].Start <= position ? (middle, last) : (first, middle - 1);
        }

        while (_functions[first].End <= position)
        {
            first = _functions[first].Around;
        }

        var name = _functions[first].Name;
        text.Append("\n    at ").Append(name).Append(name.Length > 0 ? " (" : "").Append(_file).Append(':').Append(line + 1).Append(':').Append(position - _lines[line] + 1).Append(name.Length > 0 ? ")" : "");
    }

    /// <summary>Tells where the functions that are running have come, with the last one first.</summary>
    public static unsafe string Trace(Realm realm)
    {
        var text = new StringBuilder();
        var spot = realm.Spot;
        for (var i = 0; i < Most && spot > realm.FirstSpot; i++)
        {
            spot--;
            Type? script;
            lock (s_scripts)
            {
                s_scripts[spot->Script].TryGetTarget(out script);
            }

            if (script is not null)
            {
                s_read.GetValue(script, s => new(s)).Write(spot->Position, text);
            }
        }

        return text.ToString();
    }
}
