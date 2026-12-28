using System.IO.Compression;

namespace Pageside.Engine;

/// <summary>What Unicode says about characters. It is read from Unicode.bin, which tools/unicode.cs makes.</summary>
internal static class Characters
{
    private static readonly Lazy<Dictionary<string, Property>> s_properties = new(Read);

    private static readonly Lazy<Dictionary<int, int>> s_folded = new(() => MappingOf("fold")), s_upper = new(() => MappingOf("upper")), s_lower = new(() => MappingOf("lower"));

    private static Dictionary<int, int> MappingOf(string name)
    {
        var all = new Dictionary<int, int>();
        foreach (var part in s_properties.Value[name].Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            // How far it is from the one before, that it is only one, and how far it is from there to what it becomes.
            var numbers = Decode(part);
            for (var (i, from) = (0, 0); i < numbers.Count; i += 3)
            {
                from += Signed(numbers[i]);
                all[from] = from + Signed(numbers[i + 2]);
            }
        }

        return all;
    }

    private static int Signed(int value) => value >> 1 ^ -(value & 1);

    private sealed class Property(string text)
    {
        private CharSet? _set;

        public string Text => text;

        public CharSet Set
        {
            get
            {
                if (_set is null)
                {
                    // How far it is to the next range, and how long that is.
                    var numbers = Decode(text);
                    var ranges = new (int, int)[numbers.Count / 2];
                    var next = 0;
                    for (var i = 0; i < ranges.Length; i++)
                    {
                        var from = next + numbers[i * 2];
                        ranges[i] = (from, from + numbers[i * 2 + 1]);
                        next = from + numbers[i * 2 + 1] + 2;
                    }

                    _set = CharSet.Of(ranges);
                }

                return _set;
            }
        }
    }

    private static Dictionary<string, Property> Read()
    {
        var all = new Dictionary<string, Property>();
        using var stream = new BrotliStream(typeof(Characters).Assembly.GetManifestResourceStream("Unicode.bin")!, CompressionMode.Decompress);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine()?.Split('\t') is [var names, var text])
        {
            var property = new Property(text);
            foreach (var name in names.Split(','))
            {
                all[name] = property;
            }
        }

        return all;
    }

    // Base 64, where the first bits say how many characters a number has.
    private static List<int> Decode(string text)
    {
        var numbers = new List<int>();
        for (var i = 0; i < text.Length;)
        {
            var first = Value(text[i++]);
            var (number, more) = first < 32 ? (first, 0) : first < 48 ? (first & 15, 1) : first < 56 ? (first & 7, 2) : (first & 7, 3);
            for (; more > 0; more--)
            {
                number = number << 6 | Value(text[i++]);
            }

            numbers.Add(number);
        }

        return numbers;

        static int Value(char c) => c switch { >= 'A' and <= 'Z' => c - 'A', >= 'a' and <= 'z' => c - 'a' + 26, >= '0' and <= '9' => c - '0' + 52, '-' => 62, _ => 63 };
    }

    /// <summary>What a character becomes when case doesn't matter.</summary>
    public static int Fold(int c) => c < 128 ? c is >= 'A' and <= 'Z' ? c + 32 : c : s_folded.Value.GetValueOrDefault(c, c);

    // What .NET knows doesn't have to be read, and it has the most common ones right.
    private const int WellKnown = 0x180;

    public static int ToUpper(int c) => c < WellKnown ? char.ToUpperInvariant((char)c) : s_upper.Value.GetValueOrDefault(c, c);

    public static int ToLower(int c) => c < WellKnown ? char.ToLowerInvariant((char)c) : s_lower.Value.GetValueOrDefault(c, c);

    /// <summary>What \p{…} means, or nothing if there is no such property.</summary>
    public static CharSet? PropertyOf(string name)
    {
        switch (name)
        {
            case "Any": return CharSet.All;
            case "ASCII": return CharSet.Of((0, 127));
            case "Assigned": return PropertyOf("gc=Cn")!.Inverted();
            case "fold" or "upper" or "lower" or ['*', ..]: return null;
        }

        name = name.Replace("General_Category=", "gc=").Replace("Script=", "sc=").Replace("Script_Extensions=", "scx=");
        var all = s_properties.Value;
        return all.TryGetValue(name, out var property) || all.TryGetValue($"gc={name}", out property) ? property.Set : null;
    }

    /// <summary>The texts that a property such as RGI_Emoji has.</summary>
    public static string[]? TextsOf(string name) => s_properties.Value.TryGetValue('*' + name, out var property) ? property.Text.Split(' ') : null;
}
