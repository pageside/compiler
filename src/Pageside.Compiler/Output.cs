using System.Globalization;
using System.Text;

namespace Pageside.Compiler;

/// <summary>What is written, and where each part of it comes from.</summary>
public sealed class Output
{
    private const string Digits = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _mappings = new();
    private readonly List<(string Name, string Source)> _sources = [];
    private int[] _lines = [];
    private string _source = "";
    private int _column, _lastColumn, _lastFile, _lastLine, _lastSourceColumn, _file = -1;
    private bool _isFirstOnLine = true;

    public int Length => _text.Length;

    /// <summary>What is copied from now on comes from this file.</summary>
    public void From(string name, string source)
    {
        (_file, _source) = (_sources.FindIndex(s => s.Name == name && ReferenceEquals(s.Source, source)), source);
        if (_file < 0)
        {
            _file = _sources.Count;
            _sources.Add((name, source));
        }

        var lines = new List<int> { 0 };
        for (var i = source.IndexOf('\n'); i >= 0; i = source.IndexOf('\n', i + 1))
        {
            lines.Add(i + 1);
        }

        _lines = [.. lines];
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
        var line = Array.BinarySearch(_lines, position);
        line = line < 0 ? ~line - 1 : line;
        Map(line, position - _lines[line]);
    }

    /// <summary>Copies a part of the source.</summary>
    public void Copy(int start, int end)
    {
        if (start >= end)
        {
            return;
        }

        _text.Append(_source, start, end - start);
        var line = Array.BinarySearch(_lines, start);
        line = line < 0 ? ~line - 1 : line;
        while (true)
        {
            Map(line, start - _lines[line]);
            var next = line + 1 < _lines.Length ? _lines[line + 1] : int.MaxValue;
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
            .Append("],\"sourcesContent\":[").AppendJoin(',', _sources.Select(s => Text.Quote(s.Source)))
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
        : c is 0x1885 or 0x1886 or 0x2118 or 0x212e or 0x309b or 0x309c;

    /// <summary>Whether a character can come later in a name.</summary>
    public static bool IsNamePart(int c) => IsNameStart(c) || (c < 128 ? c is >= '0' and <= '9' : c is 0x200c or 0x200d or 0xb7 or 0x387 or 0x19da or 0x30fb or 0xff65 or (>= 0x1369 and <= 0x1371)
        || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation);

    public static bool IsIdentifier(string text) =>
        text.Length > 0 && text[0] is not (>= '0' and <= '9') && text.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '$');
}

/// <summary>Writes a file with parts of it changed. What isn't changed is copied as it is.</summary>
internal sealed class Rewriter(string source, Output output)
{
    private readonly record struct Edit(int Start, int End, string? With, Action? Write, int Order);

    private readonly List<Edit> _edits = [];
    private bool _isSorted = true;

    // The change that is being written now.
    private int _current = -1;

    public string Source => source;

    public Output Output => output;

    public void Replace(int start, int end, string with) => Add(new(start, end, with, null, _edits.Count));

    /// <summary>
    /// The action can copy what is inside, with the changes that are there. It can also copy all of it. Then the changes of the same part
    /// that were added after this one are used.
    /// </summary>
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

        var isAll = _current >= 0 && start < end && _edits[_current] is var outer && outer.Start == start && outer.End == end;
        var position = start;
        for (var i = isAll ? _current + 1 : low; i < _edits.Count; i++)
        {
            var edit = _edits[i];
            if (edit.Start >= end && (edit.Start != end || edit.End != end || edit.Start == start || isAll))
            {
                break;
            }

            if (edit.Start < position || edit.End > end)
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
                var before = _current;
                _current = i;
                edit.Write!();
                _current = before;
            }
        }

        output.Copy(position, end);
    }
}
