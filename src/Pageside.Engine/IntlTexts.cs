using System.Globalization;
using System.Text;

namespace Pageside.Engine;

public sealed partial class Realm
{
    private static readonly string[] s_widths = ["long", "short", "narrow"];

    // ListFormat, such as "a, b and c"

    private void AddListFormat(JsObject intl)
    {
        var p = new JsObject(ObjectPrototype);
        IntlConstructor(intl, "ListFormat", 0, p, (proto, a) =>
        {
            var requested = LocalesOf(a[0]);
            var o = OptionsOf(a[1]);
            Matcher(o);
            var type = Choice(o, "type", ["conjunction", "disjunction", "unit"]) ?? "conjunction";
            var style = Choice(o, "style", s_widths) ?? "long";
            var (locale, texts, _) = Resolve(requested, []);
            var key = $"{type switch { "conjunction" => "and", "disjunction" => "or", _ => "unit" }}/{style[0]}/";
            return new JsIntl(proto, "ListFormat", (Func<List<string>, List<Part>>)(all => WriteList(texts, key, all))) { Resolved = [("locale", locale), ("type", type), ("style", style)] };
        });

        static List<Part> Write(object? self, Args a, string method)
        {
            var write = (Func<List<string>, List<Part>>)This(self, "ListFormat", method).Writer;
            var all = new List<string>();
            if (a[0] is not null)
            {
                var steps = Runtime.Iterate(a[0]);
                while (steps.MoveNext())
                {
                    if (steps.Current is not (string or Rope))
                    {
                        steps.CloseQuietly();
                        throw Runtime.TypeError($"Iterable yielded {Runtime.Describe(steps.Current)} which is not a string");
                    }

                    all.Add(Runtime.ToStr(steps.Current));
                }
            }

            return write(all);
        }

        Method(p, "format", 1, (self, a) => NumberWriter.TextOf(Write(self, a, "format")));
        Method(p, "formatToParts", 1, (self, a) => PartsOf(Write(self, a, "formatToParts")));
    }

    private static List<Part> WriteList(LocaleTexts texts, string key, List<string> all)
    {
        if (all.Count == 0)
        {
            return [];
        }

        List<Part> parts = [new("element", all[0])];
        for (var i = 1; i < all.Count; i++)
        {
            var place = all.Count == 2 ? "2" : i == 1 ? "start" : i == all.Count - 1 ? "end" : "middle";
            var pattern = texts.Get('r', key + place) ?? "{0}, {1}";
            if (place is "2" or "end")
            {
                pattern = Soften(texts.Language, pattern, all[i]);
            }

            var (first, second) = (pattern.IndexOf("{0}", StringComparison.Ordinal), pattern.IndexOf("{1}", StringComparison.Ordinal));
            Part next = new("element", all[i]);
            parts = first < second ? [new("literal", pattern[..first]), .. parts, new("literal", pattern[(first + 3)..second]), next, new("literal", pattern[(second + 3)..])]
                : [new("literal", pattern[..second]), next, new("literal", pattern[(second + 3)..first]), .. parts, new("literal", pattern[(first + 3)..])];
        }

        return parts;
    }

    // The word before the last one depends on how that begins, in Spanish and Hebrew.
    private static string Soften(string language, string pattern, string next)
    {
        bool Begins(string with) => next.StartsWith(with, StringComparison.OrdinalIgnoreCase);
        return language switch
        {
            "es" when pattern == "{0} y {1}" && (Begins("i") || Begins("hi") && !Begins("hia") && !Begins("hie")) => "{0} e {1}",
            "es" when pattern == "{0} o {1}" && (Begins("o") || Begins("ho") || Begins("8") || next == "11" || Begins("11 ")) => "{0} u {1}",
            "he" when pattern.Contains(" \u05d5{1}") && next is not [>= '\u0590' and <= '\u05ff' or >= '\ufb1d' and <= '\ufb4f', ..] => pattern.Replace(" \u05d5{1}", " \u05d5-{1}"),
            _ => pattern,
        };
    }

    // RelativeTimeFormat, such as "3 days ago"

    private void AddRelativeTimeFormat(JsObject intl)
    {
        var p = new JsObject(ObjectPrototype);
        IntlConstructor(intl, "RelativeTimeFormat", 0, p, (proto, a) =>
        {
            var requested = LocalesOf(a[0]);
            var o = a[1] is null ? null : Runtime.ToObject(a[1]);
            Matcher(o);
            var (locale, texts, found) = Resolve(requested, [("nu", TypeOption(o, "numberingSystem"), HasDigits)]);
            var digits = DigitsFor(texts, found);
            var style = Choice(o, "style", s_widths) ?? "long";
            var numeric = Choice(o, "numeric", ["always", "auto"]) ?? "always";
            var numbers = new NumberWriter(texts, digits, new());
            return new JsIntl(proto, "RelativeTimeFormat", (Func<double, string, List<Part>>)((value, unit) => WriteRelative(texts, numbers, $"{unit}/{style[0]}/", numeric == "auto", value)))
            {
                Resolved = [("locale", locale), ("style", style), ("numeric", numeric), ("numberingSystem", digits)],
            };
        });

        static (List<Part> Parts, string Unit) Write(object? self, Args a, string method)
        {
            var write = (Func<double, string, List<Part>>)This(self, "RelativeTimeFormat", method).Writer;
            var (value, name) = (Runtime.ToNumber(a[0]), Runtime.ToStr(a[1]));
            var unit = name.EndsWith('s') ? name[..^1] : name;
            return !double.IsFinite(value) ? throw Runtime.RangeError($"Value need to be finite number for Intl.RelativeTimeFormat.prototype.{method}()")
                : unit is "second" or "minute" or "hour" or "day" or "week" or "month" or "quarter" or "year" ? (write(value, unit), unit)
                : throw Runtime.RangeError($"Invalid unit argument for Intl.RelativeTimeFormat.prototype.{method}() '{name}'");
        }

        Method(p, "format", 2, (self, a) => NumberWriter.TextOf(Write(self, a, "format").Parts));
        Method(p, "formatToParts", 2, (self, a) =>
        {
            var (parts, unit) = Write(self, a, "formatToParts");
            return PartsOf(parts, (o, part) =>
            {
                if (part.Type != "literal")
                {
                    o.Add("unit", unit, P.All);
                }
            });
        });
    }

    private static List<Part> WriteRelative(LocaleTexts texts, NumberWriter numbers, string key, bool isAuto, double value)
    {
        if (isAuto && value is >= -2 and <= 2 && double.IsInteger(value) && texts.Get('r', $"{key}{(int)value}") is { } word)
        {
            return [new("literal", word)];
        }

        var number = numbers.Do(Amount.Of(Math.Abs(value)));
        var sign = double.IsNegative(value) ? '-' : '+';
        var pattern = texts.Get('r', $"{key}{sign}/{number.Form}") ?? texts.Get('r', $"{key}{sign}/other") ?? "{0}";
        var place = pattern.IndexOf("{0}", StringComparison.Ordinal);
        return place < 0 ? [new("literal", pattern)] : [new("literal", pattern[..place]), .. number.All, new("literal", pattern[(place + 3)..])];
    }

    // DurationFormat, such as "1 hr, 30 min"

    private static readonly string[] s_clockStyles = [.. s_widths, "numeric", "2-digit"];

    private JsObject _durationFormatPrototype = null!;

    private void AddDurationFormat(JsObject intl)
    {
        var p = _durationFormatPrototype = new JsObject(ObjectPrototype);
        IntlConstructor(intl, "DurationFormat", 0, p, (proto, a) => MakeDurationFormat(proto, a[0], a[1]));
        List<Part> Write(object? self, Args a, string method) => ((DurationWriter)This(self, "DurationFormat", method).Writer).Write(ToDuration(a[0]));
        Method(p, "format", 1, (self, a) => NumberWriter.TextOf(Write(self, a, "format")));
        Method(p, "formatToParts", 1, (self, a) => PartsOf(Write(self, a, "formatToParts"), source: "unit"));
    }

    private static JsIntl MakeDurationFormat(JsObject proto, object? locales, object? options)
    {
        var requested = LocalesOf(locales);
        var o = OptionsOf(options);
        Matcher(o);
        var (locale, texts, found) = Resolve(requested, [("nu", TypeOption(o, "numberingSystem"), HasDigits)]);
        var digits = DigitsFor(texts, found);
        var style = Choice(o, "style", [.. s_widths, "digital"]) ?? "short";
        List<(string, object?)> resolved = [("locale", locale), ("numberingSystem", digits), ("style", style)];
        var (forms, before) = (new UnitForm[10], "");
        for (var unit = Unit.Year; unit <= Unit.Nanosecond; unit++)
        {
            var name = s_unitNames[(int)unit] + "s";
            var form = UnitFormOf(o, unit, name, style, before, texts.Get('u', "time/hms")?.StartsWith("hh", StringComparison.Ordinal) == true);
            (forms[(int)unit], before) = (form, unit >= Unit.Hour ? form.Style : "");
            resolved.Add((name, form.Style == "fraction" ? "numeric" : form.Style));
            resolved.Add((name + "Display", form.IsAlways ? "always" : "auto"));
        }

        var fraction = Number(o?.Get("fractionalDigits"), "fractionalDigits", 0, 9);
        if (fraction is { } count)
        {
            resolved.Add(("fractionalDigits", Runtime.Box(count)));
        }

        var key = $"unit/{(style == "digital" ? 's' : style[0])}/";
        return new JsIntl(proto, "DurationFormat", new DurationWriter(texts, digits, forms, fraction, all => WriteList(texts, key, all))) { Resolved = resolved };
    }

    // What isn't said about a unit depends on the unit before it: after hours with digits only, there are minutes with two digits.
    private static UnitForm UnitFormOf(JsObject? o, Unit unit, string name, string style, string before, bool isPadded)
    {
        var isClock = unit is Unit.Hour or Unit.Minute or Unit.Second;
        var said = Choice(o, name, isClock ? s_clockStyles : unit > Unit.Second ? s_clockStyles[..^1] : s_widths);
        var (usual, isAlways) = said is not null ? (said, true)
            : style == "digital" ? (unit < Unit.Hour ? "short" : "numeric", isClock)
            : before is "fraction" or "numeric" or "2-digit" ? ("numeric", isClock)
            : (style, false);
        (usual, isAlways) = usual == "numeric" && unit > Unit.Second ? ("fraction", false) : (usual, isAlways);
        isAlways = Choice(o, name + "Display", ["auto", "always"]) is { } display ? display == "always" : isAlways;
        var form = new UnitForm(usual, isAlways);
        if (usual == "fraction" ? isAlways : before == "fraction" || before is "numeric" or "2-digit" && !form.IsNumeric)
        {
            throw Runtime.RangeError($"Invalid {(usual == "fraction" ? "display" : "style")} for {name} in Intl.DurationFormat, {(usual == "fraction" ? "which are digits after the unit before them" : "after a unit with digits only")}");
        }

        return form.IsNumeric && (unit == Unit.Hour && isPadded || unit is Unit.Minute or Unit.Second && before is "numeric" or "2-digit") ? form with { Style = "2-digit" } : form;
    }

    // DisplayNames, such as the name of a country

    private void AddDisplayNames(JsObject intl)
    {
        var p = new JsObject(ObjectPrototype);
        IntlConstructor(intl, "DisplayNames", 2, p, (proto, a) =>
        {
            var requested = LocalesOf(a[0]);
            var o = OptionsOf(a[1]) ?? throw Runtime.TypeError("Incorrect options information provided");
            Matcher(o);
            var style = Choice(o, "style", s_widths) ?? "long";
            var type = Choice(o, "type", ["language", "region", "script", "currency", "calendar", "dateTimeField"]) ?? throw Runtime.TypeError("Required option \"type\" must not be undefined");
            var fallback = Choice(o, "fallback", ["code", "none"]) ?? "code";
            var isDialect = (Choice(o, "languageDisplay", ["dialect", "standard"]) ?? "dialect") == "dialect";
            var (locale, texts, _) = Resolve(requested, []);
            List<(string, object?)> resolved = [("locale", locale), ("style", style), ("type", type), ("fallback", fallback)];
            if (type == "language")
            {
                resolved.Add(("languageDisplay", isDialect ? "dialect" : "standard"));
            }

            return new JsIntl(proto, "DisplayNames", (Func<string, string?>)(code => (type switch
            {
                "language" => NameOfLanguage(texts, code = LanguageCode(code), isDialect, style != "long"),
                "region" => LocaleId.IsRegion(code) ? NameOf(texts, "r", code = code.ToUpperInvariant(), style != "long") : throw WrongCode(),
                "script" => LocaleId.IsScript(code) ? texts.Get('x', $"s/{code = char.ToUpperInvariant(code[0]) + code[1..].ToLowerInvariant()}") : throw WrongCode(),
                "currency" => code.Length == 3 && code.All(char.IsAsciiLetter) ? texts.Get('c', (code = code.ToUpperInvariant()) + "/") : throw WrongCode(),
                "calendar" => LocaleId.IsType(code) ? texts.Get('x', $"c/{((code = LocaleId.Usual("u", "ca", code.ToLowerInvariant())) == "gregory" ? "gregorian" : code)}") : throw WrongCode(),
                _ => texts.Get('r', $"{FieldOf(code)}/{style[0]}"),
            }) ?? (fallback == "code" ? code : null))) { Resolved = resolved };
        });
        Method(p, "of", 1, (self, a) => ((Func<string, string?>)This(self, "DisplayNames", "of").Writer)(Runtime.ToStr(a[0])));

        static JsException WrongCode() => Runtime.RangeError("Invalid argument to Intl.DisplayNames.prototype.of");
        static string FieldOf(string code) => code switch
        {
            "era" or "year" or "quarter" or "month" or "weekday" or "day" or "hour" or "minute" or "second" => code,
            "weekOfYear" => "week", "dayPeriod" => "dayperiod", "timeZoneName" => "zone", _ => throw WrongCode(),
        };
        static string LanguageCode(string code) => LocaleId.Parse(code) is { } id && !code.Contains('_') && id.ToString() == id.Base ? id.Base : throw WrongCode();
    }

    private static string? NameOf(LocaleTexts texts, string kind, string code, bool isShort) => (isShort ? texts.Get('x', $"{kind}/{code}~") : null) ?? texts.Get('x', $"{kind}/{code}");

    // Such as British English, or Swedish (Finland).
    private static string? NameOfLanguage(LocaleTexts texts, string code, bool isDialect, bool isShort)
    {
        var id = LocaleId.Parse(code)!;
        var (script, region) = (id.Script, id.Region);
        string? name = null;
        if (isDialect)
        {
            name = NameOf(texts, "l", string.Join('-', ((string[])[id.Language, script, region]).Where(p => p != "")), isShort);
            (script, region) = name is null ? (script, region) : ("", "");
        }

        name ??= NameOf(texts, "l", id.Language, isShort);
        if (name is null)
        {
            return null;
        }

        List<string> more = [];
        if (script != "")
        {
            more.Add(texts.Get('x', $"s/{script}") ?? script);
        }

        if (region != "")
        {
            more.Add(NameOf(texts, "r", region, isShort) ?? region);
        }

        more.AddRange(id.Variants.Select(v => texts.Get('x', $"v/{v.ToUpperInvariant()}") ?? v.ToUpperInvariant()));
        if (more.Count == 0)
        {
            return name;
        }

        var all = more.Select(m => m.Replace('(', '[').Replace(')', ']')).Aggregate((a, b) => (texts.Get('x', "and") ?? "{0}, {1}").Replace("{0}", a).Replace("{1}", b));
        return (texts.Get('x', "with") ?? "{0} ({1})").Replace("{0}", name).Replace("{1}", all);
    }

    // Collator. .NET has the order of letters in different languages.

    private void AddCollator(JsObject intl)
    {
        var p = new JsObject(ObjectPrototype);
        IntlConstructor(intl, "Collator", 0, p, (proto, a) => MakeCollator(proto, a[0], a[1]), isCalled: true);
        BoundMethod(p, "Collator", "compare", 2, (intl, a) => Runtime.Box(((Func<string, string, int>)intl.Writer)(Runtime.ToStr(a[0]), Runtime.ToStr(a[1]))));
    }

    // Other orders than the usual one.
    private static bool HasOrder(LocaleTexts texts, string name) => name is "emoji" or "eor"
        || $"{texts.Language.Split('-')[0]}-{name}" is "ar-compat" or "de-phonebk" or "es-trad" or "fi-trad" or "ko-searchjl" or "vi-trad" or "zh-pinyin" or "zh-stroke" or "zh-zhuyin";

    private static JsIntl MakeCollator(JsObject? proto, object? locales, object? given)
    {
        var requested = LocalesOf(locales);
        var o = given is null ? null : Runtime.ToObject(given);
        var usage = Choice(o, "usage", ["sort", "search"]) ?? "sort";
        Matcher(o);
        var collation = TypeOption(o, "collation");
        var numeric = Truth(o, "numeric");
        var caseFirst = Choice(o, "caseFirst", ["upper", "lower", "false"]);
        var (locale, texts, found) = Resolve(requested, [("co", collation, HasOrder), ("kf", caseFirst, (_, c) => c is "upper" or "lower" or "false"),
            ("kn", numeric switch { true => "", false => "false", _ => null }, (_, n) => n is "" or "false")]);
        var sensitivity = Choice(o, "sensitivity", ["base", "accent", "case", "variant"]) ?? "variant";
        var ignoresPunctuation = Truth(o, "ignorePunctuation") ?? texts.Language == "th";
        var isNumeric = found.GetValueOrDefault("kn") == "";
        var usualFirst = texts.Language == "da" ? "upper" : "false";
        var first = found.GetValueOrDefault("kf") ?? usualFirst;

        // .NET changes the order of letters with other widths unless it is told to ignore them. They aren't ignored when nothing else is.
        const CompareOptions Widths = CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType;
        var options = sensitivity switch { "base" => CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | Widths, "accent" => CompareOptions.IgnoreCase | Widths, "case" => CompareOptions.IgnoreNonSpace | Widths, _ => CompareOptions.None };
        return new(proto, "Collator", Comparer(texts, usage == "search" ? "search" : found.GetValueOrDefault("co"), options | (isNumeric ? CompareOptions.NumericOrdering : 0), ignoresPunctuation, first == "upper" != (usualFirst == "upper")))
        {
            Resolved = [("locale", locale), ("usage", usage), ("sensitivity", sensitivity), ("ignorePunctuation", Runtime.Box(ignoresPunctuation)), ("collation", found.GetValueOrDefault("co") ?? "default"), ("numeric", Runtime.Box(isNumeric)), ("caseFirst", first)],
        };
    }

    private static Func<string, string, int> Comparer(LocaleTexts texts, string? collation, CompareOptions options, bool ignoresPunctuation, bool isOtherFirst)
    {
        var name = collation is null ? texts.Locale : $"{texts.Locale}-u-co-{collation}";
        CompareInfo info;
        try
        {
            info = CultureInfo.GetCultureInfo(name).CompareInfo;
        }
        catch (CultureNotFoundException)
        {
            info = CultureInfo.InvariantCulture.CompareInfo;
        }

        var isTurkish = texts.Language is "tr" or "az";
        return (a, b) =>
        {
            (a, b) = (Usual(a), Usual(b));
            var order = Math.Sign(info.Compare(a, b, options));
            return isOtherFirst && order != 0 && info.Compare(LowerCase(a, isTurkish), LowerCase(b, isTurkish), options) == 0 ? -order : order;
        };

        string Usual(string text)
        {
            text = ignoresPunctuation && text.Any(IsPunctuation) ? string.Concat(text.Where(c => !IsPunctuation(c))) : text;
            return Ascii.IsValid(text) ? text : Normalize(text, NormalizationForm.FormC);
        }

        static bool IsPunctuation(char c) => char.IsPunctuation(c) || char.IsWhiteSpace(c);
    }

    // What toLocaleString and the like do without options is the same each time.
    private static T Usual<T>(string kind, object? locales, object? options, Func<object?, object?, JsIntl> make) where T : class => options is not null || locales is not (null or string) ? (T)make(locales, options).Writer
        : Writer((kind, locales as string ?? $"={CultureInfo.CurrentCulture.Name}", kind is "date" or "time" or "all" ? TimeZone.Local.Name : ""), () => (T)make(locales, null).Writer);

    private static string WriteNumber(Amount amount, object? locales, object? options) => Usual<NumberWriter>("number", locales, options, (l, o) => MakeNumberFormat(null, l, o)).WriteText(amount);

    private static string WriteDate(double time, string kind, object? locales, object? options) => double.IsNaN(time) ? "Invalid Date"
        : Usual<DateWriter>(kind, locales, options, (l, o) => MakeDateTimeFormat(null, l, o, kind == "all" ? "any" : kind, kind)).WriteText(time);

    private static int CompareTexts(string a, string b, object? locales, object? options) => Usual<Func<string, string, int>>("order", locales, options, (l, o) => MakeCollator(null, l, o))(a, b);

    // Turkish has two kinds of i.
    private static bool IsTurkish(object? locales) => LocalesOf(locales) is [var first, ..] && LocaleId.Parse(first)!.Language is "tr" or "az";

    // Segmenter

    private void AddSegmenter(JsObject intl)
    {
        var p = new JsObject(ObjectPrototype);
        IntlConstructor(intl, "Segmenter", 0, p, (proto, a) =>
        {
            var requested = LocalesOf(a[0]);
            var o = OptionsOf(a[1]);
            Matcher(o);
            var granularity = Choice(o, "granularity", ["grapheme", "word", "sentence"]) ?? "grapheme";
            var (locale, _, _) = Resolve(requested, []);
            return new JsIntl(proto, "Segmenter", granularity) { Resolved = [("locale", locale), ("granularity", granularity)] };
        });

        var segments = new JsObject(ObjectPrototype);
        var iterator = new StepsPrototype(this, "Segmenter String Iterator");
        Method(p, "segment", 1, (self, a) =>
        {
            var granularity = (string)This(self, "Segmenter", "segment").Writer;
            var text = Runtime.ToStr(a[0]);
            return new JsIntl(segments, "%Segments", Segments.Of(text, granularity));
        });
        object? Segment(Segments all, int index)
        {
            var (start, end) = (all.Starts[index], index + 1 < all.Starts.Count ? all.Starts[index + 1] : all.Text.Length);
            var segment = new JsObject(ObjectPrototype);
            segment.Add("segment", all.Text[start..end], P.All);
            segment.Add("index", Runtime.Box(start), P.All);
            segment.Add("input", all.Text, P.All);
            if (all.Granularity == "word")
            {
                segment.Add("isWordLike", Runtime.Box(all.Text[start..end].EnumerateRunes().Any(Rune.IsLetterOrDigit)), P.All);
            }

            return segment;
        }

        Method(segments, "containing", 1, (self, a) =>
        {
            var all = (Segments)This(self, "%Segments", "containing").Writer;
            var place = Runtime.ToInteger(a[0]);
            return place < 0 || place >= all.Text.Length ? null : Segment(all, all.Starts.FindLastIndex(s => s <= place));
        });
        Method(segments, JsSymbol.Iterator, "[Symbol.iterator]", 0, (self, _) =>
        {
            var all = (Segments)This(self, "%Segments", "[Symbol.iterator]").Writer;
            return Steps(iterator, Enumerable.Range(0, all.Starts.Count).Select(i => Segment(all, i)));
        });
    }
}
