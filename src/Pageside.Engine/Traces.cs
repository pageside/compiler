using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Pageside.Compiler;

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
/// Knows where in the source of a script things are, so that errors can tell, and what the code of a function is. The script has it with it in a short form, and it is only
/// read when there is an error or somebody asks for the code.
/// </summary>
internal sealed class Traces
{
    /// <summary>The methods in the script that give the short form and the source, and the field that says which script it is.</summary>
    public const string Places = "Places", Source = "Source", Number = "Number";

    /// <summary>As many as Node shows.</summary>
    private const int Most = 10;

    private static readonly List<WeakReference<Type>> s_scripts = [];
    private static Stack<int> s_free = [];
    private static int s_most = 1000;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, Traces> s_read = [];

    private readonly string _file;
    private readonly int[] _lines;
    private readonly (int Start, int End, int Around, string Name)[] _functions;

    // Where the code of each function and class is, and all of the code while somebody asks for it.
    private readonly Dictionary<int, (int Start, int End)> _written = [];
    private readonly WeakReference<string?> _source = new(null);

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
    /// <param name="classes">Those without a constructor, which have no function there.</param>
    public static string Write(string source, List<FunctionScope> functions, List<Node> classes)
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
        foreach (var function in functions.Skip(1).OrderBy(f => f.Node.Start).ThenBy(f => -f.Node.End).ThenBy(f => f.Index))
        {
            Add(function.Index);
            Add(function.Node.Start - before);
            Add(function.Node.End - function.Node.Start);
            before = function.Node.Start;
        }

        // The code of some begins somewhere else, such as at the name of a method.
        Add(0);
        var others = functions.Skip(1).Where(f => f.Written != (f.Node.Start, f.Node.End)).Select(f => (f.Index, f.Written));
        foreach (var (index, (start, end)) in others.Concat(classes.Select((c, i) => (functions.Count + i, (c.Start, c.End)))))
        {
            Add(index);
            Add(start);
            Add(end - start);
        }

        Add(0);
        return Join(bytes.ToArray());

        void Add(int number)
        {
            for (; number > 127; number >>= 7)
            {
                bytes.Add((byte)(number | 128));
            }

            bytes.Add((byte)number);
        }
    }

    // A text in .NET can have anything in it, so there is room for two bytes in each character.
    private static string Join(ReadOnlySpan<byte> bytes)
    {
        var text = new char[(bytes.Length + 1) / 2];
        bytes.CopyTo(MemoryMarshal.AsBytes(text.AsSpan()));
        return new(text);
    }

    /// <summary>Makes the source of a script small, which is usually to a sixth or an eighth. The first byte says what the rest is in.</summary>
    public static string Pack(string source)
    {
        // UTF-8 is the smaller one, but it can't have one half of a pair.
        var bytes = Encoding.UTF8.GetBytes(source);
        var isWhole = Encoding.UTF8.GetString(bytes) == source;
        using var packed = new MemoryStream();
        packed.WriteByte(isWhole ? (byte)0 : (byte)1);
        using (var packer = new BrotliStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            packer.Write(isWhole ? bytes : MemoryMarshal.AsBytes(source.AsSpan()));
        }

        return Join(packed.GetBuffer().AsSpan(0, (int)packed.Length));
    }

    private static string Unpack(string text)
    {
        using var packed = new MemoryStream(MemoryMarshal.AsBytes(text.AsSpan()).ToArray());
        var isWhole = packed.ReadByte() == 0;
        using var packer = new BrotliStream(packed, CompressionMode.Decompress);
        using var source = new MemoryStream();
        packer.CopyTo(source);
        var bytes = source.GetBuffer().AsSpan(0, (int)source.Length);
        return isWhole ? Encoding.UTF8.GetString(bytes) : new(MemoryMarshal.Cast<byte, char>(bytes));
    }

    /// <summary>The code of a function or class as the script has it, or nothing if it isn't from a script.</summary>
    public static string? TextOf(int number, int index)
    {
        if (index == 0 || ScriptOf(number) is not { } script)
        {
            return null;
        }

        var traces = s_read.GetValue(script, s => new(s));
        if (!traces._source.TryGetTarget(out var source))
        {
            traces._source.SetTarget(source = Unpack((string)script.GetMethod(Source)!.Invoke(null, null)!));
        }

        var (start, end) = traces._written[index];
        return source[start..end];
    }

    private static Type? ScriptOf(int number)
    {
        lock (s_scripts)
        {
            return s_scripts[number].TryGetTarget(out var script) ? script : null;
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
            _written[index] = (start, end);
            around = functions.Count - 1;
        }

        while (Read() is > 0 and var index)
        {
            start = Read();
            _written[index] = (start, start + Read());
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
            if (ScriptOf(spot->Script) is { } script)
            {
                s_read.GetValue(script, s => new(s)).Write(spot->Position, text);
            }
        }

        return text.ToString();
    }
}
