using System.Globalization;
using System.Text;

namespace Pageside.Engine;

// Text
public sealed partial class Realm
{
    private void AddString()
    {
        const string TooLong = "Invalid string length";
        var p = StringPrototype;
        var type = Constructor("String", 1, p, (_, a) => a.Count == 0 ? "" : a[0] is JsSymbol symbol ? symbol.ToString() : Runtime.ToStr(a[0]),
            (_, a) => new JsWrapper(p, a.Count == 0 ? "" : Runtime.ToStr(a[0])));
        Method(type, "fromCharCode", 1, (_, a) => a.Count == 1 ? Runtime.CharText((char)Runtime.ToInt32(a[0])) : string.Concat(a.ToArray().Select(v => (char)Runtime.ToInt32(v))));
        Method(type, "fromCodePoint", 1, (_, a) =>
        {
            var text = new StringBuilder(a.Count);
            foreach (var value in a.ToArray())
            {
                var code = Runtime.ToNumber(value);
                if (code is not (>= 0 and <= 0x10ffff) || code != Math.Floor(code))
                {
                    throw Runtime.RangeError($"Invalid code point {Runtime.ToStr(value)}");
                }

                _ = code <= char.MaxValue ? text.Append((char)code) : text.Append(char.ConvertFromUtf32((int)code));
            }

            return text.ToString();
        });
        Method(type, "raw", 1, (_, a) =>
        {
            var parts = Runtime.ToObject(Runtime.ToObject(a[0]).Get("raw"));
            var count = Runtime.LengthOf(parts);
            var text = new StringBuilder();
            for (var i = 0.0; i < count; i++)
            {
                text.Append(Runtime.ToStr(Runtime.GetIndex(parts, i)));
                if (i + 1 < count && i + 1 < a.Count)
                {
                    text.Append(Runtime.ToStr(a[(int)i + 1]));
                }
            }

            return text.ToString();
        });

        static object Something(object? self, string name) => Runtime.IsNullish(self) ? throw Runtime.TypeError($"String.prototype.{name} called on null or undefined") : self!;
        void Add(string name, int length, Func<string, Args, object?> code) => Method(p, name, length, (self, a) => code(self as string ?? Runtime.ToStr(Something(self, name)), a));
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

        Add("indexOf", 1, (s, a) => Runtime.ToStr(a[0]) is var what ? Runtime.Box(s.IndexOf(what, Clamp(a[1], s.Length), StringComparison.Ordinal)) : null);
        Add("lastIndexOf", 1, (s, a) =>
        {
            var (what, from) = (Runtime.ToStr(a[0]), Runtime.ToNumber(a[1]));
            var end = double.IsNaN(from) ? s.Length : (int)Math.Min(Math.Max(0, Math.Truncate(from)) + what.Length, s.Length);
            return Runtime.Box(s.AsSpan(0, end).LastIndexOf(what, StringComparison.Ordinal));
        });
        static string Plain(object? value, string name) =>
            IsRegExp(value) ? throw Runtime.TypeError($"First argument to String.prototype.{name} must not be a regular expression") : Runtime.ToStr(value);
        Add("includes", 1, (s, a) => Plain(a[0], "includes") is var what ? Runtime.Box(s.IndexOf(what, Clamp(a[1], s.Length), StringComparison.Ordinal) >= 0) : null);
        Add("startsWith", 1, (s, a) => Plain(a[0], "startsWith") is var what ? Runtime.Box(s.AsSpan(Clamp(a[1], s.Length)).StartsWith(what, StringComparison.Ordinal)) : null);
        Add("endsWith", 1, (s, a) => Plain(a[0], "endsWith") is var what ? Runtime.Box(s.AsSpan(0, Clamp(a[1], s.Length, s.Length)).EndsWith(what, StringComparison.Ordinal)) : null);

        Add("slice", 2, (s, a) => (IndexFrom(a[0], s.Length, 0), IndexFrom(a[1], s.Length, s.Length)) is var (from, to) && from < to ? s[from..to] : "");
        Add("substring", 2, (s, a) => (Clamp(a[0], s.Length), Clamp(a[1], s.Length, s.Length)) is var (from, to) ? s[Math.Min(from, to)..Math.Max(from, to)] : null);
        Add("substr", 2, (s, a) => IndexFrom(a[0], s.Length, 0) is var from ? s.Substring(from, Clamp(a[1], s.Length - from, s.Length - from)) : null);
        Add("toLowerCase", 0, (s, _) => LowerCase(s));
        Add("toUpperCase", 0, (s, _) => UpperCase(s));
        Add("toLocaleLowerCase", 0, (s, a) => LowerCase(s, IsTurkish(a[0])));
        Add("toLocaleUpperCase", 0, (s, a) => UpperCase(s, IsTurkish(a[0])));
        var spaces = Runtime.Whitespace.ToCharArray();
        Add("trim", 0, (s, _) => s.Trim(spaces));
        Add("trimStart", 0, (s, _) => s.TrimStart(spaces));
        Add("trimEnd", 0, (s, _) => s.TrimEnd(spaces));
        p.Define("trimLeft", p.Get("trimStart"), P.Hidden);
        p.Define("trimRight", p.Get("trimEnd"), P.Hidden);
        foreach (var isStart in (ReadOnlySpan<bool>)[true, false])
        {
            Add(isStart ? "padStart" : "padEnd", 1, (s, a) =>
            {
                var length = Runtime.ToLength(a[0]);
                if (length <= s.Length || (a[1] is null ? " " : Runtime.ToStr(a[1])) is var with && with.Length == 0)
                {
                    return s;
                }

                var count = length <= MaxText ? (int)length - s.Length : throw Runtime.RangeError(TooLong);
                var pad = string.Create(count, with, static (to, with) =>
                {
                    for (var i = 0; i < to.Length; i++)
                    {
                        to[i] = with[i % with.Length];
                    }
                });
                return isStart ? pad + s : s + pad;
            });
        }

        Add("repeat", 1, (s, a) =>
        {
            var count = Runtime.ToInteger(a[0]);
            return count is < 0 or double.PositiveInfinity ? throw Runtime.RangeError($"Invalid count value: {Runtime.ToStr(a[0])}")
                : s.Length == 0 || count == 0 ? "" : s.Length * count > MaxText ? throw Runtime.RangeError(TooLong) : count == 1 ? s
                : s.Length == 1 ? new string(s[0], (int)count) : new StringBuilder(s.Length * (int)count).Insert(0, s, (int)count).ToString();
        });
        Add("concat", 1, (s, a) => s + string.Concat(a.ToArray().Select(Runtime.ToStr)));
        Add("normalize", 0, (s, a) => Normalize(s, (a[0] is null ? "NFC" : Runtime.ToStr(a[0])) switch
        {
            "NFC" => NormalizationForm.FormC,
            "NFD" => NormalizationForm.FormD,
            "NFKC" => NormalizationForm.FormKC,
            "NFKD" => NormalizationForm.FormKD,
            _ => throw Runtime.RangeError("The normalization form should be one of NFC, NFD, NFKC, NFKD."),
        }));
        Add("localeCompare", 1, (s, a) => Runtime.ToStr(a[0]) is var other
            ? Runtime.Box(CompareTexts(s, other, a[1], a[2])) : null);
        Add("isWellFormed", 0, (s, _) => Runtime.Box(WellFormed(s) == s));
        Add("toWellFormed", 0, (s, _) => WellFormed(s));
        Method(p, JsSymbol.Iterator, "[Symbol.iterator]", 0, (self, _) => new JsSteps(StringIteratorPrototype, new TextSteps(Runtime.ToStr(Something(self, "[Symbol.iterator]")))));

        // Those that let another object do the work, such as a regular expression.
        static bool Asks(object? other, JsSymbol symbol, object? self, object? more, out object? result)
        {
            var method = other is JsObject ? Runtime.GetMethod(other, symbol) : null;
            result = method is null ? null : symbol == JsSymbol.Replace || symbol == JsSymbol.Split ? Runtime.Call(method, other, self, more) : Runtime.Call(method, other, self);
            return method is not null;
        }

        Method(p, "split", 2, (self, a) =>
        {
            if (Asks(a[0], JsSymbol.Split, Something(self, "split"), a[1], out var result))
            {
                return result;
            }

            var s = Runtime.ToStr(self);
            var limit = a[1] is null ? int.MaxValue : (int)Math.Min(int.MaxValue, (uint)Runtime.ToInt32(a[1]));
            var by = Runtime.ToStr(a[0]);
            if (limit == 0)
            {
                return Array();
            }

            if (a[0] is null)
            {
                return Array(s);
            }

            if (by.Length == 0)
            {
                var characters = new object?[Math.Min(limit, s.Length)];
                for (var i = 0; i < characters.Length; i++)
                {
                    characters[i] = Runtime.CharText(s[i]);
                }

                return new JsArray(ArrayPrototype, characters);
            }

            object?[] parts = s.Split(by);
            return new JsArray(ArrayPrototype, parts.Length > limit ? parts[..limit] : [.. parts]);
        });
        foreach (var isAll in (ReadOnlySpan<bool>)[false, true])
        {
            var name = isAll ? "replaceAll" : "replace";
            Method(p, name, 2, (self, a) =>
            {
                Something(self, name);
                if (a[0] is JsRegExp expression && IsUsual(expression) && (!isAll || expression.IsGlobal))
                {
                    return Replace(expression, Runtime.ToStr(self), a[1]);
                }

                if (isAll)
                {
                    CheckGlobal(a[0], name);
                }

                return Asks(a[0], JsSymbol.Replace, self, a[1], out var result) ? result : ReplaceText(Runtime.ToStr(self), Runtime.ToStr(a[0]), a[1], isAll);
            });
        }

        static void CheckGlobal(object? value, string name)
        {
            if (IsRegExp(value) && ((JsObject)value!).Get("flags") is var flags && !Runtime.ToStr(Something(flags, name)).Contains('g'))
            {
                throw Runtime.TypeError($"String.prototype.{name} called with a non-global RegExp argument");
            }
        }

        foreach (var (name, symbol, flags) in (ReadOnlySpan<(string, JsSymbol, string)>)[("match", JsSymbol.Match, ""), ("matchAll", JsSymbol.MatchAll, "g"), ("search", JsSymbol.Search, "")])
        {
            Method(p, name, 1, (self, a) =>
            {
                Something(self, name);
                if (name == "matchAll")
                {
                    CheckGlobal(a[0], name);
                }

                if (Asks(a[0], symbol, self, null, out var result))
                {
                    return result;
                }

                var s = Runtime.ToStr(self);
                var expression = NewRegExp(a[0], flags);
                return Runtime.Call(expression.Get(symbol), expression, s);
            });
        }

        // The old ones that write HTML.
        foreach (var (name, tag, attribute) in (ReadOnlySpan<(string, string, string)>)[("anchor", "a", "name"), ("big", "big", ""), ("blink", "blink", ""), ("bold", "b", ""), ("fixed", "tt", ""), ("fontcolor", "font", "color"),
            ("fontsize", "font", "size"), ("italics", "i", ""), ("link", "a", "href"), ("small", "small", ""), ("strike", "strike", ""), ("sub", "sub", ""), ("sup", "sup", "")])
        {
            Add(name, attribute.Length > 0 ? 1 : 0, (s, a) => $"<{tag}{(attribute.Length > 0 ? $" {attribute}=\"{Runtime.ToStr(a[0]).Replace("\"", "&quot;")}\"" : "")}>{s}</{tag}>");
        }

        AddUri();
    }

    /// <summary>How long a text can be, which is as long as in V8.</summary>
    private const int MaxText = (1 << 29) - 24;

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

    // Halves of characters stay as they are.
    private static string Normalize(string text, NormalizationForm form)
    {
        if (Ascii.IsValid(text))
        {
            return text;
        }

        var result = new StringBuilder();
        var from = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && !char.IsSurrogate(text[i]))
            {
                continue;
            }

            if (i + 1 < text.Length && char.IsSurrogatePair(text[i], text[i + 1]))
            {
                i++;
                continue;
            }

            if (from == 0 && i == text.Length)
            {
                return SortMarks(text, form).Normalize(form);
            }

            result.Append(SortMarks(text[from..i], form).Normalize(form));
            if (i < text.Length)
            {
                result.Append(text[i]);
            }

            from = i + 1;
        }

        return result.ToString();
    }

    /// <summary>
    /// Puts the accents on a letter in the order that Unicode has for them, if they are many. .NET does the same, but takes four times as long
    /// for twice as many, and can't be stopped. When they are in order already, it is fast.
    /// </summary>
    private static string SortMarks(string text, NormalizationForm form)
    {
        // So few that it doesn't matter. No language has as many.
        const int Few = 64;
        StringBuilder? result = null;
        var from = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var start = i;
            while (i < text.Length && IsMark(text, i))
            {
                i += char.IsSurrogate(text[i]) ? 2 : 1;
            }

            if (i - start > Few)
            {
                Sort(text.AsSpan(start, i - start), (result ??= new()).Append(text, from, start - from), form is NormalizationForm.FormKC or NormalizationForm.FormKD);
                from = i;
            }
        }

        return result is null ? text : result.Append(text, from, text.Length - from).ToString();

        // The two last ones are for half as wide letters in Japanese, and become accents in some forms.
        static bool IsMark(string text, int i) => text[i] >= '\u0300' && (text[i] is '\uff9e' or '\uff9f'
            || CharUnicodeInfo.GetUnicodeCategory(text, i) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark);
    }

    private static void Sort(ReadOnlySpan<char> marks, StringBuilder to, bool isCompatible)
    {
        // Each kind has a place around the letter, such as below it. Only those with different places can change places with each other.
        var kinds = new List<(string First, StringBuilder Marks)>();
        var known = new Dictionary<Rune, (string Mark, StringBuilder? Kind)[]>();
        foreach (var rune in marks.EnumerateRunes())
        {
            Runtime.CheckStopped();
            if (!known.TryGetValue(rune, out var parts))
            {
                // One can be the same as several others.
                var all = rune.ToString().Normalize(isCompatible ? NormalizationForm.FormKD : NormalizationForm.FormD);
                known[rune] = parts = [.. all.EnumerateRunes().Select(r => (r.ToString(), KindOf(r.ToString())))];
            }

            foreach (var (mark, kind) in parts)
            {
                if (kind is null)
                {
                    Flush();
                }

                (kind ?? to).Append(mark);
            }
        }

        Flush();

        // Those that have no place stay where they are, and nothing goes past them.
        StringBuilder? KindOf(string mark)
        {
            const string First = "\u0334", Last = "\u0345";
            if (!IsAfter(mark, First) && !IsAfter(Last, mark))
            {
                return null;
            }

            var i = 0;
            while (i < kinds.Count && IsAfter(mark, kinds[i].First))
            {
                i++;
            }

            if (i == kinds.Count || IsAfter(kinds[i].First, mark))
            {
                kinds.Insert(i, (mark, new()));
            }

            return kinds[i].Marks;
        }

        void Flush()
        {
            foreach (var (_, some) in kinds)
            {
                to.Append(some);
                some.Clear();
            }
        }

        // .NET doesn't tell which place a mark has, but it does put two of them in order.
        static bool IsAfter(string mark, string other) => !(mark + other).IsNormalized(NormalizationForm.FormD);
    }

    // Upper and lower case. .NET changes one character to one, but some become more.

    /// <summary>Those that become more than one, and two that .NET leaves as they are.</summary>
    internal static readonly Dictionary<char, string> LongUpper = MakeLongUpper();

    private static Dictionary<char, string> MakeLongUpper()
    {
        var all = new Dictionary<char, string>
        {
            ['\u00df'] = "SS", ['\u0149'] = "\u02bcN", ['\u01f0'] = "J\u030c", ['\u0390'] = "\u0399\u0308\u0301", ['\u03b0'] = "\u03a5\u0308\u0301", ['\u0587'] = "\u0535\u0552",
            ['\u1e96'] = "H\u0331", ['\u1e97'] = "T\u0308", ['\u1e98'] = "W\u030a", ['\u1e99'] = "Y\u030a", ['\u1e9a'] = "A\u02be",
            ['\u1f50'] = "\u03a5\u0313", ['\u1f52'] = "\u03a5\u0313\u0300", ['\u1f54'] = "\u03a5\u0313\u0301", ['\u1f56'] = "\u03a5\u0313\u0342",
            ['\u1fb2'] = "\u1fba\u0399", ['\u1fb3'] = "\u0391\u0399", ['\u1fb4'] = "\u0386\u0399", ['\u1fb6'] = "\u0391\u0342", ['\u1fb7'] = "\u0391\u0342\u0399", ['\u1fbc'] = "\u0391\u0399",
            ['\u1fc2'] = "\u1fca\u0399", ['\u1fc3'] = "\u0397\u0399", ['\u1fc4'] = "\u0389\u0399", ['\u1fc6'] = "\u0397\u0342", ['\u1fc7'] = "\u0397\u0342\u0399", ['\u1fcc'] = "\u0397\u0399",
            ['\u1fd2'] = "\u0399\u0308\u0300", ['\u1fd3'] = "\u0399\u0308\u0301", ['\u1fd6'] = "\u0399\u0342", ['\u1fd7'] = "\u0399\u0308\u0342",
            ['\u1fe2'] = "\u03a5\u0308\u0300", ['\u1fe3'] = "\u03a5\u0308\u0301", ['\u1fe4'] = "\u03a1\u0313", ['\u1fe6'] = "\u03a5\u0342", ['\u1fe7'] = "\u03a5\u0308\u0342",
            ['\u1ff2'] = "\u1ffa\u0399", ['\u1ff3'] = "\u03a9\u0399", ['\u1ff4'] = "\u038f\u0399", ['\u1ff6'] = "\u03a9\u0342", ['\u1ff7'] = "\u03a9\u0342\u0399", ['\u1ffc'] = "\u03a9\u0399",
            ['\ufb00'] = "FF", ['\ufb01'] = "FI", ['\ufb02'] = "FL", ['\ufb03'] = "FFI", ['\ufb04'] = "FFL", ['\ufb05'] = "ST", ['\ufb06'] = "ST",
            ['\ufb13'] = "\u0544\u0546", ['\ufb14'] = "\u0544\u0535", ['\ufb15'] = "\u0544\u053b", ['\ufb16'] = "\u054e\u0546", ['\ufb17'] = "\u0544\u053d",
            ['\u0131'] = "I", ['\u017f'] = "S",
        };

        // Greek letters with a small iota below. The first of each eight are small, and the others are large.
        foreach (var (from, to) in (ReadOnlySpan<(int, int)>)[(0x1f80, 0x1f08), (0x1f90, 0x1f28), (0x1fa0, 0x1f68)])
        {
            for (var i = 0; i < 16; i++)
            {
                all[(char)(from + i)] = $"{(char)(to + i % 8)}\u0399";
            }
        }

        return all;
    }

    private static string UpperCase(string text, bool isTurkish = false)
    {
        if (Ascii.IsValid(text) && !isTurkish)
        {
            return text.ToUpperInvariant();
        }

        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (isTurkish && c == 'i')
            {
                result.Append('\u0130');
            }
            else if (LongUpper.TryGetValue(c, out var longer))
            {
                result.Append(longer);
            }
            else if (i + 1 < text.Length && char.IsSurrogatePair(c, text[i + 1]))
            {
                result.Append(char.ConvertFromUtf32(Characters.ToUpper(char.ConvertToUtf32(c, text[++i]))));
            }
            else
            {
                result.Append((char)Characters.ToUpper(c));
            }
        }

        return result.ToString();
    }

    private static string LowerCase(string text, bool isTurkish = false)
    {
        if (Ascii.IsValid(text) && !isTurkish)
        {
            return text.ToLowerInvariant();
        }

        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\u03a3')
            {
                // A sigma that ends a word has a form of its own.
                result.Append(IsAfterLetter(text, i) && !IsBeforeLetter(text, i) ? '\u03c2' : '\u03c3');
            }
            else if (c == '\u0130' || isTurkish && c == 'I')
            {
                // A dot after I belongs to it.
                var hasDot = c == 'I' && i + 1 < text.Length && text[i + 1] == '\u0307';
                result.Append(!isTurkish ? "i\u0307" : c == 'I' && !hasDot ? "\u0131" : "i");
                i += hasDot ? 1 : 0;
            }
            else if (i + 1 < text.Length && char.IsSurrogatePair(c, text[i + 1]))
            {
                result.Append(char.ConvertFromUtf32(Characters.ToLower(char.ConvertToUtf32(c, text[++i]))));
            }
            else
            {
                result.Append((char)Characters.ToLower(c));
            }
        }

        return result.ToString();

        static bool IsAfterLetter(string text, int i)
        {
            while (i > 0)
            {
                i -= i > 1 && char.IsSurrogatePair(text[i - 2], text[i - 1]) ? 2 : 1;
                if (IsIgnored(text, i))
                {
                    continue;
                }

                return IsCased(text, i);
            }

            return false;
        }

        static bool IsBeforeLetter(string text, int i)
        {
            for (i++; i < text.Length; i += char.IsSurrogatePair(text, i) ? 2 : 1)
            {
                if (!IsIgnored(text, i))
                {
                    return IsCased(text, i);
                }
            }

            return false;
        }

        static bool IsIgnored(string text, int i) => text[i] is '\'' or '.' or ':' or '^' or '`' or '\u00a8' or '\u00ad' or '\u00af' or '\u00b4' or '\u00b7' or '\u00b8' or '\u2018' or '\u2019' or '\u2024' or '\u2027'
            || CharUnicodeInfo.GetUnicodeCategory(text, i) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format or UnicodeCategory.ModifierLetter or UnicodeCategory.ModifierSymbol;

        static bool IsCased(string text, int i) => text[i] is >= '\u2160' and <= '\u217f' or >= '\u24b6' and <= '\u24e9'
            || CharUnicodeInfo.GetUnicodeCategory(text, i) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter;
    }

    private static string ReplaceText(string text, string what, object? with, bool isAll)
    {
        var isFunction = Runtime.IsCallable(with);
        var template = isFunction ? "" : Runtime.ToStr(with);
        var at = text.IndexOf(what, StringComparison.Ordinal);
        if (at < 0)
        {
            return text;
        }

        if (!isFunction && !template.Contains('$') && what.Length > 0 && isAll)
        {
            return text.Replace(what, template, StringComparison.Ordinal);
        }

        var result = new StringBuilder();
        var position = 0;
        while (at >= 0)
        {
            result.Append(text, position, at - position);
            if (isFunction)
            {
                result.Append(Runtime.ToStr(Runtime.Call(with, null, what, Runtime.Box(at), text)));
            }
            else
            {
                Expand(result, template, text, at, what, [], null);
            }

            position = at + what.Length;
            var next = at + Math.Max(1, what.Length);
            at = isAll && next <= text.Length ? text.IndexOf(what, next, StringComparison.Ordinal) : -1;
        }

        return result.Append(text, position, text.Length - position).ToString();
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
                    throw Malformed();
                }

                i += used - 1;
                foreach (var b in bytes[..rune.EncodeToUtf8(bytes)])
                {
                    result.Append(CultureInfo.InvariantCulture, $"%{b:X2}");
                }
            }

            return result.ToString();
        }

        static JsException Malformed() => Runtime.Error((JsObject)((JsObject)Current.Global.Get("URIError")!).Get("prototype")!, "URI malformed");

        static byte ReadByte(string text, ref int position)
        {
            if (position + 2 >= text.Length || text[position] != '%' || Runtime.DigitOf(text[position + 1]) is var high && high > 15 || Runtime.DigitOf(text[position + 2]) is var low && low > 15)
            {
                throw Malformed();
            }

            position += 3;
            return (byte)(high * 16 + low);
        }

        static string Decode(string text, string kept)
        {
            var result = new StringBuilder(text.Length);
            Span<byte> bytes = stackalloc byte[4];
            for (var i = 0; i < text.Length;)
            {
                if (text[i] != '%')
                {
                    result.Append(text[i++]);
                    continue;
                }

                var start = i;
                bytes[0] = ReadByte(text, ref i);
                // The first byte tells how many there are.
                var count = bytes[0] switch { < 0x80 => 1, >= 0xc2 and < 0xe0 => 2, >= 0xe0 and < 0xf0 => 3, >= 0xf0 and < 0xf5 => 4, _ => throw Malformed() };
                for (var k = 1; k < count; k++)
                {
                    bytes[k] = ReadByte(text, ref i);
                }

                if (Rune.DecodeFromUtf8(bytes[..count], out var rune, out var used) != System.Buffers.OperationStatus.Done || used != count)
                {
                    throw Malformed();
                }

                if (count == 1 && kept.Contains((char)bytes[0]))
                {
                    result.Append(text.AsSpan(start, 3));
                }
                else
                {
                    result.Append(rune.ToString());
                }
            }

            return result.ToString();
        }

        Method(Global, "escape", 1, (_, a) =>
        {
            var result = new StringBuilder();
            foreach (var c in Runtime.ToStr(a[0]))
            {
                result.Append(char.IsAsciiLetterOrDigit(c) || "@*_+-./".Contains(c) ? c.ToString() : c < 256 ? $"%{(int)c:X2}" : $"%u{(int)c:X4}");
            }

            return result.ToString();
        });
        Method(Global, "unescape", 1, (_, a) =>
        {
            var text = Runtime.ToStr(a[0]);
            var result = new StringBuilder(text.Length);
            for (var i = 0; i < text.Length; i++)
            {
                var (from, length) = i + 1 < text.Length && text[i + 1] == 'u' ? (i + 2, 4) : (i + 1, 2);
                if (text[i] == '%' && from + length <= text.Length && !text.AsSpan(from, length).ContainsAnyExcept("0123456789abcdefABCDEF"))
                {
                    result.Append((char)int.Parse(text.AsSpan(from, length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                    i = from + length - 1;
                }
                else
                {
                    result.Append(text[i]);
                }
            }

            return result.ToString();
        });
        Method(Global, "encodeURIComponent", 1, (_, a) => Encode(Runtime.ToStr(a[0]), Always));
        Method(Global, "encodeURI", 1, (_, a) => Encode(Runtime.ToStr(a[0]), Always + ";/?:@&=+$,#"));
        Method(Global, "decodeURIComponent", 1, (_, a) => Decode(Runtime.ToStr(a[0]), ""));
        Method(Global, "decodeURI", 1, (_, a) => Decode(Runtime.ToStr(a[0]), ";/?:@&=+$,#"));
    }
}
