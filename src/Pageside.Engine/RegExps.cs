using System.Globalization;
using System.Text;

namespace Pageside.Engine;

// Regular expressions, as scripts see them
public sealed partial class Realm
{
    // What it was when the realm was made. As long as nobody has changed it, there is no need to look things up by name.
    private Shape? _regExpShape, _regExpTypeShape;
    private object?[] _regExpSlots = [], _regExpTypeSlots = [];
    private JsFunction _regExp = null!;
    private object? _exec;
    private int _execPlace;

    /// <summary>The latest match, for RegExp.$1 and the others.</summary>
    private (JsRegExp Expression, string Text, int From)? _latest;

    /// <summary>Whether an expression does what those that are built in do.</summary>
    private bool IsUsual(JsRegExp expression) => ReferenceEquals(expression.Proto, RegExpPrototype) && ReferenceEquals(expression.Shape, JsRegExp.Root)
        && IsSame(RegExpPrototype, _regExpShape, _regExpSlots) && IsSame(_regExp, _regExpTypeShape, _regExpTypeSlots);

    /// <summary>Whether exec of an expression is the one that is built in, which is all that matters for test.</summary>
    private bool HasUsualExec(JsRegExp expression) => ReferenceEquals(expression.Proto, RegExpPrototype) && ReferenceEquals(expression.Shape, JsRegExp.Root)
        && ReferenceEquals(RegExpPrototype.Shape, _regExpShape) && ReferenceEquals(RegExpPrototype.Slots[_execPlace], _exec);

    private static bool IsSame(JsObject o, Shape? shape, object?[] slots)
    {
        if (!ReferenceEquals(o.Shape, shape))
        {
            return false;
        }

        for (var i = 0; i < slots.Length; i++)
        {
            if (!ReferenceEquals(o.Slots[i], slots[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsRegExp(object? value) => value is JsObject o && (o.Get(JsSymbol.Match) is { } match ? Runtime.Truthy(match) : o is JsRegExp);

    internal JsRegExp NewRegExp(object? pattern, string flags) => new(RegExpPrototype, pattern is null ? "" : Runtime.ToStr(pattern), flags);

    private static int Advance(string text, int index, bool isUnicode) => isUnicode && index + 1 < text.Length && char.IsSurrogatePair(text[index], text[index + 1]) ? index + 2 : index + 1;

    // The place that comes after a match that took nothing.
    private static void Advance(JsObject expression, string text, bool isUnicode)
    {
        var index = Runtime.ToLength(expression.Get("lastIndex"));
        expression.Set("lastIndex", index < text.Length ? Runtime.Box(Advance(text, (int)index, isUnicode)) : Runtime.Box(index + 1));
    }

    /// <summary>Runs an expression with its own exec, if it has got one.</summary>
    private JsObject? Execute(JsObject expression, string text)
    {
        var exec = expression.Get("exec");
        if (Runtime.IsCallable(exec) && !(ReferenceEquals(exec, _exec) && expression is JsRegExp))
        {
            return Runtime.Call(exec, expression, text) switch
            {
                JsObject o => o,
                Null => null,
                var other => throw Runtime.TypeError($"{Runtime.Describe(other)} is not an object or null"),
            };
        }

        return Execute(expression as JsRegExp ?? throw Runtime.TypeError("Receiver is not a RegExp"), text);
    }

    private JsArray? Execute(JsRegExp expression, string text)
    {
        var count = expression.PlaceCount;
        var places = count <= 32 ? stackalloc int[count] : new int[count];
        return FindNext(expression, text, places) ? ResultOf(expression, text, places) : null;
    }

    private bool FindNext(JsRegExp expression, string text, Span<int> places)
    {
        if (!expression.FindNext(text, places))
        {
            return false;
        }

        _latest = (expression, text, places[0]);
        return true;
    }

    private bool Find(JsRegExp expression, string text, int from, bool isSticky, Span<int> places)
    {
        if (!expression.Program.TryFind(text, from, isSticky, places))
        {
            return false;
        }

        _latest = (expression, text, places[0]);
        return true;
    }

    private static readonly Shape s_found = Shape.Empty.Add("index", P.All).Add("input", P.All).Add("groups", P.All);

    private static string? GroupAt(string text, ReadOnlySpan<int> places, int group) => places[group * 2] is >= 0 and var from ? text[from..places[group * 2 + 1]] : null;

    private JsArray ResultOf(JsRegExp expression, string text, ReadOnlySpan<int> places)
    {
        var values = new object?[places.Length / 2];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = GroupAt(text, places, i);
        }

        var result = new JsArray(ArrayPrototype, values) { Shape = s_found, Slots = [Runtime.Box(places[0]), text, NamesOf(expression, values), null] };
        if (expression.HasIndices)
        {
            var indices = new object?[values.Length];
            for (var i = 0; i < values.Length; i++)
            {
                indices[i] = values[i] is null ? null : Array(Runtime.Box(places[i * 2]), Runtime.Box(places[i * 2 + 1]));
            }

            var all = new JsArray(ArrayPrototype, indices);
            all.Add("groups", NamesOf(expression, indices), P.All);
            result.Add("indices", all, P.All);
        }

        return result;
    }

    // What the groups that have names are.
    private static JsObject? NamesOf(JsRegExp expression, object?[] groups)
    {
        if (expression.Program.Names.Count == 0)
        {
            return null;
        }

        var named = new JsObject(null);
        foreach (var (name, number) in expression.Program.Names)
        {
            if (groups[number] is not null || !named.TryGetOwn(name, out _, out _))
            {
                named.Define(name, groups[number]);
            }
        }

        return named;
    }

    private void AddRegExp()
    {
        var p = RegExpPrototype;
        JsRegExp Make(JsObject? target, Args a)
        {
            var (pattern, flags) = (a[0], a[1]);
            if (a[0] is JsRegExp from)
            {
                (pattern, flags) = (from.Source, a[1] ?? from.Flags);
            }
            else if (IsRegExp(a[0]))
            {
                pattern = ((JsObject)a[0]!).Get("source");
                flags = a[1] ?? ((JsObject)a[0]!).Get("flags");
            }

            var proto = target is null ? p : PrototypeFor(target, p);
            return new(proto, pattern is null ? "" : Runtime.ToStr(pattern), flags is null ? "" : Runtime.ToStr(flags));
        }

        NativeFunction type = null!;
        type = Constructor("RegExp", 2, p, (_, a) => IsRegExp(a[0]) && a[1] is null && ReferenceEquals(((JsObject)a[0]!).Get("constructor"), type) ? a[0] : Make(null, a), Make, findsPrototype: true);
        _regExp = type;
        Getter(type, JsSymbol.Species, (self, _) => self);
        Method(type, "escape", 1, (_, a) => EscapeText(a[0] as string ?? throw Runtime.TypeError("RegExp.escape needs a string")));

        static JsObject Self(object? self, string name) => self as JsObject ?? throw Runtime.TypeError($"RegExp.prototype.{name} called on incompatible receiver {Runtime.Describe(self)}");
        Method(p, "exec", 1, (self, a) => self is JsRegExp expression ? Execute(expression, Runtime.ToStr(a[0])) ?? (object)Null.Value : throw Runtime.TypeError("Receiver is not a RegExp"));
        (_exec, _execPlace) = (p.Get("exec"), p.Shape.Find("exec"));
        Method(p, "test", 1, (self, a) =>
        {
            var o = Self(self, "test");
            var text = Runtime.ToStr(a[0]);
            if (o is JsRegExp expression && HasUsualExec(expression))
            {
                Span<int> places = stackalloc int[2];
                return Runtime.Box(FindNext(expression, text, places));
            }

            return Runtime.Box(Execute(o, text) is not null);
        });
        Method(p, "toString", 0, (self, _) => $"/{Runtime.ToStr(Self(self, "toString").Get("source"))}/{Runtime.ToStr(((JsObject)self!).Get("flags"))}");
        Method(p, "compile", 2, (self, a) =>
        {
            var expression = self as JsRegExp ?? throw Runtime.TypeError("Receiver is not a RegExp");
            var from = a[0] as JsRegExp;
            if (from is not null && a[1] is not null)
            {
                throw Runtime.TypeError("Invalid flags supplied to RegExp constructor");
            }

            expression.Written = from?.Written ?? new(a[0] is null ? "" : Runtime.ToStr(a[0]), a[1] is null ? "" : Runtime.ToStr(a[1]));
            expression.Set("lastIndex", Runtime.Box(0));
            return expression;
        });

        Getter(p, "source", (self, _) => self is JsRegExp expression ? expression.EscapedSource : ReferenceEquals(self, p) ? "(?:)" : throw Runtime.TypeError("RegExp.prototype.source getter called on non-RegExp object"));
        ReadOnlySpan<(string, char)> all = [("hasIndices", 'd'), ("global", 'g'), ("ignoreCase", 'i'), ("multiline", 'm'), ("dotAll", 's'), ("unicode", 'u'), ("unicodeSets", 'v'), ("sticky", 'y')];
        foreach (var (name, flag) in all)
        {
            Getter(p, name, (self, _) => self is JsRegExp expression ? Runtime.Box(expression.Flags.Contains(flag))
                : ReferenceEquals(self, p) ? null : throw Runtime.TypeError($"RegExp.prototype.{name} getter called on non-RegExp object"));
        }

        var flagNames = all.ToArray();
        Getter(p, "flags", (self, _) =>
        {
            var o = Self(self, "flags");
            return o is JsRegExp expression && IsUsual(expression) ? expression.Flags : string.Concat(flagNames.Where(f => Runtime.Truthy(o.Get(f.Item1))).Select(f => f.Item2));
        });

        Method(p, JsSymbol.Match, "[Symbol.match]", 1, (self, a) => Match(Self(self, "@@match"), Runtime.ToStr(a[0])));
        Method(p, JsSymbol.MatchAll, "[Symbol.matchAll]", 1, (self, a) => MatchAll(Self(self, "@@matchAll"), Runtime.ToStr(a[0])));
        Method(p, JsSymbol.Replace, "[Symbol.replace]", 2, (self, a) => Replace(Self(self, "@@replace"), Runtime.ToStr(a[0]), a[1]));
        Method(p, JsSymbol.Search, "[Symbol.search]", 1, (self, a) => Search(Self(self, "@@search"), Runtime.ToStr(a[0])));
        Method(p, JsSymbol.Split, "[Symbol.split]", 2, (self, a) => Split(Self(self, "@@split"), Runtime.ToStr(a[0]), a[1]));

        // What the latest match was. It is old, but there is code that uses it.
        void Latest(string name, Func<string, int[], string?> value)
        {
            var get = Function($"get {name}", 0, (_, _) =>
            {
                if (_latest is not var (expression, text, from))
                {
                    return "";
                }

                var places = new int[expression.PlaceCount];
                return expression.Program.TryFind(text, from, true, places) ? value(text, places) ?? "" : "";
            });
            type.Define(name, new Accessor(get, Function($"set {name}", 1, (_, _) => null)), P.Configurable | P.Accessor);
        }

        for (var i = 1; i < 10; i++)
        {
            var number = i;
            Latest($"${i}", (text, places) => number * 2 < places.Length ? GroupAt(text, places, number) : null);
        }

        foreach (var (name, code, value) in (ReadOnlySpan<(string, string, Func<string, int[], string?>)>)[
            ("input", "$_", (text, _) => text), ("lastMatch", "$&", (text, places) => GroupAt(text, places, 0)), ("lastParen", "$+", (text, places) => places.Length > 2 ? GroupAt(text, places, places.Length / 2 - 1) : null),
            ("leftContext", "$`", (text, places) => text[..places[0]]), ("rightContext", "$'", (text, places) => text[places[1]..])])
        {
            Latest(name, value);
            Latest(code, value);
        }

        (_regExpShape, _regExpSlots, _regExpTypeShape, _regExpTypeSlots) = (p.Shape, p.Slots[..p.Shape.Count], type.Shape, type.Slots[..type.Shape.Count]);
    }

    private static string EscapeText(string text)
    {
        var result = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                result.Append(c).Append(text[++i]);
            }
            else if (i == 0 && char.IsAsciiLetterOrDigit(c))
            {
                result.Append(CultureInfo.InvariantCulture, $"\\x{(int)c:x2}");
            }
            else if ("^$\\.*+?()[]{}|/".Contains(c))
            {
                result.Append('\\').Append(c);
            }
            else if ("\t\n\v\f\r".IndexOf(c) is >= 0 and var control)
            {
                result.Append('\\').Append("tnvfr"[control]);
            }
            else if (",-=<>#&!%:;@~'`\"".Contains(c) || Runtime.Whitespace.Contains(c) || char.IsSurrogate(c))
            {
                result.Append(c < 256 ? $"\\x{(int)c:x2}" : $"\\u{(int)c:x4}");
            }
            else
            {
                result.Append(c);
            }
        }

        return result.ToString();
    }

    // The methods that String uses

    internal object Match(JsObject expression, string text)
    {
        var all = new JsArray(ArrayPrototype, []);
        if (expression is JsRegExp usual && IsUsual(usual))
        {
            if (!usual.IsGlobal)
            {
                return Execute(usual, text) ?? (object)Null.Value;
            }

            usual.LastIndex = Runtime.Box(0);
            // The same texts are often split into parts in the same way again and again.
            ref var before = ref usual.Program.MatchesOf(text);
            if (before is { } known && known.Text == text && !usual.IsSticky)
            {
                _latest = (usual, text, known.Last);
                return new JsArray(ArrayPrototype, [.. known.All]);
            }

            Span<int> places = stackalloc int[2];
            for (var from = 0; from <= text.Length && Find(usual, text, from, usual.IsSticky, places); from = places[1] == places[0] ? Advance(text, places[1], usual.IsUnicode) : places[1])
            {
                all.Push(text[places[0]..places[1]]);
            }

            if (all.Count is > 0 and <= 32 && text.Length <= 256 && !usual.IsSticky)
            {
                before = new(text, all.Items[..all.Count], _latest!.Value.From);
            }

            return all.Count == 0 ? Null.Value : all;
        }

        var flags = Runtime.ToStr(expression.Get("flags"));
        if (!flags.Contains('g'))
        {
            return Execute(expression, text) ?? (object)Null.Value;
        }

        expression.Set("lastIndex", Runtime.Box(0));
        while (Execute(expression, text) is { } result)
        {
            var match = Runtime.ToStr(result.Get("0"));
            all.Push(match);
            if (match.Length == 0)
            {
                Advance(expression, text, flags.Contains('u') || flags.Contains('v'));
            }
        }

        return all.Count == 0 ? Null.Value : all;
    }

    internal JsObject MatchAll(JsObject expression, string text)
    {
        var type = SpeciesOf(expression, _regExp);
        var flags = Runtime.ToStr(expression.Get("flags"));
        var matcher = Runtime.Construct(type, null, [expression, flags]);
        matcher.Set("lastIndex", Runtime.Box(Runtime.ToLength(expression.Get("lastIndex"))));
        return Steps(RegExpStringIteratorPrototype, All());

        IEnumerable<object?> All()
        {
            while (Execute(matcher, text) is { } result)
            {
                if (!flags.Contains('g'))
                {
                    yield return result;
                    yield break;
                }

                if (Runtime.ToStr(result.Get("0")).Length == 0)
                {
                    Advance(matcher, text, flags.Contains('u') || flags.Contains('v'));
                }

                yield return result;
            }
        }
    }

    internal string Replace(JsObject expression, string text, object? with)
    {
        var isFunction = Runtime.IsCallable(with);
        var template = isFunction ? "" : Runtime.ToStr(with);
        return expression is JsRegExp usual && IsUsual(usual) ? ReplaceUsual(usual, text, with, isFunction, template) : ReplaceOther(expression, text, with, isFunction, template);
    }

    private string ReplaceUsual(JsRegExp expression, string text, object? with, bool isFunction, string template)
    {
        var isPlain = !isFunction && !template.Contains('$');
        var count = isPlain ? 2 : expression.PlaceCount;
        var places = count <= 32 ? stackalloc int[count] : new int[count];
        var isGlobal = expression.IsGlobal;
        if (isGlobal)
        {
            expression.LastIndex = Runtime.Box(0);
        }

        if (!(isGlobal ? Find(expression, text, 0, expression.IsSticky, places) : FindNext(expression, text, places)))
        {
            return text;
        }

        // The function can change the expression.
        var (program, isSticky, isUnicode) = (expression.Program, expression.IsSticky, expression.IsUnicode);
        var result = new StringBuilder(text.Length + 16);
        var position = 0;
        while (true)
        {
            var (from, to) = (places[0], places[1]);
            result.Append(text, position, from - position);
            if (isPlain)
            {
                result.Append(template);
            }
            else
            {
                var groups = new object?[count / 2];
                for (var i = 0; i < groups.Length; i++)
                {
                    groups[i] = GroupAt(text, places, i);
                }

                var names = NamesOf(expression, groups);
                if (isFunction)
                {
                    object?[] arguments = [.. groups, Runtime.Box(from), text, .. names is null ? (ReadOnlySpan<object?>)[] : [names]];
                    result.Append(Runtime.ToStr(Runtime.CallWith(with, null, arguments)));
                }
                else
                {
                    Expand(result, template, text, from, (string)groups[0]!, groups.AsSpan(1), names);
                }
            }

            position = to;
            var next = to == from ? Advance(text, to, isUnicode) : to;
            if (!isGlobal || next > text.Length || !program.TryFind(text, next, isSticky, places))
            {
                break;
            }
        }

        return result.Append(text, position, text.Length - position).ToString();
    }

    private string ReplaceOther(JsObject expression, string text, object? with, bool isFunction, string template)
    {
        var flags = Runtime.ToStr(expression.Get("flags"));
        var isGlobal = flags.Contains('g');
        if (isGlobal)
        {
            expression.Set("lastIndex", Runtime.Box(0));
        }

        var matches = new List<JsObject>();
        while (Execute(expression, text) is { } found)
        {
            matches.Add(found);
            if (!isGlobal)
            {
                break;
            }

            if (Runtime.ToStr(found.Get("0")).Length == 0)
            {
                Advance(expression, text, flags.Contains('u') || flags.Contains('v'));
            }
        }

        var result = new StringBuilder();
        var next = 0;
        foreach (var match in matches)
        {
            var count = (int)Math.Clamp(Runtime.LengthOf(match), 1, int.MaxValue);
            var matched = Runtime.ToStr(match.Get("0"));
            var position = (int)Math.Clamp(Runtime.ToInteger(match.Get("index")), 0, text.Length);
            var groups = new object?[count - 1];
            for (var i = 1; i < count; i++)
            {
                groups[i - 1] = match.Get(Runtime.ToStr(i)) is { } group ? Runtime.ToStr(group) : null;
            }

            var names = match.Get("groups");
            string replacement;
            if (isFunction)
            {
                object?[] arguments = [matched, .. groups, Runtime.Box(position), text, .. names is null ? (ReadOnlySpan<object?>)[] : [names]];
                replacement = Runtime.ToStr(Runtime.CallWith(with, null, arguments));
            }
            else
            {
                var expanded = new StringBuilder();
                Expand(expanded, template, text, position, matched, groups, names is null ? null : Runtime.ToObject(names));
                replacement = expanded.ToString();
            }

            if (position >= next)
            {
                result.Append(text, next, position - next).Append(replacement);
                next = position + matched.Length;
            }
        }

        return next >= text.Length ? result.ToString() : result.Append(text, next, text.Length - next).ToString();
    }

    internal object? Search(JsObject expression, string text)
    {
        if (expression is JsRegExp usual && IsUsual(usual))
        {
            Span<int> places = stackalloc int[2];
            return Runtime.Box(Find(usual, text, 0, usual.IsSticky, places) ? places[0] : -1);
        }

        var before = expression.Get("lastIndex");
        if (!Runtime.SameValue(before, Runtime.Box(0)))
        {
            expression.Set("lastIndex", Runtime.Box(0));
        }

        var result = Execute(expression, text);
        if (!Runtime.SameValue(expression.Get("lastIndex"), before))
        {
            expression.Set("lastIndex", before);
        }

        return result is null ? Runtime.Box(-1) : result.Get("index");
    }

    private JsArray Split(JsObject expression, string text, object? limit)
    {
        var all = new JsArray(ArrayPrototype, []);
        if (expression is JsRegExp usual && IsUsual(usual))
        {
            var most = limit is null ? uint.MaxValue : (uint)Runtime.ToInt32(limit);
            if (most == 0)
            {
                return all;
            }

            var count = usual.PlaceCount;
            var places = count <= 32 ? stackalloc int[count] : new int[count];
            if (text.Length == 0)
            {
                if (!Find(usual, text, 0, true, places))
                {
                    all.Push(text);
                }

                return all;
            }

            var from = 0;
            for (var next = 0; next < text.Length && Find(usual, text, next, false, places) && places[0] < text.Length;)
            {
                if (places[1] == from)
                {
                    next = Advance(text, next, usual.IsUnicode);
                    continue;
                }

                    all.Push(text[from..places[0]]);
                if (all.Count == most)
                {
                    return all;
                }

                next = from = places[1];
                for (var i = 1; i < count / 2; i++)
                {
                    all.Push(GroupAt(text, places, i));
                    if (all.Count == most)
                    {
                        return all;
                    }
                }
            }

            all.Push(text[from..]);
            return all;
        }

        var type = SpeciesOf(expression, _regExp);
        var flags = Runtime.ToStr(expression.Get("flags"));
        var isUnicode = flags.Contains('u') || flags.Contains('v');
        var splitter = Runtime.Construct(type, null, [expression, flags.Contains('y') ? flags : flags + "y"]);
        var max = limit is null ? uint.MaxValue : (uint)Runtime.ToInt32(limit);
        if (max == 0)
        {
            return all;
        }

        if (text.Length == 0)
        {
            if (Execute(splitter, text) is null)
            {
                all.Push(text);
            }

            return all;
        }

        var start = 0;
        for (var at = 0; at < text.Length;)
        {
            splitter.Set("lastIndex", Runtime.Box(at));
            if (Execute(splitter, text) is not { } result || (int)Math.Min(Runtime.ToLength(splitter.Get("lastIndex")), text.Length) is var end && end == start)
            {
                at = Advance(text, at, isUnicode);
                continue;
            }

            all.Push(text[start..at]);
            if (all.Count == max)
            {
                return all;
            }

            at = start = end;
            var count = Runtime.LengthOf(result);
            for (var i = 1; i < count; i++)
            {
                all.Push(result.Get(Runtime.ToStr(i)));
                if (all.Count == max)
                {
                    return all;
                }
            }
        }

        all.Push(text[start..]);
        return all;
    }

    /// <summary>Writes what a text such as $1 stands for.</summary>
    private static void Expand(StringBuilder to, string with, string text, int index, string match, ReadOnlySpan<object?> groups, JsObject? names)
    {
        for (var i = 0; i < with.Length; i++)
        {
            var next = with[i] == '$' && i + 1 < with.Length ? with[i + 1] : '\0';
            switch (next)
            {
                case '$': to.Append('$'); break;
                case '&': to.Append(match); break;
                case '`': to.Append(text, 0, index); break;
                case '\'':
                    var end = Math.Min(text.Length, index + match.Length);
                    to.Append(text, end, text.Length - end);
                    break;
                case >= '0' and <= '9':
                    var (number, length) = (next - '0', 1);
                    if (i + 2 < with.Length && char.IsAsciiDigit(with[i + 2]) && number * 10 + with[i + 2] - '0' is var longer && longer <= groups.Length)
                    {
                        (number, length) = (longer, 2);
                    }

                    if (number == 0 || number > groups.Length)
                    {
                        to.Append(with, i, length + 1);
                    }
                    else
                    {
                        to.Append(groups[number - 1] as string);
                    }

                    i += length - 1;
                    break;
                case '<' when names is not null && with.IndexOf('>', i) is > 0 and var last:
                    to.Append(names.Get(with[(i + 2)..last]) is { } group ? Runtime.ToStr(group) : null);
                    i = last - 1;
                    break;
                default:
                    to.Append(with[i]);
                    continue;
            }

            i++;
        }
    }
}

/// <summary>What a regular expression says. It never changes, and can be shared.</summary>
public sealed class RegexText
{
    public RegexText(string source, string flags)
    {
        for (var i = 0; i < flags.Length; i++)
        {
            if (!"dgimsuvy".Contains(flags[i]) || flags.IndexOf(flags[i]) != i || flags[i] == 'v' && flags.Contains('u'))
            {
                throw Runtime.Error(Realm.Current.SyntaxErrorPrototype, $"Invalid flags supplied to RegExp constructor '{flags}'");
            }
        }

        try
        {
            Program = RegexProgram.Get(source, flags);
        }
        catch (FormatException e)
        {
            throw Runtime.Error(Realm.Current.SyntaxErrorPrototype, $"Invalid regular expression: /{source}/{flags}: {e.Message}");
        }

        (Source, Flags) = (source, flags.Length < 2 ? flags : string.Concat(flags.Order()));
        (IsGlobal, IsSticky, IsUnicode, HasIndices) = (flags.Contains('g'), flags.Contains('y'), flags.Contains('u') || flags.Contains('v'), flags.Contains('d'));
    }

    internal RegexProgram Program { get; }

    public string Source { get; }
    public string Flags { get; }

    internal bool IsGlobal { get; }
    internal bool IsSticky { get; }
    internal bool IsUnicode { get; }
    internal bool HasIndices { get; }
}

public sealed class JsRegExp : JsObject
{
    internal static readonly Shape Root = Shape.NewRoot().Add("lastIndex", P.Writable);

    public JsRegExp(JsObject proto, string source, string flags)
        : this(proto, new RegexText(source, flags))
    {
    }

    internal JsRegExp(JsObject proto, RegexText written)
        : base(proto, Root, [Runtime.Box(0)]) => Written = written;

    /// <summary>What it says. Those that are made in the same place in a script share it.</summary>
    internal RegexText Written { get; set; }

    internal RegexProgram Program => Written.Program;

    public string Source => Written.Source;
    public string Flags => Written.Flags;

    internal bool IsGlobal => Written.IsGlobal;
    internal bool IsSticky => Written.IsSticky;
    internal bool IsUnicode => Written.IsUnicode;
    internal bool HasIndices => Written.HasIndices;

    public override string Class => "RegExp";

    /// <summary>Two for the whole match and two for each group.</summary>
    internal int PlaceCount => Program.GroupCount * 2 + 2;

    /// <summary>Where the next match is looked for. It is an ordinary property, and the first one.</summary>
    internal object? LastIndex
    {
        get => Slots[0];
        set
        {
            if ((Shape.FlagsAt(0) & P.Writable) == 0)
            {
                throw Runtime.CannotSet(this, "lastIndex");
            }

            Slots[0] = value;
        }
    }

    /// <summary>The next match. With g or y, it is after the one before.</summary>
    internal bool FindNext(string text, Span<int> places)
    {
        var from = Runtime.ToLength(LastIndex);
        var remembers = IsGlobal || IsSticky;
        if (!remembers)
        {
            return Program.TryFind(text, 0, false, places);
        }

        if (from > text.Length || !Program.TryFind(text, (int)from, IsSticky, places))
        {
            LastIndex = Runtime.Box(0);
            return false;
        }

        LastIndex = Runtime.Box(places[1]);
        return true;
    }

    /// <summary>The source as it can be written between slashes.</summary>
    internal string EscapedSource
    {
        get
        {
            if (Source.Length == 0)
            {
                return "(?:)";
            }

            if (Source.AsSpan().IndexOfAny("/\n\r\u2028\u2029") < 0)
            {
                return Source;
            }

            var result = new StringBuilder();
            var isInClass = false;
            for (var i = 0; i < Source.Length; i++)
            {
                var c = Source[i];
                if (c == '\\' && i + 1 < Source.Length)
                {
                    c = Source[++i];
                    if (c is not ('\n' or '\r' or '\u2028' or '\u2029'))
                    {
                        result.Append('\\');
                        result.Append(c);
                        continue;
                    }
                }

                isInClass = c == '[' || isInClass && c != ']';
                _ = c switch
                {
                    '/' when !isInClass => result.Append("\\/"),
                    '\n' => result.Append("\\n"),
                    '\r' => result.Append("\\r"),
                    '\u2028' => result.Append("\\u2028"),
                    '\u2029' => result.Append("\\u2029"),
                    _ => result.Append(c),
                };
            }

            return result.ToString();
        }
    }
}
