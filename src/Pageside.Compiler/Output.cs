using System.Globalization;
using System.Text;

namespace Pageside.Compiler;

/// <summary>A file that something comes from, and what a source map needs to know about it.</summary>
internal sealed class SourceFile(string name, string text)
{
    private int[]? _lines;
    private string? _quoted;

    public string Name => name;

    public string Content => text;

    /// <summary>Where each line starts.</summary>
    public int[] Lines => _lines ??= FindLines();

    /// <summary>The text as it is in a source map.</summary>
    public string Quoted => _quoted ??= Text.Quote(text);

    private int[] FindLines()
    {
        var lines = new List<int> { 0 };
        for (var i = text.IndexOf('\n'); i >= 0; i = text.IndexOf('\n', i + 1))
        {
            lines.Add(i + 1);
        }

        return [.. lines];
    }
}

/// <summary>A part of a translated file that is copied from the source, or that only stands for something there if it has no length.</summary>
internal readonly record struct Piece(int At, int From, int Length);

/// <summary>What is written, and where each part of it comes from.</summary>
public sealed class Output
{
    private const string Digits = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _mappings = new();
    private readonly List<SourceFile> _sources = [];
    private readonly List<Piece> _pieces = [];
    private SourceFile _source = new("", "");
    private string? _translated;
    private Piece[] _from = [];
    private int _column, _lastColumn, _lastFile, _lastLine, _lastSourceColumn, _file = -1;
    private bool _isFirstOnLine = true;

    public int Length => _text.Length;

    /// <summary>The parts that come from the source, in order.</summary>
    internal Piece[] Pieces => [.. _pieces];

    /// <summary>What is copied from now on comes from this file.</summary>
    public void From(string name, string source) =>
        From(_sources.Find(s => s.Name == name && ReferenceEquals(s.Content, source)) ?? new(name, source));

    /// <param name="source">The file as somebody wrote it.</param>
    /// <param name="translated">What has been made of it. Then this is what is copied.</param>
    /// <param name="pieces">The parts of it that come from the source.</param>
    internal void From(SourceFile source, string? translated = null, Piece[]? pieces = null)
    {
        (_source, _translated, _from, _file) = (source, translated, pieces ?? [], _sources.IndexOf(source));
        if (_file < 0)
        {
            _file = _sources.Count;
            _sources.Add(source);
        }
    }

    /// <summary>Writes something that isn't in the source.</summary>
    public Output Write(string text)
    {
        _text.Append(text);
        var line = text.LastIndexOf('\n');
        if (line < 0)
        {
            _column += text.Length;
            return this;
        }

        _mappings.Append(';', text.AsSpan().Count('\n'));
        (_column, _lastColumn, _isFirstOnLine) = (text.Length - line - 1, 0, true);
        return this;
    }

    /// <summary>What is written next comes from here in the source.</summary>
    public void At(int position)
    {
        _pieces.Add(new(_text.Length, position, 0));
        var line = LineOf(position);
        Map(line, position - _source.Lines[line]);
    }

    /// <summary>Copies a part of the source.</summary>
    public void Copy(int start, int end)
    {
        if (_translated is null)
        {
            CopySource(start, end);
            return;
        }

        if (start >= end)
        {
            return;
        }

        // The first piece that ends after the start.
        var (low, high) = (0, _from.Length);
        while (low < high)
        {
            var middle = (low + high) / 2;
            (low, high) = _from[middle].At + _from[middle].Length < start ? (middle + 1, high) : (low, middle);
        }

        for (; low < _from.Length && _from[low].At < end; low++)
        {
            var (at, from, length) = _from[low];
            if (at > start)
            {
                Write(_translated[start..at]);
                start = at;
            }

            if (length == 0 && at == start)
            {
                At(from);
            }
            else if (at + length > start)
            {
                var stop = Math.Min(at + length, end);
                CopySource(from + start - at, from + stop - at);
                start = stop;
            }
        }

        Write(_translated[start..end]);
    }

    private void CopySource(int start, int end)
    {
        if (start >= end)
        {
            return;
        }

        _pieces.Add(new(_text.Length, start, end - start));
        _text.Append(_source.Content, start, end - start);
        var lines = _source.Lines;
        var line = LineOf(start);
        while (true)
        {
            Map(line, start - lines[line]);
            var next = line + 1 < lines.Length ? lines[line + 1] : int.MaxValue;
            if (next > end)
            {
                _column += end - start;
                return;
            }

            _mappings.Append(';');
            (_column, _lastColumn, _isFirstOnLine, start) = (0, 0, true, next);
            line++;
            if (start == end)
            {
                return;
            }
        }
    }

    private int LineOf(int position)
    {
        var line = Array.BinarySearch(_source.Lines, position);
        return line < 0 ? ~line - 1 : line;
    }

    private void Map(int line, int column)
    {
        if (!_isFirstOnLine)
        {
            _mappings.Append(',');
        }

        Number(_column - _lastColumn);
        Number(_file - _lastFile);
        Number(line - _lastLine);
        Number(column - _lastSourceColumn);
        (_lastColumn, _lastFile, _lastLine, _lastSourceColumn, _isFirstOnLine) = (_column, _file, line, column, false);
    }

    private void Number(int value)
    {
        var rest = value < 0 ? -value << 1 | 1 : value << 1;
        do
        {
            var digit = rest & 31;
            rest >>= 5;
            _mappings.Append(Digits[rest > 0 ? digit | 32 : digit]);
        }
        while (rest > 0);
    }

    public override string ToString() => _text.ToString();

    /// <param name="linesBefore">How many lines are put before what is written here.</param>
    public string Map(int linesBefore = 0)
    {
        var map = new StringBuilder("{\"version\":3,\"sources\":[").AppendJoin(',', _sources.Select(s => Text.Quote(s.Name)))
            .Append("],\"sourcesContent\":[").AppendJoin(',', _sources.Select(s => s.Quoted))
            .Append("],\"names\":[],\"mappings\":\"").Append(';', linesBefore).Append(_mappings).Append("\"}");
        return map.ToString();
    }
}

internal static class Text
{
    /// <summary>A string as it is written in JavaScript and JSON.</summary>
    public static string Quote(string text)
    {
        if (text.AsSpan().IndexOfAnyInRange('\0', '\u001f') < 0 && text.AsSpan().IndexOfAny("\"\\\u2028\u2029") < 0)
        {
            return $"\"{text}\"";
        }

        var quoted = new StringBuilder("\"", text.Length + 16);
        foreach (var c in text)
        {
            _ = c switch
            {
                '"' => quoted.Append("\\\""),
                '\\' => quoted.Append("\\\\"),
                '\n' => quoted.Append("\\n"),
                '\r' => quoted.Append("\\r"),
                '\t' => quoted.Append("\\t"),
                < ' ' or '\u2028' or '\u2029' => quoted.Append($"\\u{(int)c:x4}"),
                _ => quoted.Append(c),
            };
        }

        return quoted.Append('"').ToString();
    }

    /// <summary>Whether a name can begin with a character. It is a whole one, and not a half of one.</summary>
    public static bool IsNameStart(int c) => c < 128 ? c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_' or '$'
        : c <= 0xffff && char.IsSurrogate((char)c) ? false
        : CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter
            or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber ? c is not 0x2e2f
        : c is 0x1885 or 0x1886 or 0x2118 or 0x212e or 0x309b or 0x309c || IsNewStart(c);

    /// <summary>Whether a character can come later in a name.</summary>
    public static bool IsNamePart(int c) => IsNameStart(c) || (c < 128 ? c is >= '0' and <= '9' : c is 0x200c or 0x200d or 0xb7 or 0x387 or 0x19da or 0x30fb or 0xff65 or (>= 0x1369 and <= 0x1371)
        || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation
        || IsNewPart(c));

    // What came with Unicode 17, which .NET 10 doesn't know about. A test compares all characters with what regular expressions in the engine know.
    private static bool IsNewStart(int c) => c is 0x88f or 0xc5c or 0xcdc or (>= 0xa7ce and <= 0xa7cf) or 0xa7d2 or 0xa7d4 or 0xa7f1 or (>= 0x10940 and <= 0x10959)
        or (>= 0x10ec5 and <= 0x10ec7) or (>= 0x11db0 and <= 0x11ddb) or (>= 0x16ea0 and <= 0x16eb8) or (>= 0x16ebb and <= 0x16ed3)
        or (>= 0x16ff2 and <= 0x16ff6) or (>= 0x187f8 and <= 0x187ff) or (>= 0x18d09 and <= 0x18d1e) or (>= 0x18d80 and <= 0x18df2)
        or (>= 0x1e6c0 and <= 0x1e6de) or (>= 0x1e6e0 and <= 0x1e6e2) or (>= 0x1e6e4 and <= 0x1e6e5) or (>= 0x1e6e7 and <= 0x1e6ed)
        or (>= 0x1e6f0 and <= 0x1e6f4) or (>= 0x1e6fe and <= 0x1e6ff) or (>= 0x2b73a and <= 0x2b73f) or (>= 0x2cea2 and <= 0x2cead)
        or (>= 0x323b0 and <= 0x33479);

    private static bool IsNewPart(int c) => c is (>= 0x1acf and <= 0x1add) or (>= 0x1ae0 and <= 0x1aeb) or (>= 0x10efa and <= 0x10efb) or (>= 0x11b60 and <= 0x11b67)
        or (>= 0x11de0 and <= 0x11de9) or 0x1e6e3 or 0x1e6e6 or (>= 0x1e6ee and <= 0x1e6ef) or 0x1e6f5;

    public static bool IsIdentifier(string text) =>
        text.Length > 0 && text[0] is not (>= '0' and <= '9') && text.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '$');
}

/// <summary>Writes a file with parts of it changed. What isn't changed is copied as it is.</summary>
internal sealed class Rewriter(string source, Output output)
{
    private readonly record struct Edit(int Start, int End, string? With, Action? Write, int Order);

    private readonly List<Edit> _edits = [];
    private bool _isSorted = true;

    public string Source => source;

    public Output Output => output;

    public void Replace(int start, int end, string with) => Add(new(start, end, with, null, _edits.Count));

    /// <summary>The action can copy what is inside, with the changes that are there.</summary>
    public void Replace(int start, int end, Action write) => Add(new(start, end, null, write, _edits.Count));

    private void Add(Edit edit)
    {
        _edits.Add(edit);
        _isSorted = false;
    }

    public void Copy(Node node) => Copy(node.Start, node.End);

    public void Copy(int start, int end)
    {
        if (!_isSorted)
        {
            // What is added comes before what is changed, and what is around something before what is in it.
            _edits.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start)
                : a.Start == a.End != (b.Start == b.End) ? (a.Start == a.End ? -1 : 1)
                : a.End != b.End ? b.End.CompareTo(a.End) : a.Order.CompareTo(b.Order));
            _isSorted = true;
        }

        var (low, high) = (0, _edits.Count);
        while (low < high)
        {
            var middle = (low + high) / 2;
            (low, high) = _edits[middle].Start < start ? (middle + 1, high) : (low, middle);
        }

        var position = start;
        for (var i = low; i < _edits.Count; i++)
        {
            var edit = _edits[i];
            if (edit.Start >= end && (edit.Start != end || edit.End != end || edit.Start == start))
            {
                break;
            }

            if (edit.Start < position)
            {
                continue;
            }

            output.Copy(position, edit.Start);
            position = edit.End;
            if (edit.With is not null)
            {
                output.Write(edit.With);
            }
            else
            {
                edit.Write!();
            }
        }

        output.Copy(position, end);
    }
}
