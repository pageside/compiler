using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Pageside.Engine;

// Text and regular expressions
public sealed partial class Realm
{
    private void AddString()
    {
        var type = Constructor("String", 1, StringPrototype, (_, a) => a.Count == 0 ? "" : a[0] is JsSymbol symbol ? symbol.ToString() : Runtime.ToStr(a[0]),
            (_, a) => new JsWrapper(StringPrototype, a.Count == 0 ? "" : Runtime.ToStr(a[0])));
        Method(type, "fromCharCode", 1, (_, a) => a.Count == 1 ? Runtime.CharText((char)Runtime.ToInt32(a[0])) : string.Concat(a.ToArray().Select(v => (char)Runtime.ToInt32(v))));
        Method(type, "fromCodePoint", 1, (_, a) => string.Concat(a.ToArray().Select(v => Runtime.ToInt32(v) is var code && code is >= 0xd800 and < 0xe000 ? ((char)code).ToString() : char.ConvertFromUtf32(code))));
        Method(type, "raw", 1, (_, a) =>
        {
            var texts = ListOf(Runtime.Get(a[0], "raw"));
            return string.Concat(texts.Select((t, i) => Runtime.ToStr(t) + (i < texts.Length - 1 && i + 1 < a.Count ? Runtime.ToStr(a[i + 1]) : "")));
        });

        var p = StringPrototype;
        void Add(string name, int length, Func<string, Args, object?> code) => Method(p, name, length, (self, a) =>
            code(self as string ?? (self is null or Null ? throw Runtime.TypeError($"String.prototype.{name} called on null or undefined") : Runtime.ToStr(self)), a));
        static int Clamp(object? value, int length, int missing = 0) => value is null ? missing : (int)Math.Clamp(Runtime.ToInteger(value), 0, length);

        foreach (var name in (ReadOnlySpan<string>)["toString", "valueOf"])
        {
            Method(p, name, 0, (self, _) => self switch
            {
                string text => text,
                JsWrapper { Value: string text } => text,
                _ => throw Runtime.TypeError($"String.prototype.{name} requires that 'this' be a String"),
            });
        }

        Add("charAt", 1, (s, a) => Runtime.ToInteger(a[0]) is var i && i >= 0 && i < s.Length ? Runtime.CharText(s[(int)i]) : "");
        Add("charCodeAt", 1, (s, a) => Runtime.ToInteger(a[0]) is var i && i >= 0 && i < s.Length ? Runtime.Box((int)s[(int)i]) : double.NaN);
        Add("codePointAt", 1, (s, a) => Runtime.ToInteger(a[0]) is var i && i >= 0 && i < s.Length
            ? Runtime.Box(char.IsHighSurrogate(s[(int)i]) && i + 1 < s.Length && char.IsLowSurrogate(s[(int)i + 1]) ? char.ConvertToUtf32(s[(int)i], s[(int)i + 1]) : s[(int)i]) : null);
        Add("at", 1, (s, a) => Runtime.ToInteger(a[0]) is var i && (i < 0 ? s.Length + i : i) is var j && j >= 0 && j < s.Length ? Runtime.CharText(s[(int)j]) : null);
        Add("indexOf", 1, (s, a) => Clamp(a[1], s.Length) is var from ? Runtime.Box(s.IndexOf(Runtime.ToStr(a[0]), from, StringComparison.Ordinal)) : null);
        Add("lastIndexOf", 1, (s, a) =>
        {
            var (what, from) = (Runtime.ToStr(a[0]), Runtime.ToNumber(a[1]));
            var end = double.IsNaN(from) ? s.Length : (int)Math.Clamp(from + what.Length, 0, s.Length);
            return Runtime.Box(s.AsSpan(0, end).LastIndexOf(what, StringComparison.Ordinal));
        });
        Add("includes", 1, (s, a) => Runtime.Box(s.IndexOf(Runtime.ToStr(a[0]), Clamp(a[1], s.Length), StringComparison.Ordinal) >= 0));
        Add("startsWith", 1, (s, a) => Runtime.Box(s.AsSpan(Clamp(a[1], s.Length)).StartsWith(Runtime.ToStr(a[0]), StringComparison.Ordinal)));
        Add("endsWith", 1, (s, a) => Runtime.Box(s.AsSpan(0, Clamp(a[1], s.Length, s.Length)).EndsWith(Runtime.ToStr(a[0]), StringComparison.Ordinal)));
        Add("slice", 2, (s, a) => (IndexFrom(a[0], s.Length, 0), IndexFrom(a[1], s.Length, s.Length)) is var (from, to) && from < to ? s[from..to] : "");
        Add("substring", 2, (s, a) => (Clamp(a[0], s.Length), Clamp(a[1], s.Length, s.Length)) is var (from, to) ? s[Math.Min(from, to)..Math.Max(from, to)] : null);
        Add("substr", 2, (s, a) => IndexFrom(a[0], s.Length, 0) is var from ? s.Substring(from, Clamp(a[1], s.Length - from, s.Length - from)) : null);
        Add("toLowerCase", 0, (s, _) => s.ToLowerInvariant());
        Add("toUpperCase", 0, (s, _) => s.ToUpperInvariant().Replace("ß", "SS"));
        Add("toLocaleLowerCase", 0, (s, a) => s.ToLower(CultureOf(a[0])));
        Add("toLocaleUpperCase", 0, (s, a) => s.ToUpper(CultureOf(a[0])).Replace("ß", "SS"));
        var spaces = Runtime.Whitespace.ToCharArray();
        Add("trim", 0, (s, _) => s.Trim(spaces));
        Add("trimStart", 0, (s, _) => s.TrimStart(spaces));
        Add("trimEnd", 0, (s, _) => s.TrimEnd(spaces));
        foreach (var isStart in (ReadOnlySpan<bool>)[true, false])
        {
            Add(isStart ? "padStart" : "padEnd", 2, (s, a) =>
            {
                var (length, with) = ((int)Math.Clamp(Runtime.ToInteger(a[0]), 0, 1 << 28), a[1] is null ? " " : Runtime.ToStr(a[1]));
                if (length <= s.Length || with.Length == 0)
                {
                    return s;
                }

                var pad = string.Concat(Enumerable.Repeat(with, (length - s.Length) / with.Length + 1))[..(length - s.Length)];
                return isStart ? pad + s : s + pad;
            });
        }

        Add("repeat", 1, (s, a) => Runtime.ToInteger(a[0]) is >= 0 and < 1 << 28 and var count ? new StringBuilder().Insert(0, s, (int)count).ToString() : throw Runtime.RangeError($"Invalid count value: {Runtime.ToStr(a[0])}"));
        Add("concat", 1, (s, a) => s + string.Concat(a.ToArray().Select(Runtime.ToStr)));
        Add("normalize", 0, (s, a) => s.Normalize(a[0] switch { "NFD" => NormalizationForm.FormD, "NFKC" => NormalizationForm.FormKC, "NFKD" => NormalizationForm.FormKD, _ => NormalizationForm.FormC }));
        Add("localeCompare", 1, (s, a) => Runtime.Box(Math.Sign(CultureOf(a[1]).CompareInfo.Compare(s, Runtime.ToStr(a[0])))));
        Add("isWellFormed", 0, (s, _) => Runtime.Box(WellFormed(s) == s));
        Add("toWellFormed", 0, (s, _) => WellFormed(s));
        Method(p, JsSymbol.Iterator, "[Symbol.iterator]", 0, (self, _) => new JsSteps(IteratorPrototype, new TextSteps(Runtime.ToStr(self))));

        Add("split", 2, (s, a) =>
        {
            var limit = a[1] is null ? int.MaxValue : (int)Math.Min(int.MaxValue, (uint)Runtime.ToInt32(a[1]));
            if (a[0] is JsRegExp regex)
            {
                return Array(regex.Split(s).Take(limit));
            }

            if (a[0] is null)
            {
                return Array(s);
            }

            var by = Runtime.ToStr(a[0]);
            return by.Length == 0 ? Array(s.Take(limit).Select(c => (object?)Runtime.CharText(c))) : Array(s.Split(by).Take(limit));
        });
        Add("replace", 2, (s, a) => a[0] is JsRegExp regex ? regex.Replace(s, a[1]) : ReplaceText(s, Runtime.ToStr(a[0]), a[1], isAll: false));
        Add("replaceAll", 2, (s, a) => a[0] is JsRegExp regex ? regex.Replace(s, a[1]) : ReplaceText(s, Runtime.ToStr(a[0]), a[1], isAll: true));
        Add("match", 1, (s, a) => (a[0] as JsRegExp ?? new JsRegExp(RegExpPrototype, a[0] is null ? "" : Runtime.ToStr(a[0]), "")).Match(this, s));
        Add("matchAll", 1, (s, a) =>
        {
            var from = a[0] as JsRegExp;
            var regex = new JsRegExp(RegExpPrototype, from?.Source ?? Runtime.ToStr(a[0]), from?.Flags ?? "g");
            return Steps(All());
            IEnumerable<object?> All()
            {
                for (var position = 0; position <= s.Length && regex.Find(s, position) is { Success: true } match; position = match.Length == 0 ? match.Index + 1 : match.Index + match.Length)
                {
                    yield return regex.ResultOf(this, s, match);
                }
            }
        });
        Add("search", 1, (s, a) => (a[0] as JsRegExp ?? new JsRegExp(RegExpPrototype, Runtime.ToStr(a[0]), "")).Find(s, 0) is { Success: true } match ? Runtime.Box(match.Index) : Runtime.Box(-1));

        AddUri();
    }

    private static string WellFormed(string text)
    {
        char[]? changed = null;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                changed ??= text.ToCharArray();
                changed[i] = '\ufffd';
            }
        }

        return changed is null ? text : new(changed);
    }

    private static string ReplaceText(string text, string what, object? with, bool isAll)
    {
        var result = new StringBuilder();
        var position = 0;
        for (var at = text.IndexOf(what, StringComparison.Ordinal); at >= 0; at = at + Math.Max(1, what.Length) is var next && next <= text.Length ? text.IndexOf(what, next, StringComparison.Ordinal) : -1)
        {
            result.Append(text, position, at - position);
            if (Runtime.TypeIs(with, "function"))
            {
                result.Append(Runtime.ToStr(Runtime.Call(with, null, what, Runtime.Box(at), text)));
            }
            else
            {
                Expand(result, Runtime.ToStr(with), text, at, what, [], null);
            }

            position = at + what.Length;
            if (!isAll)
            {
                break;
            }
        }

        return result.Append(text, position, text.Length - position).ToString();
    }

    /// <summary>Writes what a text such as $1 stands for.</summary>
    internal static void Expand(StringBuilder to, string with, string text, int index, string match, object?[] groups, Dictionary<string, int>? names)
    {
        for (var i = 0; i < with.Length; i++)
        {
            if (with[i] != '$' || i + 1 == with.Length)
            {
                to.Append(with[i]);
                continue;
            }

            var next = with[++i];
            switch (next)
            {
                case '$': to.Append('$'); break;
                case '&': to.Append(match); break;
                case '`': to.Append(text, 0, index); break;
                case '\'': to.Append(text, index + match.Length, text.Length - index - match.Length); break;
                case >= '0' and <= '9':
                    var number = next - '0';
                    if (i + 1 < with.Length && char.IsAsciiDigit(with[i + 1]) && number * 10 + with[i + 1] - '0' is var longer && longer <= groups.Length && longer > 0)
                    {
                        number = longer;
                        i++;
                    }

                    if (number == 0 || number > groups.Length)
                    {
                        to.Append('$').Append(next);
                    }
                    else
                    {
                        to.Append(groups[number - 1] as string);
                    }

                    break;
                case '<' when names is not null && with.IndexOf('>', i) is > 0 and var end:
                    to.Append(names.TryGetValue(with[(i + 1)..end], out var group) ? groups[group - 1] as string : null);
                    i = end;
                    break;
                default: to.Append('$').Append(next); break;
            }
        }
    }

    // encodeURIComponent and the others

    private void AddUri()
    {
        const string Always = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.!~*'()";
        static string Encode(string text, string plain)
        {
            var result = new StringBuilder(text.Length);
            Span<byte> bytes = stackalloc byte[4];
            for (var i = 0; i < text.Length; i++)
            {
                if (plain.Contains(text[i]))
                {
                    result.Append(text[i]);
                    continue;
                }

                if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var used) != System.Buffers.OperationStatus.Done)
                {
                    throw Runtime.Error((JsObject)((JsObject)Current.Global.Get("URIError")!).Get("prototype")!, "URI malformed");
                }

                i += used - 1;
                foreach (var b in bytes[..rune.EncodeToUtf8(bytes)])
                {
                    result.Append(CultureInfo.InvariantCulture, $"%{b:X2}");
                }
            }

            return result.ToString();
        }

        static string Decode(string text, string kept)
        {
            var result = new StringBuilder(text.Length);
            var bytes = new List<byte>();
            for (var i = 0; i < text.Length;)
            {
                if (text[i] != '%')
                {
                    result.Append(text[i++]);
                    continue;
                }

                bytes.Clear();
                var start = i;
                while (i + 2 < text.Length + 0 && text[i] == '%' && byte.TryParse(text.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b))
                {
                    bytes.Add(b);
                    i += 3;
                    if (b < 0x80)
                    {
                        break;
                    }
                }

                try
                {
                    var part = bytes.Count == 0 ? throw new DecoderFallbackException() : new UTF8Encoding(false, true).GetString([.. bytes]);
                    result.Append(part.Length == 1 && kept.Contains(part[0]) ? text[start..i] : part);
                }
                catch (DecoderFallbackException)
                {
                    throw Runtime.Error((JsObject)((JsObject)Current.Global.Get("URIError")!).Get("prototype")!, "URI malformed");
                }
            }

            return result.ToString();
        }

        Method(Global, "encodeURIComponent", 1, (_, a) => Encode(Runtime.ToStr(a[0]), Always));
        Method(Global, "encodeURI", 1, (_, a) => Encode(Runtime.ToStr(a[0]), Always + ";/?:@&=+$,#"));
        Method(Global, "decodeURIComponent", 1, (_, a) => Decode(Runtime.ToStr(a[0]), ""));
        Method(Global, "decodeURI", 1, (_, a) => Decode(Runtime.ToStr(a[0]), ";/?:@&=+$,#"));
    }

    // RegExp

    private void AddRegExp()
    {
        static JsRegExp Self(object? self) => self as JsRegExp ?? throw Runtime.TypeError("Receiver is not a RegExp");
        JsObject Make(Args a) => a[0] is JsRegExp from
            ? new JsRegExp(RegExpPrototype, from.Source, a[1] is null ? from.Flags : Runtime.ToStr(a[1]))
            : new JsRegExp(RegExpPrototype, a[0] is null ? "(?:)" : Runtime.ToStr(a[0]), a[1] is null ? "" : Runtime.ToStr(a[1]));
        Constructor("RegExp", 2, RegExpPrototype, (_, a) => a[0] is JsRegExp same && a[1] is null ? same : Make(a), (_, a) => Make(a));
        Method(RegExpPrototype, "exec", 1, (self, a) => Self(self).Exec(this, Runtime.ToStr(a[0])));
        Method(RegExpPrototype, "test", 1, (self, a) => Runtime.Box(Self(self).Test(Runtime.ToStr(a[0]))));
        Method(RegExpPrototype, "toString", 0, (self, _) => $"/{Self(self).Source}/{Self(self).Flags}");
        Getter(RegExpPrototype, "source", (self, _) => Self(self).Source);
        Getter(RegExpPrototype, "flags", (self, _) => Self(self).Flags);
        foreach (var (name, flag) in (ReadOnlySpan<(string, char)>)[("global", 'g'), ("ignoreCase", 'i'), ("multiline", 'm'), ("dotAll", 's'), ("unicode", 'u'), ("sticky", 'y'), ("hasIndices", 'd')])
        {
            Getter(RegExpPrototype, name, (self, _) => Runtime.Box(Self(self).Flags.Contains(flag)));
        }
    }
}

public sealed class JsRegExp : JsObject
{
    private static readonly Shape s_root = Shape.NewRoot();
    private static readonly ConcurrentDictionary<(string, string), Pattern> s_patterns = new();

    private sealed class Pattern(Regex regex, Dictionary<string, int>? names)
    {
        private const int Often = 2000;

        private volatile Regex _regex = regex;
        private int _uses;

        public Dictionary<string, int>? Names { get; } = names;

        public Regex Regex
        {
            get
            {
                // Making it into code takes a while, so it is only for those that are used a lot.
                if (_uses < Often && ++_uses == Often)
                {
                    ThreadPool.QueueUserWorkItem(_ => _regex = new(_regex.ToString(), _regex.Options | RegexOptions.Compiled, _regex.MatchTimeout));
                }

                return _regex;
            }
        }
    }

    private readonly Pattern _pattern;
    private object? _lastIndex = Runtime.Box(0);

    public JsRegExp(JsObject proto, string source, string flags)
        : base(proto, s_root)
    {
        (Source, Flags) = (source, string.Concat(flags.Order()));
        try
        {
            _pattern = s_patterns.GetOrAdd((source, flags), static key => Translate(key.Item1, key.Item2));
        }
        catch (ArgumentException e)
        {
            throw Runtime.Error(Realm.Current.SyntaxErrorPrototype, $"Invalid regular expression: /{source}/: {e.Message}");
        }
    }

    public string Source { get; }
    public string Flags { get; }

    public override string Class => "RegExp";

    private bool IsGlobal => Flags.Contains('g');

    public override bool TryGetOwn(object key, out object? value, out P flags)
    {
        if (key is "lastIndex")
        {
            (value, flags) = (_lastIndex, P.Writable);
            return true;
        }

        return base.TryGetOwn(key, out value, out flags);
    }

    public override bool TrySet(object key, object? value)
    {
        if (key is "lastIndex")
        {
            _lastIndex = value;
            return true;
        }

        return base.TrySet(key, value);
    }

    public Match Find(string text, int from) => _pattern.Regex.Match(text, from);

    /// <summary>The next match. With g or y, it is after the one before.</summary>
    public Match? FindNext(string text)
    {
        var isSticky = Flags.Contains('y');
        if (!IsGlobal && !isSticky)
        {
            // Most often there is no match, and then this makes nothing.
            var regex = _pattern.Regex;
            return regex.IsMatch(text) ? regex.Match(text) : null;
        }

        var from = Runtime.ToInteger(_lastIndex);
        var match = from > text.Length ? null : Find(text, (int)from);
        if (match is not { Success: true } || isSticky && match.Index != from)
        {
            _lastIndex = Runtime.Box(0);
            return null;
        }

        _lastIndex = Runtime.Box(match.Index + match.Length);
        return match;
    }

    public bool Test(string text) => IsGlobal || Flags.Contains('y') ? FindNext(text) is not null : _pattern.Regex.IsMatch(text);

    public object? Exec(Realm realm, string text) => FindNext(text) is { } match ? ResultOf(realm, text, match) : Null.Value;

    private static object?[] GroupsOf(Match match)
    {
        var groups = new object?[match.Groups.Count - 1];
        for (var i = 0; i < groups.Length; i++)
        {
            groups[i] = match.Groups[i + 1] is { Success: true } group ? group.Value : null;
        }

        return groups;
    }

    private JsObject? NamesOf(Realm realm, object?[] groups)
    {
        if (_pattern.Names is not { } names)
        {
            return null;
        }

        var named = new JsObject(null);
        foreach (var (name, number) in names)
        {
            named.Add(name, groups[number - 1], P.All);
        }

        return named;
    }

    public JsArray ResultOf(Realm realm, string text, Match match)
    {
        var groups = GroupsOf(match);
        var result = new JsArray(realm.ArrayPrototype, [match.Value, .. groups]);
        result.Add("index", Runtime.Box(match.Index), P.All);
        result.Add("input", text, P.All);
        result.Add("groups", NamesOf(realm, groups), P.All);
        return result;
    }

    public object? Match(Realm realm, string text)
    {
        if (!IsGlobal)
        {
            return Exec(realm, text);
        }

        _lastIndex = Runtime.Box(0);
        var all = new JsArray(realm.ArrayPrototype, []);
        for (var match = Find(text, 0); match.Success; match = match.NextMatch())
        {
            all.Push(match.Value);
        }

        return all.Count == 0 ? Null.Value : all;
    }

    public string Replace(string text, object? with)
    {
        var match = IsGlobal ? Find(text, 0) : FindNext(text);
        if (match is not { Success: true })
        {
            return text;
        }

        var (result, position, isFunction) = (new StringBuilder(), 0, Runtime.TypeIs(with, "function"));
        var template = isFunction ? "" : Runtime.ToStr(with);
        var isPlain = !isFunction && !template.Contains('$');
        for (; match.Success; match = match.NextMatch())
        {
            result.Append(text, position, match.Index - position);
            if (isPlain)
            {
                result.Append(template);
            }
            else if (isFunction)
            {
                var groups = GroupsOf(match);
                List<object?> arguments = [match.Value, .. groups, Runtime.Box(match.Index), text];
                if (NamesOf(Realm.Current, groups) is { } names)
                {
                    arguments.Add(names);
                }

                result.Append(Runtime.ToStr(Runtime.CallWith(with, null, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(arguments))));
            }
            else
            {
                Realm.Expand(result, template, text, match.Index, match.Value, GroupsOf(match), _pattern.Names);
            }

            position = match.Index + match.Length;
            if (!IsGlobal)
            {
                break;
            }
        }

        return result.Append(text, position, text.Length - position).ToString();
    }

    public IEnumerable<object?> Split(string text)
    {
        if (text.Length == 0)
        {
            if (!Find(text, 0).Success)
            {
                yield return text;
            }

            yield break;
        }

        var position = 0;
        for (var match = Find(text, 0); match.Success; match = match.NextMatch())
        {
            if (match.Length == 0 && (match.Index == position || match.Index >= text.Length) || match.Index + match.Length > text.Length)
            {
                continue;
            }

            yield return text[position..match.Index];
            foreach (var group in GroupsOf(match))
            {
                yield return group;
            }

            position = match.Index + match.Length;
        }

        yield return text[position..];
    }

    // The same pattern as .NET writes it.
    private static Pattern Translate(string source, string flags)
    {
        const string LineEnds = @"\n\r\u2028\u2029";
        const string Word = "a-zA-Z0-9_";
        const string Space = @"\t\n\v\f\r \u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000\ufeff";
        var (isMultiline, isDotAll, isUnicode) = (flags.Contains('m'), flags.Contains('s'), flags.Contains('u') || flags.Contains('v'));
        var result = new StringBuilder();
        var names = new Dictionary<string, int>();
        var groups = 0;
        var isInClass = false;

        // The names come first, since \k can be before its group.
        for (var i = 0; i < source.Length; i++)
        {
            switch (source[i])
            {
                case '\\': i++; break;
                case '[': isInClass = true; break;
                case ']': isInClass = false; break;
                case '(' when !isInClass:
                    if (i + 1 < source.Length && source[i + 1] != '?')
                    {
                        groups++;
                    }
                    else if (i + 3 < source.Length && source[i + 2] == '<' && source[i + 3] is not ('=' or '!'))
                    {
                        names[source[(i + 3)..source.IndexOf('>', i)]] = ++groups;
                    }

                    break;
            }
        }

        isInClass = false;
        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            if (c == '\\' && i + 1 < source.Length)
            {
                c = source[++i];
                switch (c)
                {
                    case 'd': result.Append(isInClass ? "0-9" : "[0-9]"); break;
                    case 'D': result.Append(isInClass ? @"\D" : "[^0-9]"); break;
                    case 'w': result.Append(isInClass ? Word : $"[{Word}]"); break;
                    case 'W': result.Append(isInClass ? @"\W" : $"[^{Word}]"); break;
                    case 's': result.Append(isInClass ? Space : $"[{Space}]"); break;
                    case 'S': result.Append(isInClass ? @"\S" : $"[^{Space}]"); break;
                    case 'b' when isInClass: result.Append(@"\b"); break;
                    case 'b': result.Append($"(?:(?<=[{Word}])(?![{Word}])|(?<![{Word}])(?=[{Word}]))"); break;
                    case 'B': result.Append($"(?:(?<=[{Word}])(?=[{Word}])|(?<![{Word}])(?![{Word}]))"); break;
                    case 'n' or 'r' or 't' or 'f' or 'v': result.Append('\\').Append(c); break;
                    case '0' when i + 1 >= source.Length || !char.IsAsciiDigit(source[i + 1]): result.Append(@"\u0000"); break;
                    case >= '1' and <= '9' when !isInClass:
                        var number = c - '0';
                        while (i + 1 < source.Length && char.IsAsciiDigit(source[i + 1]) && number * 10 + source[i + 1] - '0' <= groups)
                        {
                            number = number * 10 + source[++i] - '0';
                        }

                        // A group that isn't a part of the match is empty.
                        result.Append(number > groups ? $"\\u{number:x4}" : $"(?({number})\\{number})");
                        break;
                    case 'k' when names.Count > 0:
                        var end = source.IndexOf('>', i);
                        result.Append(CultureInfo.InvariantCulture, $"(?({names[source[(i + 2)..end]]})\\{names[source[(i + 2)..end]]})");
                        i = end;
                        break;
                    case 'u' when i + 1 < source.Length && source[i + 1] == '{' && isUnicode:
                        end = source.IndexOf('}', i);
                        foreach (var part in char.ConvertFromUtf32(Convert.ToInt32(source[(i + 2)..end], 16)))
                        {
                            result.Append(CultureInfo.InvariantCulture, $"\\u{(int)part:x4}");
                        }

                        i = end;
                        break;
                    case 'u' or 'x':
                        var length = c == 'u' ? 4 : 2;
                        if (i + length < source.Length && source.AsSpan(i + 1, length).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0)
                        {
                            result.Append(@"\u").Append(source.AsSpan(i + 1, length).ToString().PadLeft(4, '0'));
                            i += length;
                        }
                        else
                        {
                            result.Append(c);
                        }

                        break;
                    case 'c' when i + 1 < source.Length: result.Append(CultureInfo.InvariantCulture, $"\\u{source[++i] % 32:x4}"); break;
                    case 'p' or 'P' when isUnicode:
                        end = source.IndexOf('}', i);
                        var name = source[(i + 2)..end];
                        result.Append('\\').Append(c).Append('{').Append(name switch { "Letter" or "Alphabetic" => "L", "Number" => "N", "Punctuation" => "P", "Uppercase" => "Lu", "Lowercase" => "Ll", _ => name[(name.IndexOf('=') + 1)..] }).Append('}');
                        i = end;
                        break;
                    default: result.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}"); break;
                }

                continue;
            }

            if (isInClass)
            {
                isInClass = c != ']';
                result.Append(c == '[' ? "\\[" : c.ToString());
                continue;
            }

            switch (c)
            {
                case '[' when source.AsSpan(i).StartsWith("[^]"):
                    result.Append(@"[\s\S]");
                    i += 2;
                    break;
                case '[' when source.AsSpan(i).StartsWith("[]"):
                    result.Append("(?!)");
                    i++;
                    break;
                case '[':
                    isInClass = true;
                    result.Append('[');
                    if (i + 1 < source.Length && source[i + 1] == '^')
                    {
                        result.Append('^');
                        i++;
                    }

                    break;
                case '.': result.Append(isDotAll ? @"[\s\S]" : $"[^{LineEnds}]"); break;
                case '^': result.Append(isMultiline ? $"(?<=\\A|[{LineEnds}])" : @"\A"); break;
                case '$': result.Append(isMultiline ? $"(?=[{LineEnds}]|\\z)" : @"\z"); break;
                case '(' when i + 3 < source.Length && source[i + 1] == '?' && source[i + 2] == '<' && source[i + 3] is not ('=' or '!'):
                    // .NET counts groups with names last, so they are without one.
                    result.Append('(');
                    i = source.IndexOf('>', i);
                    break;
                default: result.Append(c); break;
            }
        }

        var options = RegexOptions.CultureInvariant | (flags.Contains('i') ? RegexOptions.IgnoreCase : RegexOptions.None);
        // Only a pattern that repeats groups, or repeats many times, can take a very long time. Looking at the clock isn't free.
        var isSlow = source.Contains(")*") || source.Contains(")+") || source.Contains("){") || source.AsSpan().CountAny('*', '+', '{') > 2;
        var limit = isSlow ? TimeSpan.FromSeconds(5) : Regex.InfiniteMatchTimeout;
        return new(new(result.ToString(), options, limit), names.Count > 0 ? names : null);
    }
}
