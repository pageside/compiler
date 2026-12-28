using System.Globalization;
using System.Text;
using Text = Pageside.Compiler.Text;

namespace Pageside.Engine;

/// <summary>Characters, as ranges in order. In unicode mode they are code points, and otherwise UTF-16.</summary>
internal sealed class CharSet
{
    public const int Max = 0x10ffff;

    private readonly int[] _ranges;
    private readonly ulong _low, _high;

    /// <summary>The ranges, with the first and the last character of each.</summary>
    private CharSet(int[] ranges)
    {
        _ranges = ranges;
        for (var c = 0; c < 128; c++)
        {
            if (Search(c))
            {
                _ = c < 64 ? _low |= 1UL << c : _high |= 1UL << (c - 64);
            }
        }
    }

    public static readonly CharSet Empty = new([]), All = new([0, Max]);

    public ReadOnlySpan<int> Ranges => _ranges;

    public bool IsEmpty => _ranges.Length == 0;

    public static CharSet Of(params ReadOnlySpan<(int From, int To)> ranges)
    {
        var sorted = ranges.ToArray();
        Array.Sort(sorted);
        var merged = new List<int>();
        foreach (var (from, to) in sorted)
        {
            if (merged.Count > 0 && from <= merged[^1] + 1)
            {
                merged[^1] = Math.Max(merged[^1], to);
            }
            else
            {
                merged.Add(from);
                merged.Add(to);
            }
        }

        return merged.Count == 0 ? Empty : new([.. merged]);
    }

    public static CharSet Of(int c) => new([c, c]);

    /// <summary>All of these characters.</summary>
    public static CharSet Of(string characters) => Of([.. characters.Select(c => ((int)c, (int)c))]);

    public bool Contains(int c) => c < 64 ? (_low >> c & 1) != 0 : c < 128 ? (_high >> (c - 64) & 1) != 0 : Search(c);

    private bool Search(int c)
    {
        var (low, high) = (0, _ranges.Length / 2 - 1);
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (c < _ranges[middle * 2])
            {
                high = middle - 1;
            }
            else if (c > _ranges[middle * 2 + 1])
            {
                low = middle + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }

    private IEnumerable<(int, int)> Pairs()
    {
        for (var i = 0; i < _ranges.Length; i += 2)
        {
            yield return (_ranges[i], _ranges[i + 1]);
        }
    }

    public CharSet With(CharSet other) => IsEmpty ? other : other.IsEmpty ? this : Of([.. Pairs(), .. other.Pairs()]);

    public CharSet Inverted()
    {
        var ranges = new List<int>();
        var next = 0;
        foreach (var (from, to) in Pairs())
        {
            if (from > next)
            {
                ranges.Add(next);
                ranges.Add(from - 1);
            }

            next = to + 1;
        }

        if (next <= Max)
        {
            ranges.Add(next);
            ranges.Add(Max);
        }

        return new([.. ranges]);
    }

    public CharSet Without(CharSet other) => Inverted().With(other).Inverted();

    public CharSet And(CharSet other) => Inverted().With(other.Inverted()).Inverted();

    public bool Overlaps(int from, int to)
    {
        for (var i = 0; i < _ranges.Length; i += 2)
        {
            if (_ranges[i] <= to && _ranges[i + 1] >= from)
            {
                return true;
            }
        }

        return false;
    }

    public static readonly CharSet
        Digit = new(['0', '9']), Word = Of(('0', '9'), ('A', 'Z'), ('_', '_'), ('a', 'z')), Space = Of(Runtime.Whitespace), LineEnd = Of("\n\r\u2028\u2029");
}

/// <summary>Which characters that are the same when case doesn't matter.</summary>
internal static class Casing
{
    private static readonly Lazy<Dictionary<int, int[]>> s_upper = new(() => GroupsBy(Upper, char.MaxValue)), s_folded = new(() => GroupsBy(Characters.Fold, 0x1ffff));

    /// <summary>What stands for a character, and for all that are the same.</summary>
    public static int Canonical(int c, bool isUnicode) => isUnicode ? Characters.Fold(c) : Upper(c);

    // Some become more than one letter, and then they stay as they are. So do those that would become ASCII.
    private static int Upper(int c) => c < 128 ? c is >= 'a' and <= 'z' ? c - 32 : c
        : c > char.MaxValue || Realm.LongUpper.ContainsKey((char)c) || Characters.ToUpper(c) is var upper && upper < 128 ? c : upper;

    private static Dictionary<int, int[]> GroupsBy(Func<int, int> canonical, int last)
    {
        var groups = new Dictionary<int, List<int>>();
        for (var c = 0; c <= last; c++)
        {
            if (canonical(c) is var other && other != c)
            {
                if (!groups.TryGetValue(other, out var group))
                {
                    groups[other] = group = [other];
                }

                group.Add(c);
            }
        }

        return groups.ToDictionary(g => g.Key, g => g.Value.ToArray());
    }

    /// <summary>The set with everything that is the same as something in it.</summary>
    public static CharSet Close(CharSet set, bool isUnicode)
    {
        var more = new List<(int, int)>();
        var ranges = set.Ranges;
        if (ranges.Length == 0 || ranges[^1] < 128)
        {
            for (var c = 'a'; c <= 'z'; c++)
            {
                if (set.Contains(c) || set.Contains(c - 32))
                {
                    more.Add((c, c));
                    more.Add((c - 32, c - 32));
                    if (isUnicode && (c is 'k' or 's'))
                    {
                        more.Add(c == 'k' ? (0x212a, 0x212a) : (0x17f, 0x17f));
                    }
                }
            }
        }
        else
        {
            foreach (var group in (isUnicode ? s_folded : s_upper).Value.Values)
            {
                if (Array.Exists(group, set.Contains))
                {
                    more.AddRange(group.Select(c => (c, c)));
                }
            }
        }

        return more.Count == 0 ? set : set.With(CharSet.Of([.. more]));
    }
}

/// <summary>A part of a regular expression.</summary>
internal abstract record RegexNode
{
    public sealed record Char(int Code) : RegexNode;

    public sealed record Set(CharSet Characters) : RegexNode;

    public sealed record Sequence(List<RegexNode> Items) : RegexNode;

    public sealed record Choice(List<RegexNode> Items) : RegexNode;

    /// <summary>A group with a number.</summary>
    public sealed record Group(RegexNode Inner, int Number) : RegexNode;

    /// <summary>The groups inside are from First up to, but not with, Last.</summary>
    public sealed record Repeat(RegexNode Inner, int Min, int Max, bool IsGreedy, int First, int Last) : RegexNode;

    /// <summary>The same text as a group has got. If groups have the same name, it is the one that has got any.</summary>
    public sealed record Back(int[] Groups, bool IgnoresCase) : RegexNode;

    public sealed record Place(PlaceKind Kind, CharSet Word) : RegexNode;

    public sealed record Look(RegexNode Inner, bool IsBehind, bool IsNegative) : RegexNode;
}

internal enum PlaceKind { Start, End, LineStart, LineEnd, Boundary, NoBoundary }

/// <summary>Reads a regular expression as the standard says, with what browsers also allow.</summary>
internal sealed class RegexReader
{
    private const string Syntax = "^$\\.*+?()[]{}|";

    private readonly string _text;
    private readonly bool _isUnicode, _isSets;
    private readonly int _groupCount;
    private readonly bool _hasNames;

    /// <summary>For each named group, which alternatives it is in. Two can have the same name if they never both are used.</summary>
    private readonly List<(string Name, int Number, (int Choice, int Item)[] Path)> _named = [];
    private readonly List<(int Choice, int Item)> _path = [];
    private bool _ignoresCase, _isMultiline, _isDotAll;
    private int _position, _groups, _choices;

    private RegexReader(string text, string flags)
    {
        _text = text;
        (_ignoresCase, _isMultiline, _isDotAll, _isSets) = (flags.Contains('i'), flags.Contains('m'), flags.Contains('s'), flags.Contains('v'));
        _isUnicode = _isSets || flags.Contains('u');

        // The groups are counted first, because \2 can come before its group.
        var isInClass = false;
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '\\': i++; break;
                case '[': isInClass = true; break;
                case ']': isInClass = false; break;
                case '(' when !isInClass:
                    var isNamed = text.AsSpan(i).StartsWith("(?<") && i + 3 < text.Length && text[i + 3] is not ('=' or '!');
                    _groupCount += isNamed || i + 1 >= text.Length || text[i + 1] != '?' ? 1 : 0;
                    _hasNames |= isNamed;
                    break;
            }
        }
    }

    public static (RegexNode Node, int GroupCount, List<(string Name, int Number)> Names) Read(string text, string flags)
    {
        var reader = new RegexReader(text, flags);
        var node = reader.ReadChoice();
        if (reader._position < text.Length)
        {
            throw Wrong(text[reader._position] == ')' ? "Unmatched ')'" : "Unexpected character");
        }

        return (node, reader._groups, [.. reader._named.Select(n => (n.Name, n.Number))]);
    }

    private static FormatException Wrong(string message) => new(message);

    private bool Eat(char c)
    {
        if (_position < _text.Length && _text[_position] == c)
        {
            _position++;
            return true;
        }

        return false;
    }

    private bool Eat(string text)
    {
        if (string.CompareOrdinal(_text, _position, text, 0, text.Length) != 0)
        {
            return false;
        }

        _position += text.Length;
        return true;
    }

    private char Peek(int ahead = 0) => _position + ahead < _text.Length ? _text[_position + ahead] : '\0';

    private bool IsAtEnd => _position >= _text.Length;

    // One character, which is a code point in unicode mode.
    private int Next(bool isUnicode)
    {
        var c = _text[_position++];
        return isUnicode && char.IsHighSurrogate(c) && _position < _text.Length && char.IsLowSurrogate(_text[_position]) ? char.ConvertToUtf32(c, _text[_position++]) : c;
    }

    private RegexNode ReadChoice()
    {
        Runtime.EnsureStack();
        var items = new List<RegexNode>();
        var number = _choices++;
        do
        {
            _path.Add((number, items.Count));
            items.Add(ReadSequence());
            _path.RemoveAt(_path.Count - 1);
        }
        while (Eat('|'));

        return items.Count == 1 ? items[0] : new RegexNode.Choice(items);
    }

    private RegexNode ReadSequence()
    {
        var items = new List<RegexNode>();
        while (!IsAtEnd && Peek() is not ('|' or ')'))
        {
            var first = _groups;
            var node = ReadTerm(out var canRepeat);
            items.Add(ReadRepeat(node, canRepeat, first + 1));
        }

        return items.Count == 1 ? items[0] : new RegexNode.Sequence(items);
    }

    private RegexNode ReadRepeat(RegexNode node, bool canRepeat, int first)
    {
        int min, max;
        switch (Peek())
        {
            case '*': (min, max) = (0, int.MaxValue); _position++; break;
            case '+': (min, max) = (1, int.MaxValue); _position++; break;
            case '?': (min, max) = (0, 1); _position++; break;
            case '{':
                if (!TryReadCount(out min, out max))
                {
                    return _isUnicode ? throw Wrong("Incomplete quantifier") : node;
                }

                break;
            default:
                return node;
        }

        if (!canRepeat)
        {
            throw Wrong("Nothing to repeat");
        }

        return min > max ? throw Wrong("numbers out of order in {} quantifier") : new RegexNode.Repeat(node, min, max, !Eat('?'), first, _groups + 1);
    }

    private bool TryReadCount(out int min, out int max)
    {
        var start = _position++;
        (min, max) = (0, 0);
        if (char.IsAsciiDigit(Peek()))
        {
            min = max = ReadNumber();
            if (Eat(','))
            {
                max = char.IsAsciiDigit(Peek()) ? ReadNumber() : int.MaxValue;
            }

            if (Eat('}'))
            {
                return true;
            }
        }

        _position = start;
        return false;
    }

    private int ReadNumber()
    {
        long number = 0;
        while (char.IsAsciiDigit(Peek()))
        {
            number = Math.Min(int.MaxValue, number * 10 + _text[_position++] - '0');
        }

        return (int)number;
    }

    private RegexNode ReadTerm(out bool canRepeat)
    {
        canRepeat = true;
        var c = Next(_isUnicode);
        switch (c)
        {
            case '^':
                canRepeat = false;
                return PlaceOf(_isMultiline ? PlaceKind.LineStart : PlaceKind.Start);
            case '$':
                canRepeat = false;
                return PlaceOf(_isMultiline ? PlaceKind.LineEnd : PlaceKind.End);
            case '(':
                return ReadGroup(out canRepeat);
            case '.':
                return new RegexNode.Set(_isDotAll ? CharSet.All : CharSet.LineEnd.Inverted());
            case '[':
                return ReadClass();
            case '\\':
                return ReadEscape(out canRepeat);
            case '*' or '+' or '?':
                throw Wrong("Nothing to repeat");
            case '{':
                _position--;
                if (_isUnicode || TryReadCount(out _, out _))
                {
                    throw Wrong("Nothing to repeat");
                }

                _position++;
                break;
            case ']' or '}' when _isUnicode:
                throw Wrong("Lone quantifier brackets");
        }

        return CharOf(c);
    }

    private RegexNode.Place PlaceOf(PlaceKind kind) => new(kind, WordOf());

    // What \w is.
    private CharSet WordOf() => _isUnicode && _ignoresCase ? Casing.Close(CharSet.Word, true) : CharSet.Word;

    private RegexNode CharOf(int c)
    {
        if (!_ignoresCase)
        {
            return new RegexNode.Char(c);
        }

        var set = Casing.Close(CharSet.Of(c), _isUnicode);
        return set.Ranges.Length == 2 && set.Ranges[0] == set.Ranges[1] ? new RegexNode.Char(c) : new RegexNode.Set(set);
    }

    private RegexNode.Set SetOf(CharSet set) => new(_ignoresCase ? Casing.Close(set, _isUnicode) : set);

    private RegexNode ReadGroup(out bool canRepeat)
    {
        canRepeat = true;
        var flags = (_ignoresCase, _isMultiline, _isDotAll);
        RegexNode node;
        if (!Eat('?'))
        {
            var number = ++_groups;
            node = new RegexNode.Group(ReadChoice(), number);
        }
        else if (Eat(':'))
        {
            node = ReadChoice();
        }
        else if (Eat('=') || Eat('!'))
        {
            canRepeat = !_isUnicode;
            node = new RegexNode.Look(ReadLook(out var isNegative), false, isNegative);
        }
        else if (Eat("<=") || Eat("<!"))
        {
            canRepeat = false;
            node = new RegexNode.Look(ReadLook(out var isNegative), true, isNegative);
        }
        else if (Eat('<'))
        {
            var number = ++_groups;
            var name = ReadName();
            var path = _path.ToArray();
            if (_named.Exists(n => n.Name == name && !n.Path.Any(p => path.Any(q => q.Choice == p.Choice && q.Item != p.Item))))
            {
                throw Wrong("Duplicate capture group name");
            }

            _named.Add((name, number, path));
            node = new RegexNode.Group(ReadChoice(), number);
        }
        else
        {
            ReadModifiers();
            node = ReadChoice();
        }

        (_ignoresCase, _isMultiline, _isDotAll) = flags;
        return Eat(')') ? node : throw Wrong("Unterminated group");

        RegexNode ReadLook(out bool isNegative)
        {
            isNegative = _text[_position - 1] == '!';
            return ReadChoice();
        }
    }

    // (?i-s:...)
    private void ReadModifiers()
    {
        var seen = "";
        var (isOn, hasAny) = (true, false);
        while (true)
        {
            var c = IsAtEnd ? throw Wrong("Invalid group") : _text[_position++];
            if (c == ':')
            {
                break;
            }

            if (c == '-' && isOn)
            {
                isOn = false;
                continue;
            }

            if (c is not ('i' or 'm' or 's') || seen.Contains(c))
            {
                throw Wrong("Invalid group");
            }

            seen += c;
            hasAny = true;
            _ = c switch { 'i' => _ignoresCase = isOn, 'm' => _isMultiline = isOn, _ => _isDotAll = isOn };
        }

        if (!hasAny)
        {
            throw Wrong("Invalid group");
        }
    }

    private string ReadName()
    {
        var name = new StringBuilder();
        while (!Eat('>'))
        {
            var c = IsAtEnd ? throw Wrong("Invalid capture group name") : Next(true);
            if (c == '\\')
            {
                c = Eat('u') && ReadUnicode(true) is { } code ? code : throw Wrong("Invalid Unicode escape");
            }

            if (c is >= 0xd800 and < 0xe000 || !(name.Length == 0 ? Text.IsNameStart(c) : Text.IsNamePart(c)))
            {
                throw Wrong("Invalid capture group name");
            }

            name.Append(char.ConvertFromUtf32(c));
        }

        return name.Length == 0 ? throw Wrong("Invalid capture group name") : name.ToString();
    }

    // What comes after \u. Without a number there, nothing is read.
    private int? ReadUnicode(bool isUnicode)
    {
        var start = _position;
        if (isUnicode && Eat('{'))
        {
            var number = 0;
            while (char.IsAsciiHexDigit(Peek()) && number <= CharSet.Max)
            {
                number = number * 16 + Runtime.DigitOf(_text[_position++]);
            }

            if (_position > start + 1 && number <= CharSet.Max && Eat('}'))
            {
                return number;
            }

            _position = start;
            return null;
        }

        if (ReadHex(4) is not { } code)
        {
            return null;
        }

        if (isUnicode && code is >= 0xd800 and < 0xdc00 && Peek() == '\\' && Peek(1) == 'u')
        {
            var after = _position;
            _position += 2;
            if (ReadHex(4) is >= 0xdc00 and < 0xe000 and var low)
            {
                return char.ConvertToUtf32((char)code, (char)low);
            }

            _position = after;
        }

        return code;
    }

    private int? ReadHex(int length)
    {
        var code = 0;
        for (var i = 0; i < length; i++)
        {
            if (!char.IsAsciiHexDigit(Peek(i)))
            {
                return null;
            }

            code = code * 16 + Runtime.DigitOf(Peek(i));
        }

        _position += length;
        return code;
    }

    private RegexNode ReadEscape(out bool canRepeat)
    {
        canRepeat = true;
        switch (Peek())
        {
            case 'b' or 'B':
                canRepeat = false;
                return PlaceOf(_text[_position++] == 'b' ? PlaceKind.Boundary : PlaceKind.NoBoundary);
            case >= '1' and <= '9':
                var start = _position;
                var number = ReadNumber();
                if (number <= _groupCount)
                {
                    return new RegexNode.Back([number], _ignoresCase);
                }

                _position = _isUnicode ? throw Wrong("Invalid escape") : start;
                break;
            case 'k' when _isUnicode || _hasNames:
                _position++;
                var name = Eat('<') ? ReadName() : throw Wrong("Invalid named reference");
                return new RegexNode.Back(NumbersOf(name), _ignoresCase);
        }

        if (ReadSet() is { } value)
        {
            return NodeOf(value);
        }

        return CharOf(ReadChar(isInClass: false));
    }

    // The groups with a name, of which some can come later. They are found in the text.
    private int[] NumbersOf(string name)
    {
        var numbers = new List<int>();
        var (position, count, isInClass) = (_position, 0, false);
        for (var i = 0; i < _text.Length; i++)
        {
            switch (_text[i])
            {
                case '\\': i++; break;
                case '[': isInClass = true; break;
                case ']': isInClass = false; break;
                case '(' when !isInClass:
                    var isNamed = _text.AsSpan(i).StartsWith("(?<") && i + 3 < _text.Length && _text[i + 3] is not ('=' or '!');
                    count += isNamed || i + 1 >= _text.Length || _text[i + 1] != '?' ? 1 : 0;
                    if (isNamed)
                    {
                        _position = i + 3;
                        if (ReadName() == name)
                        {
                            numbers.Add(count);
                        }
                    }

                    break;
            }
        }

        _position = position;
        return numbers.Count == 0 ? throw Wrong("Invalid named capture referenced") : [.. numbers];
    }

    /// <summary>One character after a backslash.</summary>
    private int ReadChar(bool isInClass)
    {
        if (IsAtEnd)
        {
            throw Wrong("\\ at end of pattern");
        }

        var c = Next(_isUnicode);
        switch (c)
        {
            case 't': return '\t';
            case 'n': return '\n';
            case 'v': return '\v';
            case 'f': return '\f';
            case 'r': return '\r';
            case 'b' when isInClass: return '\b';
            case '-' when isInClass && _isUnicode: return '-';
            case 'c':
                if (char.IsAsciiLetter(Peek()) || isInClass && !_isUnicode && (char.IsAsciiDigit(Peek()) || Peek() == '_'))
                {
                    return _text[_position++] % 32;
                }

                // The backslash is a character of its own.
                _position = _isUnicode ? throw Wrong("Invalid unicode escape") : _position - 1;
                return '\\';
            case 'x':
                return ReadHex(2) ?? (_isUnicode ? throw Wrong("Invalid escape") : 'x');
            case 'u':
                return ReadUnicode(_isUnicode) ?? (_isUnicode ? throw Wrong("Invalid Unicode escape") : 'u');
            case '0' when !char.IsAsciiDigit(Peek()):
                return 0;
            case >= '0' and <= '7' when !_isUnicode:
                var code = c - '0';
                for (var i = 0; i < (c <= '3' ? 2 : 1) && Peek() is >= '0' and <= '7'; i++)
                {
                    code = code * 8 + _text[_position++] - '0';
                }

                return code;
        }

        return _isUnicode ? c == '/' || c < 128 && Syntax.Contains((char)c) ? c : throw Wrong("Invalid escape")
            : c == 'k' && _hasNames ? throw Wrong("Invalid named reference") : c;
    }

    // Classes

    /// <summary>What a class can be. Only with v there can be texts of more than one character in it.</summary>
    private readonly record struct Value(CharSet Set, List<string>? Texts = null);

    private RegexNode NodeOf(Value value)
    {
        var set = SetOf(value.Set);
        if (value.Texts is not { Count: > 0 } texts)
        {
            return set;
        }

        // The longest come first. Those with the same first character are kept together, so that there are fewer to try.
        var items = new List<RegexNode>();
        foreach (var group in texts.Where(t => t.Length > 0).OrderByDescending(t => t.Length).GroupBy(t => t.EnumerateRunes().First()))
        {
            var rests = group.Select(t => (RegexNode)new RegexNode.Sequence([.. t.EnumerateRunes().Skip(1).Select(r => CharOf(r.Value))])).ToList();
            items.Add(new RegexNode.Sequence([CharOf(group.Key.Value), rests.Count == 1 ? rests[0] : new RegexNode.Choice(rests)]));
        }

        items.Add(set);
        if (texts.Contains(""))
        {
            items.Add(new RegexNode.Sequence([]));
        }

        return new RegexNode.Choice(items);
    }

    // One character is a part of the set, and longer texts are kept as they are.
    private static Value ValueOf(IEnumerable<string> texts)
    {
        var (ones, longer) = (new List<(int, int)>(), new List<string>());
        foreach (var text in texts.Distinct())
        {
            if (text.EnumerateRunes().Take(2).ToList() is [var one])
            {
                ones.Add((one.Value, one.Value));
            }
            else
            {
                longer.Add(text);
            }
        }

        return new(CharSet.Of([.. ones]), longer);
    }

    /// <summary>\d, \p{L} and the others, after the backslash.</summary>
    private Value? ReadSet()
    {
        var c = Peek();
        CharSet set;
        switch (c)
        {
            case 'd' or 'D': set = CharSet.Digit; break;
            case 's' or 'S': set = CharSet.Space; break;
            case 'w' or 'W': set = WordOf(); break;
            case 'p' or 'P' when _isUnicode:
                _position++;
                var end = _text.IndexOf('}', _position);
                var name = Eat('{') && end > 0 ? _text[_position..end] : throw Wrong("Invalid property name");
                _position = end + 1;
                if (_isSets && Characters.TextsOf(name) is { } texts)
                {
                    return c == 'P' ? throw Wrong("Invalid property name") : ValueOf(texts);
                }

                set = Characters.PropertyOf(name) ?? throw Wrong($"Invalid property name {name}");
                return new(c == 'p' ? set : (_isSets && _ignoresCase ? Casing.Close(set, true) : set).Inverted());
            default: return null;
        }

        _position++;
        return new(char.IsAsciiLetterUpper(c) ? set.Inverted() : set);
    }

    private RegexNode ReadClass()
    {
        if (_isSets)
        {
            return NodeOf(ReadSets());
        }

        var isInverted = Eat('^');
        var set = CharSet.Empty;
        var ranges = new List<(int, int)>();
        while (!Eat(']'))
        {
            var (from, first) = ReadClassAtom();
            if (Peek() != '-' || Peek(1) is ']' || _position + 1 >= _text.Length)
            {
                Add(from, first);
                continue;
            }

            _position++;
            var (to, last) = ReadClassAtom();
            if (first is not null || last is not null)
            {
                if (_isUnicode)
                {
                    throw Wrong("Invalid character class");
                }

                Add(from, first);
                Add('-', null);
                Add(to, last);
                continue;
            }

            ranges.Add(from <= to ? (from, to) : throw Wrong("Range out of order in character class"));
        }

        set = set.With(CharSet.Of([.. ranges]));
        set = _ignoresCase ? Casing.Close(set, _isUnicode) : set;
        return new RegexNode.Set(isInverted ? set.Inverted() : set);

        void Add(int c, CharSet? of)
        {
            if (of is null)
            {
                ranges.Add((c, c));
            }
            else
            {
                set = set.With(of);
            }
        }
    }

    private (int Char, CharSet? Set) ReadClassAtom()
    {
        if (IsAtEnd)
        {
            throw Wrong("Unterminated character class");
        }

        if (!Eat('\\'))
        {
            return (Next(_isUnicode), null);
        }

        return ReadSet() is { } value ? (0, value.Set) : (ReadChar(isInClass: true), null);
    }

    // With v, a class can have other classes in it, and be what is in one but not in another.
    private Value ReadSets()
    {
        Runtime.EnsureStack();
        var isInverted = Eat('^');
        Value? all = null;
        var kind = '\0';
        while (!Eat(']'))
        {
            if (IsAtEnd)
            {
                throw Wrong("Unterminated character class");
            }

            var isFirst = all is null;
            if (Eat("--") || Eat("&&"))
            {
                var sign = _text[_position - 1];
                if (isFirst || kind != '\0' && kind != sign || Peek() == '&' && sign == '&')
                {
                    throw Wrong("Invalid set operation in character class");
                }

                kind = sign;
                var other = Fold(ReadOperand(out _));
                all = Fold(all!.Value) is var before && sign == '-'
                    ? new(before.Set.Without(other.Set), before.Texts?.Except(other.Texts ?? []).ToList())
                    : new(before.Set.And(other.Set), before.Texts?.Intersect(other.Texts ?? []).ToList());
                continue;
            }

            if (kind is '-' or '&')
            {
                throw Wrong("Invalid set operation in character class");
            }

            var value = ReadOperand(out var from);
            if (from is not null && Peek() == '-' && Peek(1) != '-')
            {
                _position++;
                ReadOperand(out var to);
                value = new(to is not null && from <= to ? CharSet.Of((from.Value, to.Value)) : throw Wrong("Range out of order in character class"));
                kind = 'u';
            }

            if (!isFirst)
            {
                kind = 'u';
            }

            all = isFirst ? value : new(all!.Value.Set.With(value.Set), [.. (all.Value.Texts ?? []).Union(value.Texts ?? [])]);
        }

        var result = Fold(all ?? new(CharSet.Empty));
        return !isInverted ? result : result.Texts is { Count: > 0 } ? throw Wrong("Negated character class may contain strings") : new(result.Set.Inverted());

        Value Fold(Value value) => _ignoresCase ? new(Casing.Close(value.Set, true), value.Texts?.ConvertAll(t => string.Concat(t.EnumerateRunes().Select(r => char.ConvertFromUtf32(Casing.Canonical(r.Value, true)))))) : value;
    }

    // It is a class, or one character, which can be the start of a range.
    private Value ReadOperand(out int? one)
    {
        one = null;
        if (Eat('['))
        {
            return ReadSets();
        }

        if (IsAtEnd)
        {
            throw Wrong("Unterminated character class");
        }

        if (Eat('\\'))
        {
            if (Eat("q{"))
            {
                return ReadTexts();
            }

            if (ReadSet() is { } value)
            {
                return value;
            }

            if (Peek() is var c && "&-!#%,:;<=>@`~".Contains(c))
            {
                _position++;
                one = c;
            }
            else
            {
                one = ReadChar(isInClass: true);
            }

            return new(CharSet.Of(one.Value));
        }

        const string Doubles = "&!#$%*+,.:;<=>?@^`~";
        if (Doubles.Contains(Peek()) && Peek(1) == Peek() || "()[]{}/-|".Contains(Peek()))
        {
            throw Wrong("Invalid character in character class");
        }

        one = Next(true);
        return new(CharSet.Of(one.Value));
    }

    // \q{one|two}
    private Value ReadTexts()
    {
        var texts = new List<string>();
        var text = new StringBuilder();
        while (true)
        {
            if (IsAtEnd)
            {
                throw Wrong("Invalid escape");
            }

            if (Peek() is '|' or '}')
            {
                var isLast = _text[_position++] == '}';
                texts.Add(text.ToString());
                text.Clear();
                if (isLast)
                {
                    return ValueOf(texts);
                }

                continue;
            }

            ReadOperand(out var c);
            text.Append(c is { } code and (< 0xd800 or > 0xdfff) ? char.ConvertFromUtf32(code) : throw Wrong("Invalid escape"));
        }
    }
}
