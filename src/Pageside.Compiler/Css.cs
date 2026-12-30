using System.Text;

namespace Pageside.Compiler;

/// <summary>What a token in CSS is.</summary>
internal enum C : byte
{
    Ident, Function, AtKeyword, Hash, String, Url, Number, Percentage, Dimension, Colon, Semicolon, Comma, Delim,
    // With what is in them as Items
    Parens, Brackets, Braces,

    /// <summary>Text that is written as it is.</summary>
    Raw,
}

internal sealed class CssToken(C kind, string text)
{
    public C Kind = kind;

    /// <summary>The name, the number, or what is in the string, without escapes.</summary>
    public string Text = text;

    /// <summary>What comes after the number, as it is written.</summary>
    public string Unit = "";

    /// <summary>Whether there is whitespace before it.</summary>
    public bool HasSpace;

    /// <summary>What is in the function or the parentheses.</summary>
    public List<CssToken>? Items;
    public int Start, End;

    public bool Is(C kind, string text) => Kind == kind && Text.Equals(text, StringComparison.OrdinalIgnoreCase);

    public bool IsDelim(char c) => Kind == C.Delim && Text[0] == c;

    public CssToken Copy() => new(Kind, Text) { Unit = Unit, HasSpace = HasSpace, Items = Items?.ConvertAll(i => i.Copy()), Start = Start, End = End };
}

internal abstract class CssNode
{
    public int Start;

    /// <summary>The file that it is in.</summary>
    public required Stylesheet Sheet { get; init; }
}

internal sealed class CssDeclaration : CssNode
{
    public required string Name { get; set; }
    public required List<CssToken> Value { get; set; }
    public bool IsImportant;

    public bool IsCustom => Name.StartsWith("--", StringComparison.Ordinal);
}

internal sealed class CssRule : CssNode
{
    /// <summary>What it applies to. In @keyframes it is one selector that isn't split up.</summary>
    public required List<Selector> Selectors { get; set; }
    public required List<CssNode> Items { get; set; }
}

internal sealed class CssAtRule : CssNode
{
    public required string Name { get; init; }
    public required List<CssToken> Prelude { get; set; }

    /// <summary>What is in it, if it doesn't end with a semicolon.</summary>
    public List<CssNode>? Items;
}

/// <summary>A selector without commas, such as .a > b:hover.</summary>
internal sealed record Selector(List<Compound> Parts)
{
    public bool HasNesting => Parts.Exists(p => p.Nesting > 0 || HasNestingIn(p.Rest));

    private static bool HasNestingIn(List<CssToken> tokens) => tokens.Exists(t => t.IsDelim('&') || t.Items is not null && HasNestingIn(t.Items));
}

/// <param name="Combinator">What is before it: a space, >, +, ~ or ||. The first one often has none.</param>
/// <param name="Nesting">How many times it has &amp;.</param>
/// <param name="Type">The name of the element.</param>
/// <param name="Rest">Classes and such.</param>
internal sealed record Compound(string Combinator, int Nesting, List<CssToken> Type, List<CssToken> Rest);

/// <summary>A CSS file.</summary>
internal sealed class Stylesheet
{
    public required string Path { get; init; }
    public required string Source { get; init; }
    public List<CssNode> Nodes { get; set; } = [];
    public List<string> Licenses { get; } = [];
}

/// <summary>Reads CSS as browsers do. What they don't understand they leave out, so nothing here is an error.</summary>
internal sealed class CssParser
{
    private readonly Stylesheet _sheet;
    private readonly string _source;
    private readonly Func<List<CssToken>, List<CssToken>> _prepare;
    private int _position;

    private CssParser(Stylesheet sheet, Func<List<CssToken>, List<CssToken>> prepare) => (_sheet, _source, _prepare) = (sheet, sheet.Source, prepare);

    /// <param name="path">Where the file is.</param>
    /// <param name="source">What is in it.</param>
    /// <param name="prepare">Can change the selectors before they are split up.</param>
    public static Stylesheet Parse(string path, string source, Func<List<CssToken>, List<CssToken>>? prepare = null)
    {
        var sheet = new Stylesheet { Path = path, Source = source };
        var parser = new CssParser(sheet, prepare ?? (t => t));
        sheet.Nodes = parser.ParseItems(parser.ReadTokens('\0'), isTop: true, isKeyframes: false);
        return sheet;
    }

    // Tokens

    private char At(int position) => (uint)position < (uint)_source.Length ? _source[position] : '\0';

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';

    private static bool IsNameStart(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_' or >= '\u0080';

    private static bool IsName(char c) => IsNameStart(c) || c is >= '0' and <= '9' or '-';

    private static bool IsDigit(char c) => c is >= '0' and <= '9';

    private bool IsEscape(int position) => At(position) == '\\' && position + 1 < _source.Length && At(position + 1) is not ('\n' or '\r' or '\f');

    private bool IsIdentStart(int position) => At(position) == '-'
        ? IsNameStart(At(position + 1)) || At(position + 1) == '-' || IsEscape(position + 1)
        : IsNameStart(At(position)) || IsEscape(position);

    private bool IsNumberStart(int position)
    {
        var next = At(position) is '+' or '-' ? position + 1 : position;
        return IsDigit(At(next)) || At(next) == '.' && IsDigit(At(next + 1));
    }

    /// <summary>Reads until the character that ends a block, or the end of the file.</summary>
    private List<CssToken> ReadTokens(char end)
    {
        var tokens = new List<CssToken>();
        var hasSpace = false;
        while (_position < _source.Length)
        {
            var c = _source[_position];
            if (IsSpace(c))
            {
                hasSpace = true;
                _position++;
                continue;
            }

            if (c == '/' && At(_position + 1) == '*')
            {
                var close = _source.IndexOf("*/", _position + 2, StringComparison.Ordinal);
                var comment = _source[_position..(close < 0 ? _source.Length : close + 2)];
                if (comment.StartsWith("/*!", StringComparison.Ordinal) || comment.Contains("@license", StringComparison.Ordinal) || comment.Contains("@preserve", StringComparison.Ordinal))
                {
                    _sheet.Licenses.Add(comment);
                }

                _position += comment.Length;
                continue;
            }

            if (end == '\0' && (_source.AsSpan(_position).StartsWith("<!--") || _source.AsSpan(_position).StartsWith("-->")))
            {
                _position += c == '<' ? 4 : 3;
                continue;
            }

            if (c == end)
            {
                _position++;
                return tokens;
            }

            var start = _position;
            var token = ReadToken(c);
            (token.Start, token.End, token.HasSpace) = (start, _position, hasSpace);
            tokens.Add(token);
            hasSpace = false;
        }

        return tokens;
    }

    private CssToken ReadToken(char c)
    {
        if (IsNumberStart(_position))
        {
            return ReadNumber();
        }

        if (IsIdentStart(_position))
        {
            var name = ReadName(out var raw);
            if (At(_position) != '(')
            {
                return new(raw is null ? C.Ident : C.Raw, raw ?? name);
            }

            _position++;
            if (name.Equals("url", StringComparison.OrdinalIgnoreCase) && ReadUrl() is { } url)
            {
                return url;
            }

            var items = ReadTokens(')');
            return items is [{ Kind: C.String } address] && name.Equals("url", StringComparison.OrdinalIgnoreCase) ? new(C.Url, address.Text) : new(C.Function, name) { Items = items };
        }

        _position++;
        switch (c)
        {
            case '"' or '\'':
                return ReadString(c);
            case '#' when IsName(At(_position)) || IsEscape(_position):
                var hash = ReadName(out var raw);
                return raw is null ? new(C.Hash, hash) : new(C.Raw, "#" + raw);
            case '@' when IsIdentStart(_position):
                return new(C.AtKeyword, ReadName(out _));
            case '(': return new(C.Parens, "") { Items = ReadTokens(')') };
            case '[': return new(C.Brackets, "") { Items = ReadTokens(']') };
            case '{': return new(C.Braces, "") { Items = ReadTokens('}') };
            case ':': return new(C.Colon, ":");
            case ';': return new(C.Semicolon, ";");
            case ',': return new(C.Comma, ",");
            default: return new(C.Delim, c.ToString());
        }
    }

    private CssToken ReadNumber()
    {
        var start = _position;
        _position += At(_position) is '+' or '-' ? 1 : 0;
        SkipDigits();
        if (At(_position) == '.' && IsDigit(At(_position + 1)))
        {
            _position++;
            SkipDigits();
        }

        if (At(_position) is 'e' or 'E' && (IsDigit(At(_position + 1)) || At(_position + 1) is '+' or '-' && IsDigit(At(_position + 2))))
        {
            _position += 2;
            SkipDigits();
        }

        var number = _source[start.._position];
        if (At(_position) == '%')
        {
            _position++;
            return new(C.Percentage, number);
        }

        if (!IsIdentStart(_position))
        {
            return new(C.Number, number);
        }

        start = _position;
        ReadName(out _);
        return new(C.Dimension, number) { Unit = _source[start.._position] };

        void SkipDigits()
        {
            while (IsDigit(At(_position)))
            {
                _position++;
            }
        }
    }

    /// <param name="raw">How it is written, if it can't be written in another way. That is so for characters that only are there for old browsers.</param>
    private string ReadName(out string? raw)
    {
        var start = _position;
        while (IsName(At(_position)))
        {
            _position++;
        }

        raw = null;
        if (!IsEscape(_position))
        {
            return _source[start.._position];
        }

        var name = new StringBuilder(_source, start, _position - start, 64);
        while (true)
        {
            if (IsName(At(_position)))
            {
                name.Append(_source[_position++]);
            }
            else if (IsEscape(_position))
            {
                _position++;
                name.Append(ReadEscape());
            }
            else
            {
                break;
            }
        }

        var text = name.ToString();
        raw = text.AsSpan().ContainsAnyInRange('\0', '\u001f') || text.Contains('\ufffd') || text.Contains('\u007f') ? _source[start.._position] : null;
        return text;
    }

    // The position is after the backslash.
    private string ReadEscape()
    {
        var digits = 0;
        while (digits < 6 && char.IsAsciiHexDigit(At(_position + digits)))
        {
            digits++;
        }

        if (digits == 0)
        {
            var length = char.IsHighSurrogate(At(_position)) ? 2 : 1;
            _position += length;
            return _source.Substring(_position - length, Math.Min(length, _source.Length - _position + length));
        }

        var value = Convert.ToInt32(_source.Substring(_position, digits), 16);
        _position += digits;
        if (IsSpace(At(_position)))
        {
            _position += At(_position) == '\r' && At(_position + 1) == '\n' ? 2 : 1;
        }

        return value is 0 or > 0x10ffff or >= 0xd800 and <= 0xdfff ? "\ufffd" : char.ConvertFromUtf32(value);
    }

    private CssToken ReadString(char quote)
    {
        var start = _position - 1;
        var text = new StringBuilder();
        while (true)
        {
            var c = At(_position);
            if (_position >= _source.Length || c is '\n' or '\r' or '\f')
            {
                // It has no end, and browsers leave out what it is in.
                return new(C.Raw, _source[start.._position]);
            }

            _position++;
            if (c == quote)
            {
                return new(C.String, text.ToString());
            }

            if (c != '\\')
            {
                text.Append(c);
            }
            else if (At(_position) is '\n' or '\r' or '\f')
            {
                _position += At(_position) == '\r' && At(_position + 1) == '\n' ? 2 : 1;
            }
            else if (_position < _source.Length)
            {
                text.Append(ReadEscape());
            }
        }
    }

    /// <returns>Nothing if there is a string in it.</returns>
    private CssToken? ReadUrl()
    {
        var start = _position;
        while (IsSpace(At(_position)))
        {
            _position++;
        }

        if (At(_position) is '"' or '\'')
        {
            _position = start;
            return null;
        }

        var text = new StringBuilder();
        while (_position < _source.Length && _source[_position] != ')')
        {
            if (IsEscape(_position))
            {
                _position++;
                text.Append(ReadEscape());
            }
            else
            {
                text.Append(_source[_position++]);
            }
        }

        _position++;
        return new(C.Url, text.ToString().TrimEnd(' ', '\t', '\n', '\r', '\f'));
    }

    // Rules

    private List<CssNode> ParseItems(List<CssToken> tokens, bool isTop, bool isKeyframes)
    {
        var nodes = new List<CssNode>();
        for (var i = 0; i < tokens.Count;)
        {
            var token = tokens[i];
            if (token.Kind == C.Semicolon && !isTop)
            {
                i++;
                continue;
            }

            if (token.Kind == C.AtKeyword)
            {
                var end = tokens.FindIndex(i + 1, t => t.Kind is C.Semicolon or C.Braces);
                end = end < 0 ? tokens.Count : end;
                var name = token.Text.ToLowerInvariant();
                var items = end < tokens.Count && tokens[end].Kind == C.Braces
                    ? ParseItems(tokens[end].Items!, isTop: false, isKeyframes: name.EndsWith("keyframes", StringComparison.Ordinal)) : null;
                nodes.Add(new CssAtRule { Sheet = _sheet, Start = token.Start, Name = name, Prelude = tokens[(i + 1)..end], Items = items });
                i = end + 1;
                continue;
            }

            // *zoom: 1 was for old versions of Internet Explorer.
            var at = token.IsDelim('*') && !isTop ? i + 1 : i;
            if (!isTop && at + 1 < tokens.Count && tokens[at] is { Kind: C.Ident or C.Raw } property && tokens[at + 1].Kind == C.Colon)
            {
                var end = tokens.FindIndex(at + 2, t => t.Kind == C.Semicolon);
                end = end < 0 ? tokens.Count : end;
                var isCustom = property.Text.StartsWith("--", StringComparison.Ordinal);
                if (isCustom || !tokens.Exists(at + 2, end, t => t.Kind == C.Braces))
                {
                    nodes.Add(ParseDeclaration(token, isCustom ? property.Text : (at == i ? "" : "*") + property.Text.ToLowerInvariant(), tokens[(at + 2)..end]));
                    i = end + 1;
                    continue;
                }
            }

            var body = tokens.FindIndex(i, t => t.Kind == C.Braces || t.Kind == C.Semicolon && !isTop);
            if (body < 0 || tokens[body].Kind == C.Semicolon)
            {
                // This is nothing, and neither is what comes after it if there is no end.
                i = body < 0 ? tokens.Count : body + 1;
                continue;
            }

            var prelude = tokens[i..body];
            i = body + 1;
            var selectors = isKeyframes ? [new([new("", 0, prelude, [])])] : ParseSelectors(_prepare(prelude));
            // Browsers leave out the whole rule when a selector is missing.
            if (selectors.TrueForAll(s => s.Parts.Count > 0))
            {
                nodes.Add(new CssRule { Sheet = _sheet, Start = token.Start, Selectors = selectors, Items = ParseItems(tokens[body].Items!, isTop: false, isKeyframes: false) });
            }
        }

        return nodes;
    }

    private CssDeclaration ParseDeclaration(CssToken first, string name, List<CssToken> value)
    {
        var isImportant = value is [.., { Kind: C.Delim, Text: "!" }, { Kind: C.Ident }] && value[^1].Is(C.Ident, "important");
        value = isImportant ? value[..^2] : value;
        if (name == "unicode-range" && value.Count > 0)
        {
            // U+0025-00FF looks like a name and two numbers.
            value = [new(C.Raw, string.Join(',', _source[value[0].Start..value[^1].End].Split(',', StringSplitOptions.TrimEntries)))];
        }

        return new() { Sheet = _sheet, Start = first.Start, Name = name, Value = value, IsImportant = isImportant };
    }

    public static List<Selector> ParseSelectors(List<CssToken> tokens)
    {
        var selectors = new List<Selector>();
        for (var i = 0; i <= tokens.Count; i++)
        {
            var end = tokens.FindIndex(i, t => t.Kind == C.Comma);
            end = end < 0 ? tokens.Count : end;
            selectors.Add(ParseSelector(tokens[i..end]));
            i = end;
        }

        return selectors;
    }

    private static Selector ParseSelector(List<CssToken> tokens)
    {
        var parts = new List<Compound>();
        var i = 0;
        while (i < tokens.Count)
        {
            var combinator = parts.Count > 0 ? " " : "";
            if (tokens[i].IsDelim('>') || tokens[i].IsDelim('+') || tokens[i].IsDelim('~'))
            {
                combinator = tokens[i++].Text;
            }
            else if (tokens[i].IsDelim('|') && i + 1 < tokens.Count && tokens[i + 1].IsDelim('|'))
            {
                (combinator, i) = ("||", i + 2);
            }

            var (nesting, type, rest) = (0, new List<CssToken>(), new List<CssToken>());
            for (var first = i; i < tokens.Count; i++)
            {
                var token = tokens[i];
                if (i > first && (token.HasSpace || token.IsDelim('>') || token.IsDelim('+') || token.IsDelim('~') || token.IsDelim('|') && i + 1 < tokens.Count && tokens[i + 1].IsDelim('|')))
                {
                    break;
                }

                // The combinator tells about the space before the first one.
                token.HasSpace = false;
                if (token.IsDelim('&'))
                {
                    nesting++;
                }
                else if (rest.Count == 0 && (token.Kind is C.Ident or C.Percentage || token.IsDelim('*') || token.IsDelim('|')))
                {
                    type.Add(token);
                }
                else
                {
                    rest.Add(token);
                }
            }

            parts.Add(new(combinator, nesting, type, rest));
        }

        return new(parts);
    }
}

internal static class CssLists
{
    public static bool Exists(this List<CssToken> tokens, int start, int end, Predicate<CssToken> match) => tokens.FindIndex(start, end - start, match) >= 0;
}
