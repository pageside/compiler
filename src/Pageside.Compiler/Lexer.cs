using System.Runtime.CompilerServices;
using System.Text;

namespace Pageside.Compiler;

public enum T : byte
{
    End, Name, Private, Number, BigInt, String, Regex, Template, TemplateHead, JsxText,
    LBrace, RBrace, LParen, RParen, LBracket, RBracket, Dot, Ellipsis, Semicolon, Comma, Colon, Question, QuestionDot, Arrow, At,
    // Binary operators, together with In and Instanceof
    Coalesce, Or, And, Pipe, Caret, Amp, EqEq, NotEq, EqEqEq, NotEqEq, Lt, Gt, LtEq, GtEq, Shl, Shr, UShr, Plus, Minus, Star, Slash, Percent, Pow,
    Bang, Tilde, PlusPlus, MinusMinus,
    // Assignments
    Eq, PlusEq, MinusEq, StarEq, SlashEq, PercentEq, PowEq, ShlEq, ShrEq, UShrEq, AmpEq, PipeEq, CaretEq, AndEq, OrEq, CoalesceEq,
    // Reserved words
    Break, Case, Catch, Class, Const, Continue, Debugger, Default, Delete, Do, Else, Enum, Export, Extends, False, Finally, For, Function, If,
    Import, In, Instanceof, New, Null, Return, Super, Switch, This, Throw, True, Try, Typeof, Var, Void, While, With,
}

/// <summary>Names are the same string each time, so they take no memory after the first.</summary>
internal sealed class Names
{
    private static readonly Dictionary<string, T> s_reserved = Enumerable.Range((int)T.Break, T.With - T.Break + 1)
        .ToDictionary(t => ((T)t).ToString().ToLowerInvariant(), t => (T)t);

    private (string Text, int Hash, T Kind)[] _table = new (string, int, T)[1024];
    private int _count;

    public Names()
    {
        foreach (var (text, _) in s_reserved)
        {
            Get(text, out _);
        }
    }

    public string GetOperator(ReadOnlySpan<char> text) => Get(text, out _);

    public static bool IsReserved(string text) => s_reserved.ContainsKey(text);

    public string Get(ReadOnlySpan<char> text, out T kind)
    {
        var hash = text.Length;
        foreach (var c in text)
        {
            hash = hash * 31 + c;
        }

        var i = hash & _table.Length - 1;
        while (true)
        {
            ref var entry = ref _table[i];
            if (entry.Text is null)
            {
                break;
            }

            if (entry.Hash == hash && text.SequenceEqual(entry.Text))
            {
                kind = entry.Kind;
                return entry.Text;
            }

            i = i + 1 & _table.Length - 1;
        }

        var name = text.ToString();
        kind = s_reserved.GetValueOrDefault(name, T.Name);
        _table[i] = (name, hash, kind);
        if (++_count * 2 > _table.Length)
        {
            var old = _table;
            _table = new (string, int, T)[old.Length * 2];
            foreach (var entry in old.Where(e => e.Text is not null))
            {
                var j = entry.Hash & _table.Length - 1;
                while (_table[j].Text is not null)
                {
                    j = j + 1 & _table.Length - 1;
                }

                _table[j] = entry;
            }
        }

        return name;
    }
}

// The parser asks for one token at a time, since what a character means depends on where it is: / can begin a regular expression, and
// < can begin an element or the arguments of a type.
public sealed partial class Parser
{
    private readonly string _source;
    private readonly Names _names = new();
    private int _position;

    // The token that the parser is at.
    private T _token;
    private int _start, _end;
    private bool _afterNewline;
    private string? _value;
    private bool _afterPure;
    private int _previousEnd;

    // The comments about licenses, by where they start.
    private readonly SortedDictionary<int, string> _licenses = [];

    private readonly record struct State(int Position, T Token, int Start, int End, bool AfterNewline, string? Value, bool AfterPure, int PreviousEnd,
        int Erasures, int References, int Scopes, int Jsx, int Enums, int ParameterProperties, Scope Scope);

    private State Save() => new(_position, _token, _start, _end, _afterNewline, _value, _afterPure, _previousEnd,
        _erasures.Count, _references.Count, _scopes.Count, _jsx.Count, _enums.Count, _parameterProperties.Count, _scope);

    private void Restore(in State state)
    {
        (_position, _token, _start, _end, _afterNewline, _value, _afterPure, _previousEnd, _scope) =
            (state.Position, state.Token, state.Start, state.End, state.AfterNewline, state.Value, state.AfterPure, state.PreviousEnd, state.Scope);
        Cut(_erasures, state.Erasures);
        Cut(_references, state.References);
        Cut(_scopes, state.Scopes);
        Cut(_jsx, state.Jsx);
        Cut(_enums, state.Enums);
        Cut(_parameterProperties, state.ParameterProperties);

        static void Cut<TItem>(List<TItem> list, int count)
        {
            if (list.Count > count)
            {
                list.RemoveRange(count, list.Count - count);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private char At(int position) => (uint)position < (uint)_source.Length ? _source[position] : '\0';

    private SyntaxException Error(string message, int position) => new(message, _source, position);

    private SyntaxException Unexpected()
    {
        // Where await is an ordinary name, what comes after it is what the parser stops at. It is easy to forget async, so tell about that instead.
        const string Await = "await";
        var start = _previousEnd - Await.Length;
        return !_isAsync && !_afterNewline && start >= 0 && _source.AsSpan(start, Await.Length).SequenceEqual(Await) && !IsNamePart(At(start - 1))
            ? Error("'await' can only be in an async function.", start)
            : Error(_token == T.End ? "The file ends too early." : $"Unexpected '{_source[_start.._end]}'.", _start);
    }

    private void Next()
    {
        _previousEnd = _end;
        SkipTrivia();
        _start = _position;
        Scan();
        _end = _position;
    }

    private void SkipTrivia()
    {
        _afterNewline = false;
        _afterPure = false;
        while (true)
        {
            var c = At(_position);
            switch (c)
            {
                case ' ' or '\t' or '\v' or '\f' or '\u00a0' or '\ufeff':
                    _position++;
                    continue;
                case '\n' or '\r' or '\u2028' or '\u2029':
                    _afterNewline = true;
                    _position++;
                    continue;
                case '/' when At(_position + 1) == '/':
                    var start = _position;
                    SkipLine();
                    FindLicense(start);
                    continue;
                case '/' when At(_position + 1) == '*':
                    var end = _source.IndexOf("*/", _position + 2, StringComparison.Ordinal);
                    if (end < 0)
                    {
                        throw Error("The comment has no end.", _position);
                    }

                    var comment = _source.AsSpan(_position, end - _position);
                    _afterNewline |= comment.IndexOfAny("\n\r\u2028\u2029") >= 0;
                    _afterPure |= comment.IndexOf("__PURE__", StringComparison.Ordinal) >= 0;
                    start = _position;
                    _position = end + 2;
                    FindLicense(start);
                    continue;
                case '<' when _isScript && _source.AsSpan(_position).StartsWith("<!--"):
                case '-' when _isScript && (_afterNewline || _end == 0) && _source.AsSpan(_position).StartsWith("-->"):
                    SkipLine();
                    continue;
                case > '\u007f' when char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.SpaceSeparator:
                    _position++;
                    continue;
                default:
                    return;
            }
        }
    }

    // Goes through the comment that ends here. The same one can be read more than once.
    private void FindLicense(int start)
    {
        var comment = _source.AsSpan(start.._position);
        if (comment.Length > 2 && comment[2] == '!' || comment.Contains("@license", StringComparison.Ordinal) || comment.Contains("@preserve", StringComparison.Ordinal))
        {
            _licenses[start] = comment.TrimEnd().ToString();
        }
    }

    private void SkipLine()
    {
        var length = _source.AsSpan(_position).IndexOfAny("\n\r\u2028\u2029");
        _position = length < 0 ? _source.Length : _position + length;
    }

    private void Take(T token, int length)
    {
        _token = token;
        _position += length;
    }

    private void Scan()
    {
        var c = At(_position);
        if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_' or '$' or '\\' or > '\u007f')
        {
            _value = ScanName(out _token);
            return;
        }

        var (c1, c2) = (At(_position + 1), At(_position + 2));
        switch (c)
        {
            case '\0' when _position >= _source.Length: _token = T.End; break;
            case '{': Take(T.LBrace, 1); break;
            case '}': Take(T.RBrace, 1); break;
            case '(': Take(T.LParen, 1); break;
            case ')': Take(T.RParen, 1); break;
            case '[': Take(T.LBracket, 1); break;
            case ']': Take(T.RBracket, 1); break;
            case ';': Take(T.Semicolon, 1); break;
            case ',': Take(T.Comma, 1); break;
            case ':': Take(T.Colon, 1); break;
            case '~': Take(T.Tilde, 1); break;
            case '@': Take(T.At, 1); break;
            case '#':
                _position++;
                _value = "#" + ScanName(out _);
                _token = T.Private;
                break;
            case '.' when c1 is >= '0' and <= '9': ScanNumber(); break;
            case '.' when c1 == '.' && c2 == '.': Take(T.Ellipsis, 3); break;
            case '.': Take(T.Dot, 1); break;
            case >= '0' and <= '9': ScanNumber(); break;
            case '"' or '\'': ScanString(c); break;
            case '`':
                _position++;
                ScanTemplate();
                break;
            case '?' when c1 == '?' && c2 == '=': Take(T.CoalesceEq, 3); break;
            case '?' when c1 == '?': Take(T.Coalesce, 2); break;
            case '?' when c1 == '.' && c2 is not (>= '0' and <= '9'): Take(T.QuestionDot, 2); break;
            case '?': Take(T.Question, 1); break;
            case '=' when c1 == '=': Take(c2 == '=' ? T.EqEqEq : T.EqEq, c2 == '=' ? 3 : 2); break;
            case '=' when c1 == '>': Take(T.Arrow, 2); break;
            case '=': Take(T.Eq, 1); break;
            case '!' when c1 == '=': Take(c2 == '=' ? T.NotEqEq : T.NotEq, c2 == '=' ? 3 : 2); break;
            case '!': Take(T.Bang, 1); break;
            case '+': Take(c1 == '+' ? T.PlusPlus : c1 == '=' ? T.PlusEq : T.Plus, c1 is '+' or '=' ? 2 : 1); break;
            case '-': Take(c1 == '-' ? T.MinusMinus : c1 == '=' ? T.MinusEq : T.Minus, c1 is '-' or '=' ? 2 : 1); break;
            case '*' when c1 == '*': Take(c2 == '=' ? T.PowEq : T.Pow, c2 == '=' ? 3 : 2); break;
            case '*': Take(c1 == '=' ? T.StarEq : T.Star, c1 == '=' ? 2 : 1); break;
            case '/': Take(c1 == '=' ? T.SlashEq : T.Slash, c1 == '=' ? 2 : 1); break;
            case '%': Take(c1 == '=' ? T.PercentEq : T.Percent, c1 == '=' ? 2 : 1); break;
            case '&' when c1 == '&': Take(c2 == '=' ? T.AndEq : T.And, c2 == '=' ? 3 : 2); break;
            case '&': Take(c1 == '=' ? T.AmpEq : T.Amp, c1 == '=' ? 2 : 1); break;
            case '|' when c1 == '|': Take(c2 == '=' ? T.OrEq : T.Or, c2 == '=' ? 3 : 2); break;
            case '|': Take(c1 == '=' ? T.PipeEq : T.Pipe, c1 == '=' ? 2 : 1); break;
            case '^': Take(c1 == '=' ? T.CaretEq : T.Caret, c1 == '=' ? 2 : 1); break;
            case '<' when c1 == '<': Take(c2 == '=' ? T.ShlEq : T.Shl, c2 == '=' ? 3 : 2); break;
            case '<': Take(c1 == '=' ? T.LtEq : T.Lt, c1 == '=' ? 2 : 1); break;
            // The rest is read by ScanGreater, since a>> in a type is two ends and not an operator.
            case '>': Take(T.Gt, 1); break;
            default: throw Error($"Unexpected '{c}'.", _position);
        }
    }

    /// <summary>Reads all of an operator that begins with &gt;.</summary>
    private void ScanGreater()
    {
        if (_token != T.Gt)
        {
            return;
        }

        var rest = _source.AsSpan(_start);
        (_token, var length) = rest.StartsWith(">>>=") ? (T.UShrEq, 4) : rest.StartsWith(">>>") ? (T.UShr, 3) : rest.StartsWith(">>=") ? (T.ShrEq, 3)
            : rest.StartsWith(">>") ? (T.Shr, 2) : rest.StartsWith(">=") ? (T.GtEq, 2) : (T.Gt, 1);
        _position = _end = _start + length;
    }

    private static bool IsNamePart(char c) =>
        c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '$'
        || c > '\u007f' && (char.IsSurrogate(c) || Text.IsNamePart(c));

    private string ScanName(out T kind)
    {
        var start = _position;
        var all = '\0';
        while (At(_position) is var c && IsNamePart(c))
        {
            all |= c;
            _position++;
        }

        if (At(_position) != '\\')
        {
            if (_position == start)
            {
                throw Error($"Unexpected '{At(start)}'.", start);
            }

            if (all > '\u007f' || _source[start] <= '9' && _source[start] != '$')
            {
                CheckNameParts(_source.AsSpan(start.._position), start);
            }

            return _names.Get(_source.AsSpan(start, _position - start), out kind);
        }

        var name = new StringBuilder().Append(_source, start, _position - start);
        while (At(_position) is var c && (c == '\\' || IsNamePart(c)))
        {
            if (c == '\\')
            {
                _position++;
                name.Append(At(_position) == 'u' ? ReadEscape(ref _position) : throw Error("Unexpected '\\'.", _position - 1));
            }
            else
            {
                name.Append(c);
                _position++;
            }
        }

        var text = name.ToString();
        CheckNameParts(text, start);
        text = _names.Get(text, out _);
        kind = T.Name;
        return text;
    }

    private void CheckNameParts(ReadOnlySpan<char> name, int start)
    {
        var isFirst = true;
        foreach (var rune in name.EnumerateRunes())
        {
            if (!(isFirst ? Text.IsNameStart(rune.Value) : Text.IsNamePart(rune.Value)))
            {
                throw Error($"'{rune}' can't be {(isFirst ? "first " : "")}in a name.", start);
            }

            isFirst = false;
        }
    }

    private void ScanNumber()
    {
        _token = T.Number;
        var start = _position;
        var (canBeBig, second) = (true, At(_position + 1));
        if (At(_position) == '0' && (second | 32) is 'x' or 'b' or 'o')
        {
            _position += 2;
            Digits((second | 32) switch { 'x' => 16, 'b' => 2, _ => 8 });
        }
        else if (At(_position) == '0' && second is >= '0' and <= '9')
        {
            // In octal, if all of it can be. Old scripts have it.
            canBeBig = false;
            var isOctal = true;
            for (; At(_position) is >= '0' and <= '9' and var digit; _position++)
            {
                isOctal &= digit < '8';
            }

            if (!isOctal)
            {
                Fraction();
            }
        }
        else
        {
            if (At(_position) != '.')
            {
                Digits(10);
                if (At(start) == '0' && _position > start + 1)
                {
                    throw Wrong();
                }
            }

            Fraction();
        }

        if (canBeBig && At(_position) == 'n')
        {
            _position++;
            _token = T.BigInt;
        }

        if (At(_position) is var after && (after == '\\' || IsNamePart(after)))
        {
            throw Wrong();
        }

        void Fraction()
        {
            if (At(_position) == '.')
            {
                canBeBig = false;
                _position++;
                if (At(_position) is >= '0' and <= '9' or '_')
                {
                    Digits(10);
                }
            }

            if ((At(_position) | 32) == 'e')
            {
                canBeBig = false;
                _position += At(_position + 1) is '+' or '-' ? 2 : 1;
                Digits(10);
            }
        }

        // Each _ is between two digits.
        void Digits(int radix)
        {
            var isAfterDigit = false;
            for (; At(_position) is var c && (c == '_' || char.IsAsciiHexDigit(c) && (c <= '9' ? c - '0' : (c | 32) - 'a' + 10) < radix); _position++)
            {
                if (c == '_' && !isAfterDigit)
                {
                    throw Wrong();
                }

                isAfterDigit = c != '_';
            }

            if (!isAfterDigit)
            {
                throw Wrong();
            }
        }

        SyntaxException Wrong() => Error("The number isn't written in a right way.", start);
    }

    private void ScanString(char quote)
    {
        var start = ++_position;
        while (true)
        {
            var length = _source.AsSpan(_position).IndexOfAny([quote, '\\', '\n', '\r']);
            if (length < 0 || _source[_position + length] is '\n' or '\r')
            {
                throw Error("The string has no end.", start - 1);
            }

            _position += length;
            if (_source[_position] == quote)
            {
                break;
            }

            // The last character of the file can be a backslash.
            _position = Math.Min(_position + (At(_position + 1) == '\r' && At(_position + 2) == '\n' ? 3 : 2), _source.Length);
        }

        _token = T.String;
        _value = null;
        _position++;
    }

    /// <summary>What a string is, without quotes and escapes.</summary>
    internal static string ValueOf(ReadOnlySpan<char> literal)
    {
        literal = literal[1..^1];
        if (!literal.Contains('\\'))
        {
            return literal.ToString();
        }

        var value = new StringBuilder();
        var reader = new Parser(literal.ToString(), default);
        for (var i = 0; i < literal.Length;)
        {
            if (literal[i] != '\\')
            {
                value.Append(literal[i++]);
                continue;
            }

            i++;
            value.Append(reader.ReadEscape(ref i));
        }

        return value.ToString();
    }

    /// <summary>The number in an escape, which has a certain length.</summary>
    private int ReadHex(ref int position, int length)
    {
        var code = 0;
        for (var i = 0; i < length; i++)
        {
            code = char.IsAsciiHexDigit(At(position)) ? code * 16 + Convert.ToInt32(At(position).ToString(), 16) : throw Error("The escape isn't a character.", position);
            position++;
        }

        return code;
    }

    private string ReadEscape(ref int position)
    {
        var c = At(position++);
        switch (c)
        {
            case 'n': return "\n";
            case 't': return "\t";
            case 'r': return "\r";
            case 'b': return "\b";
            case 'f': return "\f";
            case 'v': return "\v";
            case '\r' when At(position) == '\n': position++; return "";
            case '\n' or '\r' or '\u2028' or '\u2029': return "";
            case 'x':
                return ((char)ReadHex(ref position, 2)).ToString();
            case 'u' when At(position) == '{':
                var code = 0;
                var start = ++position;
                while (code <= 0x10ffff && At(position) != '}')
                {
                    code = code * 16 + ReadHex(ref position, 1);
                }

                position = code > 0x10ffff || position == start ? throw Error("The escape isn't a character.", start) : position + 1;
                return code is >= 0xd800 and < 0xe000 ? ((char)code).ToString() : char.ConvertFromUtf32(code);
            case 'u':
                return ((char)ReadHex(ref position, 4)).ToString();
            case >= '0' and <= '7':
                var value = c - '0';
                while (At(position) is >= '0' and <= '7' and var digit && value * 8 + digit - '0' < 256)
                {
                    value = value * 8 + digit - '0';
                    position++;
                }

                return ((char)value).ToString();
            default: return c.ToString();
        }
    }

    /// <summary>Reads up to the end of a template, or to the next expression in it.</summary>
    private void ScanTemplate()
    {
        while (true)
        {
            switch (At(_position))
            {
                case '`':
                    _position++;
                    _token = T.Template;
                    return;
                case '$' when At(_position + 1) == '{':
                    _position += 2;
                    _token = T.TemplateHead;
                    return;
                case '\\':
                    _position += 2;
                    break;
                case '\0' when _position >= _source.Length:
                    throw Error("The template has no end.", _start);
                default:
                    _position++;
                    break;
            }
        }
    }

    /// <summary>Reads a regular expression, when the token is / or /= and an expression begins there.</summary>
    private void ScanRegex()
    {
        _position = _start + 1;
        for (var isInClass = false; ; _position++)
        {
            switch (At(_position))
            {
                case '\\' when At(_position + 1) is not ('\n' or '\r' or '\u2028' or '\u2029'): _position++; break;
                case '[': isInClass = true; break;
                case ']': isInClass = false; break;
                case '\\' or '\n' or '\r' or '\u2028' or '\u2029' or '\0' when At(_position) != '\0' || _position >= _source.Length:
                    throw Error("The regular expression has no end.", _start);
                case '/' when !isInClass:
                    _position++;
                    while (IsNamePart(At(_position)))
                    {
                        _position++;
                    }

                    _token = T.Regex;
                    _end = _position;
                    return;
            }
        }
    }

    /// <summary>Goes to the next part of what is in an element, right after the token.</summary>
    private void NextChild()
    {
        _previousEnd = _end;
        _start = _position = _end;
        if (At(_position) is '<' or '{')
        {
            _token = At(_position++) == '<' ? T.Lt : T.LBrace;
        }
        else
        {
            var length = _source.AsSpan(_position).IndexOfAny('<', '{');
            if (length < 0)
            {
                throw Error("The element has no end.", _position);
            }

            _position += length;
            _token = T.JsxText;
        }

        _end = _position;
    }

    /// <summary>Names of elements and attributes can have a - in them.</summary>
    private void ExtendJsxName()
    {
        if (At(_position) == '-')
        {
            while (IsNamePart(At(_position)) || At(_position) == '-')
            {
                _position++;
            }

            _end = _position;
            _value = _source[_start.._end];
            _token = T.Name;
        }
    }

    /// <summary>Goes to the value of an attribute, where \ is an ordinary character.</summary>
    private void NextAttributeValue()
    {
        _previousEnd = _end;
        SkipTrivia();
        _start = _position;
        if (At(_position) is '"' or '\'')
        {
            var end = _source.IndexOf(At(_position), _position + 1);
            _position = end < 0 ? throw Error("The value has no end.", _start) : end + 1;
            _token = T.String;
        }
        else
        {
            Scan();
        }

        _end = _position;
    }
}
