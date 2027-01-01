using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;

namespace Pageside.Engine;

/// <summary>What Intl.NumberFormat and the others make: an object with something that does the work.</summary>
internal sealed class JsIntl(JsObject? proto, string name, object writer) : JsObject(proto)
{
    public string Name { get; } = name;

    public object Writer { get; } = writer;

    /// <summary>What resolvedOptions gives, in order.</summary>
    public List<(string Name, object? Value)> Resolved { get; init; } = [];

    public Plurals? Plurals { get; init; }

    /// <summary>How dates from Temporal are written, which don't have all parts of a moment.</summary>
    public Func<DateForm, DateWriter?>? Forms { get; init; }

    /// <summary>The function that format or compare is, when somebody has asked for it.</summary>
    public JsFunction? Bound { get; set; }
}

public sealed partial class Realm
{
    private void AddIntl()
    {
        var intl = new JsLate(ObjectPrototype, intl =>
        {
            Tag(intl, "Intl");
            Method(intl, "getCanonicalLocales", 1, (_, a) => Array(LocalesOf(a[0])));
            Method(intl, "supportedValuesOf", 1, (_, a) => Array(SupportedValues(Runtime.ToStr(a[0]))));
            AddLocale(intl);
            AddNumberFormat(intl);
            AddPluralRules(intl);
            AddDateTimeFormat(intl);
            AddListFormat(intl);
            AddRelativeTimeFormat(intl);
            AddDurationFormat(intl);
            AddDisplayNames(intl);
            AddCollator(intl);
            AddSegmenter(intl);
        });
        Global.Define("Intl", intl, P.Hidden);
    }

    private NativeFunction IntlConstructor(JsObject intl, string name, int length, JsObject prototype, Func<JsObject, Args, JsObject> make, bool isCalled = false)
    {
        NativeFunction type = null!;
        type = new NativeFunction(this, name, length, (self, a) =>
            {
                var made = isCalled ? make(prototype, a) : throw Runtime.TypeError($"Constructor Intl.{name} requires 'new'");
                if (name == "Collator" || self is not JsObject o || !Runtime.IsInstance(self, type))
                {
                    return made;
                }

                // An old way to make a type that extends this one.
                return o.TryDefine(s_inside, Descriptor.Of(made, P.None)) ? o : throw Runtime.TypeError("Cannot redefine property: IntlLegacyConstructedSymbol");
            },
            (target, a) => make(PrototypeFor(target, prototype), a)) { FindsPrototype = true };
        type.SetPrototype(prototype, P.None);
        prototype.Define("constructor", type, P.Hidden);
        intl.Define(name, type, P.Hidden);
        Tag(prototype, $"Intl.{name}");
        if (name == "Locale")
        {
            return type;
        }

        Method(type, "supportedLocalesOf", 1, (_, a) =>
        {
            var locales = LocalesOf(a[0]);
            Matcher(a[1] is null ? null : Runtime.ToObject(a[1]));
            return Array(locales.Where(l => Locales.Best(LocaleId.Parse(l)!.Base) is not null));
        });
        Method(prototype, "resolvedOptions", 0, (self, _) =>
        {
            var options = new JsObject(ObjectPrototype);
            foreach (var (key, value) in This(self, name, "resolvedOptions").Resolved)
            {
                options.Define(key, value is JsArray list ? Array(list.Values) : value);
            }

            return options;
        });
        return type;
    }

    private static readonly JsSymbol s_inside = new("IntlLegacyConstructedSymbol");

    private static JsIntl This(object? self, string name, string method) => self is JsIntl intl && intl.Name == name ? intl
        : name is "NumberFormat" or "DateTimeFormat" && method is "format" or "resolvedOptions" && self is JsObject o && o.Get(s_inside) is JsIntl inside && inside.Name == name ? inside
        : throw Runtime.TypeError($"Method {(name == "Locale" ? "get " : "")}Intl.{name}.prototype.{method} called on incompatible receiver {Runtime.Describe(self)}");

    // A method that is a function by itself, so that it can be given to map. It is made when somebody asks for it.
    private void BoundMethod(JsObject prototype, string type, string name, int length, Func<JsIntl, Args, object?> code) => Getter(prototype, name, (self, _) =>
    {
        var intl = This(self, type, name);
        return intl.Bound ??= Function("", length, (_, a) => code(intl, a));
    });

    // What programs ask for

    /// <summary>The usual names of the locales that are asked for.</summary>
    private static List<string> LocalesOf(object? locales)
    {
        if (locales is null)
        {
            return [];
        }

        var all = new List<string>();
        if (locales is string or Rope or JsIntl { Name: "Locale" })
        {
            Add(locales);
            return all;
        }

        var list = Runtime.ToObject(locales);
        var length = Runtime.LengthOf(list);
        for (var i = 0.0; i < length; i++)
        {
            if (TryAt(list, i, out var locale))
            {
                Add(locale is string or Rope or JsObject ? locale : throw Runtime.TypeError("Language ID should be string or object."));
            }
        }

        return all;

        void Add(object locale)
        {
            var text = locale is JsIntl { Name: "Locale", Writer: LocaleId made } ? made.ToString() : ReadLocale(Runtime.ToStr(locale)).ToString();
            if (!all.Contains(text))
            {
                all.Add(text);
            }
        }
    }

    private static LocaleId ReadLocale(string text) => LocaleId.Parse(text) ?? throw Runtime.RangeError($"Incorrect locale information provided");

    private static JsObject? OptionsOf(object? options) => options is null ? null : options as JsObject ?? throw Runtime.TypeError("Incorrect options information provided");

    /// <summary>One of some texts that an option can be, or null when it isn't there.</summary>
    private static string? Choice(JsObject? options, string name, ReadOnlySpan<string> among)
    {
        if (options?.Get(name) is not { } value)
        {
            return null;
        }

        var text = Runtime.ToStr(value);
        return among.IsEmpty || among.Contains(text) ? text : throw Runtime.RangeError($"Value {text} out of range for Intl options property {name}");
    }

    private static bool? Truth(JsObject? options, string name) => options?.Get(name) is { } value ? Runtime.Truthy(value) : null;

    private static int? Number(object? value, string name, int least, int most)
    {
        if (value is null)
        {
            return null;
        }

        var number = Runtime.ToNumber(value);
        return number >= least && number <= most ? (int)Math.Floor(number) : throw Runtime.RangeError($"{name} value is out of range.");
    }

    private static void Matcher(JsObject? options) => Choice(options, "localeMatcher", ["lookup", "best fit"]);

    /// <summary>Such as the name of a calendar.</summary>
    private static string? TypeOption(JsObject? options, string name) =>
        Choice(options, name, []) is not { } type ? null : LocaleId.IsType(type) ? type.ToLowerInvariant() : throw Runtime.RangeError($"Invalid {name} : {type}");

    /// <summary>
    /// Finds the first locale that there is. Its name can also tell which digits or calendar to use, and so can the options, which are asked first.
    /// </summary>
    private static (string Locale, LocaleTexts Texts, Dictionary<string, string> Found) Resolve(List<string> requested, (string Key, string? Option, Func<LocaleTexts, string, bool> IsRight)[] keys)
    {
        LocaleId? id = null;
        string? best = null;
        foreach (var locale in requested)
        {
            id = LocaleId.Parse(locale)!;
            if ((best = Locales.Best(id.Base)) is not null)
            {
                break;
            }
        }

        (id, best) = best is null ? (null, Locales.Default) : (id, best);
        var texts = Locales.Of(best);
        var found = new Dictionary<string, string>();
        var said = new LocaleId();
        foreach (var (key, option, isRight) in keys)
        {
            var usual = option is null ? null : LocaleId.Usual("u", key, option.ToLowerInvariant());
            if (id is not null && id.Keywords.TryGetValue(key, out var value) && isRight(texts, value))
            {
                found[key] = value;
                if (usual is null || usual == value || !isRight(texts, usual))
                {
                    said.Keywords[key] = value;
                    continue;
                }
            }

            if (usual is not null && isRight(texts, usual))
            {
                found[key] = usual;
            }
        }

        return (said.Keywords.Count == 0 ? best : $"{best}{said.ToString()}", texts, found);
    }

    private static bool HasDigits(LocaleTexts texts, string name) => Locales.Shared($"digits/{name}") is not null;

    private static string DigitsFor(LocaleTexts texts, Dictionary<string, string> found) => found.GetValueOrDefault("nu") ?? texts.Get('n', "digits") ?? "latn";

    private static IEnumerable<string> SupportedValues(string key) => key switch
    {
        "calendar" => Calendar.Names,
        "collation" => ["compat", "emoji", "eor", "phonebk", "pinyin", "searchjl", "stroke", "trad", "zhuyin"],
        "currency" => Locales.Of("en").KeysOf('c', "").Where(k => k.EndsWith('/')).Select(k => k[..^1]).Order(StringComparer.Ordinal),
        "numberingSystem" => Locales.SharedWith("digits/").Select(d => d.Key).Order(StringComparer.Ordinal),
        "timeZone" => TimeZone.All,
        "unit" => s_units.Order(StringComparer.Ordinal),
        _ => throw Runtime.RangeError($"Invalid key : {key}"),
    };


    private static readonly string[] s_units =
    [
        "acre", "bit", "byte", "celsius", "centimeter", "day", "degree", "fahrenheit", "fluid-ounce", "foot", "gallon", "gigabit", "gigabyte", "gram", "hectare", "hour", "inch", "kilobit", "kilobyte", "kilogram",
        "kilometer", "liter", "megabit", "megabyte", "meter", "microsecond", "mile", "mile-scandinavian", "milliliter", "millimeter", "millisecond", "minute", "month", "nanosecond", "ounce", "percent", "petabyte",
        "pound", "second", "stone", "terabit", "terabyte", "week", "yard", "year",
    ];

    private JsArray PartsOf(IEnumerable<Part> parts, Action<JsObject, Part>? more = null, string source = "source") => Array(Joined(parts).Select(p =>
    {
        var part = new JsObject(ObjectPrototype);
        part.Add("type", p.Type, P.All);
        part.Add("value", p.Text, P.All);
        if (p.Source is not null)
        {
            part.Add(source, p.Source, P.All);
        }

        more?.Invoke(part, p);
        return (object?)part;
    }));

    // Literals that are beside each other are one.
    private static List<Part> Joined(IEnumerable<Part> parts)
    {
        var joined = new List<Part>();
        foreach (var part in parts)
        {
            if (joined.Count > 0 && part.Type == "literal" && joined[^1] is { Type: "literal" } last && last.Source == part.Source)
            {
                joined[^1] = last with { Text = last.Text + part.Text };
            }
            else if (part.Text != "")
            {
                joined.Add(part);
            }
        }

        return joined;
    }

    // Locale

    private void AddLocale(JsObject intl)
    {
        var p = new JsObject(ObjectPrototype);
        var type = IntlConstructor(intl, "Locale", 1, p, (proto, a) =>
        {
            if (a[0] is not (string or Rope or JsObject))
            {
                throw Runtime.TypeError("First argument to Intl.Locale constructor can't be empty or missing");
            }

            var id = ReadLocale(a[0] is JsIntl { Name: "Locale", Writer: LocaleId made } ? made.ToString() : Runtime.ToStr(a[0]));
            var options = a[1] is null ? null : Runtime.ToObject(a[1]);
            string? Read(string name, Func<string, bool>? isRight, ReadOnlySpan<string> among = default)
            {
                var text = Choice(options, name, among);
                return text is null || isRight?.Invoke(text) != false ? text : throw Runtime.RangeError("Incorrect locale information provided");
            }

            id.Language = Read("language", LocaleId.IsLanguage)?.ToLowerInvariant() ?? id.Language;
            id.Script = Read("script", LocaleId.IsScript) ?? id.Script;
            id.Region = Read("region", LocaleId.IsRegion) ?? id.Region;
            id.Variants = Read("variants", v => v.Split('-') is var all && all.All(LocaleId.IsVariant) && all.Distinct(StringComparer.OrdinalIgnoreCase).Count() == all.Length)?.ToLowerInvariant().Split('-').ToList() ?? id.Variants;
            void Set(string key, string? value)
            {
                if (value is not null)
                {
                    id.Keywords[key] = value.ToLowerInvariant();
                }
            }

            Set("ca", Read("calendar", LocaleId.IsType));
            Set("co", Read("collation", LocaleId.IsType));
            Set("fw", Read("firstDayOfWeek", null) is { } day ? s_dayNames.GetValueOrDefault(day, day) is var name && LocaleId.IsType(name) ? name : throw Runtime.RangeError($"Invalid firstDayOfWeek : {day}") : null);
            Set("hc", Read("hourCycle", null, ["h11", "h12", "h23", "h24"]));
            Set("kf", Read("caseFirst", null, ["upper", "lower", "false"]));
            foreach (var (key, _) in id.Keywords.Where(k => k.Value == "true").ToList())
            {
                id.Keywords[key] = "";
            }

            Set("kn", Truth(options, "numeric") is { } isNumeric ? isNumeric ? "" : "false" : null);
            Set("nu", Read("numberingSystem", LocaleId.IsType));
            id.MakeUsual();
            return new JsIntl(proto, "Locale", id);
        });

        LocaleId Id(object? self, string method) => (LocaleId)This(self, "Locale", method).Writer;
        JsIntl Make(LocaleId id) => new(p, "Locale", ReadLocale(id.ToString()));
        Method(p, "toString", 0, (self, _) => Id(self, "toString").ToString());
        Method(p, "maximize", 0, (self, _) =>
        {
            var id = ReadLocale(Id(self, "maximize").ToString());
            (id.Language, id.Script, id.Region) = Locales.Likely(id.Language, id.Script, id.Region);
            return Make(id);
        });
        Method(p, "minimize", 0, (self, _) =>
        {
            var id = ReadLocale(Id(self, "minimize").ToString());
            var full = Locales.Likely(id.Language, id.Script, id.Region);
            foreach (var (script, region) in (ReadOnlySpan<(string, string)>)[("", ""), ("", full.Region), (full.Script, "")])
            {
                if (Locales.Likely(full.Language, script, region) == full)
                {
                    (id.Language, id.Script, id.Region) = (full.Language, script, region);
                    return Make(id);
                }
            }

            (id.Language, id.Script, id.Region) = full;
            return Make(id);
        });
        foreach (var (name, get) in (ReadOnlySpan<(string, Func<LocaleId, object?>)>)[("baseName", id => id.Base), ("calendar", Keyword("ca")), ("caseFirst", Keyword("kf")), ("collation", Keyword("co")), ("firstDayOfWeek", Keyword("fw")), ("hourCycle", Keyword("hc")),
            ("language", id => id.Language), ("numberingSystem", Keyword("nu")), ("numeric", id => Runtime.Box(id.Keywords.TryGetValue("kn", out var value) && value == "")),
            ("region", id => id.Region == "" ? null : id.Region), ("script", id => id.Script == "" ? null : id.Script), ("variants", id => id.Variants.Count == 0 ? null : string.Join('-', id.Variants))])
        {
            Getter(p, name, (self, _) => get(Id(self, name)));
        }

        static Func<LocaleId, object?> Keyword(string key) => id => id.Keywords.GetValueOrDefault(key);

        // What is usual where the locale is used.
        static string RegionOf(LocaleId id)
        {
            string? Inside(string key) => id.Keywords.TryGetValue(key, out var value) && value.Length > 2 && value[..2].ToUpperInvariant() is var region && Locales.Shared($"hours/{region}") is not null ? region : null;
            return Inside("rg") ?? (id.Region != "" ? id.Region : Inside("sd") ?? Locales.Likely(id.Language, id.Script, "").Region);
        }

        Method(p, "getCalendars", 0, (self, _) => Id(self, "getCalendars") is var id && id.Keywords.TryGetValue("ca", out var one) ? Array(one)
            : Array((Locales.Shared($"calendars/{RegionOf(id)}") ?? "gregorian").Split(' ').Select(c => (object)(c == "gregorian" ? "gregory" : c))));
        Method(p, "getCollations", 0, (self, _) => Id(self, "getCollations").Keywords.TryGetValue("co", out var one) ? Array(one) : Array("emoji", "eor"));
        Method(p, "getHourCycles", 0, (self, _) => Id(self, "getHourCycles") is var id && id.Keywords.TryGetValue("hc", out var one) ? Array(one) : Array(HourCycles.Usual(Locales.Of(Locales.Best(id.Base) ?? "en-US"), RegionOf(id))));
        Method(p, "getNumberingSystems", 0, (self, _) =>
        {
            var id = Id(self, "getNumberingSystems");
            if (id.Keywords.TryGetValue("nu", out var one))
            {
                return Array(one);
            }

            var texts = Locales.Of(Locales.Best(id.Base) ?? "en-US");
            return Array(new[] { texts.Get('n', "digits"), texts.Get('n', "native") }.Where(d => d is not null && HasDigits(texts, d)).Distinct());
        });
        Method(p, "getTimeZones", 0, (self, _) => Id(self, "getTimeZones") is { Region: not "" } id ? Array(TimeZone.In(id.Region)) : null);
        Method(p, "getTextInfo", 0, (self, _) =>
        {
            var id = Id(self, "getTextInfo");
            var info = new JsObject(ObjectPrototype);
            var script = Locales.Likely(id.Language, id.Script, id.Region).Script;
            info.Define("direction", Locales.Shared("leftwards")!.Split(' ').Contains(script) ? "rtl" : Locales.Shared("rightwards")!.Split(' ').Contains(script) ? "ltr" : null);
            return info;
        });
        Method(p, "getWeekInfo", 0, (self, _) =>
        {
            var id = Id(self, "getWeekInfo");
            var region = RegionOf(id);
            var info = new JsObject(ObjectPrototype);
            double Day(string name) => 1 + System.Array.IndexOf(s_days7, name);
            string Find(string kind) => Locales.Shared($"{kind}/{region}") ?? Locales.Shared($"{kind}/001")!;
            info.Define("firstDay", Runtime.Box(Day(id.Keywords.TryGetValue("fw", out var first) && s_days7.Contains(first) ? first : Find("firstDay"))));
            var (start, end) = (Day(Find("weekendStart")), Day(Find("weekendEnd")));
            info.Define("weekend", Array(Enumerable.Range(1, 7).Where(d => start <= end ? d >= start && d <= end : d >= start || d <= end).Select(d => Runtime.Box(d))));
            return info;
        });
    }

    private static readonly string[] s_days7 = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];
    private static readonly Dictionary<string, string> s_dayNames = new() { ["0"] = "sun", ["1"] = "mon", ["2"] = "tue", ["3"] = "wed", ["4"] = "thu", ["5"] = "fri", ["6"] = "sat", ["7"] = "sun" };

    // NumberFormat

    private void AddNumberFormat(JsObject intl)
    {
        var p = new JsObject(ObjectPrototype);
        IntlConstructor(intl, "NumberFormat", 0, p, (proto, a) => MakeNumberFormat(proto, a[0], a[1]), isCalled: true);
        BoundMethod(p, "NumberFormat", "format", 1, (intl, a) => ((NumberWriter)intl.Writer).WriteText(Amount.Of(a[0])));
        Method(p, "formatToParts", 1, (self, a) => PartsOf(((NumberWriter)This(self, "NumberFormat", "formatToParts").Writer).Write(Amount.Of(a[0]))));
        List<Part> Range(object? self, Args a, string method)
        {
            var writer = (NumberWriter)This(self, "NumberFormat", method).Writer;
            var (from, to) = ReadRange(a);
            return writer.WriteRange(from, to);
        }

        Method(p, "formatRange", 2, (self, a) => NumberWriter.TextOf(Range(self, a, "formatRange")));
        Method(p, "formatRangeToParts", 2, (self, a) => PartsOf(Range(self, a, "formatRangeToParts")));
    }

    private static (Amount From, Amount To) ReadRange(Args a)
    {
        if (a[0] is null || a[1] is null)
        {
            throw Runtime.TypeError("start or end is undefined");
        }

        var (from, to) = (Amount.Of(a[0]), Amount.Of(a[1]));
        return from.IsNaN || to.IsNaN ? throw Runtime.RangeError("Invalid value: NaN") : (from, to);
    }

    private static JsIntl MakeNumberFormat(JsObject? proto, object? locales, object? given)
    {
        var requested = LocalesOf(locales);
        var o = given is null ? null : Runtime.ToObject(given);
        Matcher(o);
        var (locale, texts, found) = Resolve(requested, [("nu", TypeOption(o, "numberingSystem"), HasDigits)]);
        var digits = DigitsFor(texts, found);

        var style = Choice(o, "style", ["decimal", "percent", "currency", "unit"]) ?? "decimal";
        var currency = Choice(o, "currency", []);
        currency = currency is null ? style == "currency" ? throw Runtime.TypeError("Currency code is required with currency style.") : null
            : currency.Length == 3 && currency.All(char.IsAsciiLetter) ? currency.ToUpperInvariant() : throw Runtime.RangeError($"Invalid currency code : {currency}");
        var currencyDisplay = Choice(o, "currencyDisplay", ["code", "symbol", "narrowSymbol", "name"]) ?? "symbol";
        var currencySign = Choice(o, "currencySign", ["standard", "accounting"]) ?? "standard";
        var unit = Choice(o, "unit", []);
        unit = unit is null ? style == "unit" ? throw Runtime.TypeError("Unit is required with unit style.") : null
            : s_units.Contains(unit) || unit.Split("-per-") is [var over, var under] && s_units.Contains(over) && s_units.Contains(under) ? unit : throw Runtime.RangeError($"Invalid unit argument for Intl.NumberFormat() '{unit}'");
        var unitDisplay = Choice(o, "unitDisplay", ["short", "narrow", "long"]) ?? "short";
        var notation = Choice(o, "notation", ["standard", "scientific", "engineering", "compact"]) ?? "standard";
        var places = style == "currency" && notation == "standard" ? int.Parse(Locales.Shared($"money/{currency}") ?? "2", CultureInfo.InvariantCulture) : 0;
        var rounding = ReadRounding(o, places, style == "currency" && notation == "standard" ? places : style == "percent" ? 0 : 3, notation == "compact");
        var compactDisplay = Choice(o, "compactDisplay", ["short", "long"]) ?? "short";
        var usual = notation == "compact" ? "min2" : "auto";
        var grouping = o?.Get("useGrouping") switch
        {
            null => usual,
            true => "always",
            var value when !Runtime.Truthy(value) => "false",
            var value => Runtime.ToStr(value) switch { "true" or "false" => usual, "min2" => "min2", "auto" => "auto", "always" => "always", var other => throw Runtime.RangeError($"Value {other} out of range for Intl.NumberFormat options property useGrouping") },
        };
        var signDisplay = Choice(o, "signDisplay", ["auto", "never", "always", "exceptZero", "negative"]) ?? "auto";
        var options = new NumberOptions
        {
            Style = style, Currency = currency, CurrencyDisplay = currencyDisplay, CurrencySign = currencySign, Unit = unit, UnitDisplay = unitDisplay, Notation = notation, CompactDisplay = compactDisplay,
            Grouping = grouping, SignDisplay = signDisplay, Rounding = rounding,
        };
        List<(string, object?)> resolved = [("locale", locale), ("numberingSystem", digits), ("style", style)];
        if (style == "currency")
        {
            resolved.AddRange([("currency", currency), ("currencyDisplay", currencyDisplay), ("currencySign", currencySign)]);
        }
        else if (style == "unit")
        {
            resolved.AddRange([("unit", unit), ("unitDisplay", unitDisplay)]);
        }

        AddDigits(resolved, rounding);
        resolved.AddRange([("useGrouping", grouping == "false" ? Runtime.False : grouping), ("notation", notation)]);
        if (notation == "compact")
        {
            resolved.Add(("compactDisplay", compactDisplay));
        }

        resolved.Add(("signDisplay", signDisplay));
        AddRounding(resolved, rounding);
        return new(proto, "NumberFormat", Writer((locale: texts.Locale, digits, options), () => new NumberWriter(texts, digits, options))) { Resolved = resolved };
    }

    private static void AddDigits(List<(string, object?)> resolved, Rounding rounding)
    {
        resolved.Add(("minimumIntegerDigits", Runtime.Box(rounding.MinimumWhole)));
        if (rounding.HasParts)
        {
            resolved.AddRange([("minimumFractionDigits", Runtime.Box(rounding.MinimumPart)), ("maximumFractionDigits", Runtime.Box(rounding.MaximumPart))]);
        }

        if (rounding.MaximumDigits > 0)
        {
            resolved.AddRange([("minimumSignificantDigits", Runtime.Box(rounding.MinimumDigits)), ("maximumSignificantDigits", Runtime.Box(rounding.MaximumDigits))]);
        }
    }

    private static void AddRounding(List<(string, object?)> resolved, Rounding rounding) => resolved.AddRange(
        [("roundingIncrement", Runtime.Box(rounding.Step)), ("roundingMode", rounding.Mode), ("roundingPriority", rounding.Priority), ("trailingZeroDisplay", rounding.HidesZeros ? "stripIfInteger" : "auto")]);

    private static readonly int[] s_steps = [1, 2, 5, 10, 20, 25, 50, 100, 200, 250, 500, 1000, 2000, 2500, 5000];

    private static Rounding ReadRounding(JsObject? o, int minimumPart, int maximumPart, bool isCompact)
    {
        var whole = Number(o?.Get("minimumIntegerDigits"), "minimumIntegerDigits", 1, 21) ?? 1;
        var (leastPart, mostPart, leastDigits, mostDigits) = (o?.Get("minimumFractionDigits"), o?.Get("maximumFractionDigits"), o?.Get("minimumSignificantDigits"), o?.Get("maximumSignificantDigits"));
        var step = Number(o?.Get("roundingIncrement"), "roundingIncrement", 1, 5000) ?? 1;
        if (!s_steps.Contains(step))
        {
            throw Runtime.RangeError("roundingIncrement value is out of range.");
        }

        var mode = Choice(o, "roundingMode", ["ceil", "floor", "expand", "trunc", "halfCeil", "halfFloor", "halfExpand", "halfTrunc", "halfEven"]) ?? "halfExpand";
        var priority = Choice(o, "roundingPriority", ["auto", "morePrecision", "lessPrecision"]) ?? "auto";
        var hidesZeros = Choice(o, "trailingZeroDisplay", ["auto", "stripIfInteger"]) == "stripIfInteger";
        maximumPart = step == 1 ? maximumPart : minimumPart;
        var (hasDigits, hasParts) = (leastDigits is not null || mostDigits is not null, leastPart is not null || mostPart is not null);
        var usesDigits = priority != "auto" || hasDigits;
        var usesParts = priority != "auto" || !usesDigits && (hasParts || !isCompact);
        var rounding = new Rounding { MinimumWhole = whole, Step = step, Mode = mode, HidesZeros = hidesZeros, HasParts = usesParts, Priority = priority };
        if (usesDigits)
        {
            var least = hasDigits ? Number(leastDigits, "minimumSignificantDigits", 1, 21) ?? 1 : 1;
            rounding = rounding with { MinimumDigits = least, MaximumDigits = hasDigits ? Number(mostDigits, "maximumSignificantDigits", least, 21) ?? 21 : 21 };
        }

        if (usesParts)
        {
            var (least, most) = (minimumPart, maximumPart);
            if (hasParts)
            {
                var (given, greatest) = (Number(leastPart, "minimumFractionDigits", 0, 100), Number(mostPart, "maximumFractionDigits", 0, 100));
                (least, most) = (given ?? Math.Min(minimumPart, greatest!.Value), greatest ?? Math.Max(maximumPart, given!.Value));
                if (least > most)
                {
                    throw Runtime.RangeError("maximumFractionDigits value is out of range.");
                }
            }

            rounding = rounding with { MinimumPart = least, MaximumPart = most };
        }

        if (!usesDigits && !usesParts)
        {
            // Such as 1.2K and 12K.
            rounding = rounding with { HasParts = true, Priority = "morePrecision", MinimumDigits = 1, MaximumDigits = 2 };
        }

        if (step != 1)
        {
            if (rounding.MaximumDigits > 0)
            {
                throw Runtime.TypeError("roundingIncrement value is invalid.");
            }

            if (rounding.MinimumPart != rounding.MaximumPart)
            {
                throw Runtime.RangeError("roundingIncrement value is out of range.");
            }
        }

        return rounding;
    }

    // Many ask for the same thing again and again, such as an amount in kronor. The writers don't change, so all engines can use them.
    private static readonly ConcurrentDictionary<object, object> s_writers = new();

    private static T Writer<T>(object key, Func<T> make) where T : class
    {
        if (s_writers.TryGetValue(key, out var writer))
        {
            return (T)writer;
        }

        writer = make();
        if (Interlocked.Increment(ref s_writerCount) <= 1000)
        {
            s_writers[key] = writer;
        }

        return (T)writer;
    }

    private static int s_writerCount;

    // PluralRules

    private void AddPluralRules(JsObject intl)
    {
        var p = new JsObject(ObjectPrototype);
        IntlConstructor(intl, "PluralRules", 0, p, (proto, a) =>
        {
            var requested = LocalesOf(a[0]);
            var o = a[1] is null ? null : Runtime.ToObject(a[1]);
            Matcher(o);
            var type = Choice(o, "type", ["cardinal", "ordinal"]) ?? "cardinal";
            var notation = Choice(o, "notation", ["standard", "scientific", "engineering", "compact"]) ?? "standard";
            var compactDisplay = Choice(o, "compactDisplay", ["short", "long"]) ?? "short";
            var rounding = ReadRounding(o, 0, 3, notation == "compact");
            var (locale, texts, _) = Resolve(requested, []);
            var plurals = Plurals.Of(texts, type == "ordinal");
            List<(string, object?)> resolved = [("locale", locale), ("type", type), ("notation", notation)];
            if (notation == "compact")
            {
                resolved.Add(("compactDisplay", compactDisplay));
            }

            AddDigits(resolved, rounding);
            var order = (string[])["zero", "one", "two", "few", "many", "other"];
            resolved.Add(("pluralCategories", Array(plurals.Forms.OrderBy(f => System.Array.IndexOf(order, f)))));
            AddRounding(resolved, rounding);
            var writer = new NumberWriter(texts, "latn", new() { Notation = notation, CompactDisplay = compactDisplay, Rounding = rounding }, plurals);
            return new JsIntl(proto, "PluralRules", (Func<Amount, string>)writer.FormOf) { Resolved = resolved, Plurals = plurals };
        });
        Method(p, "select", 1, (self, a) => ((Func<Amount, string>)This(self, "PluralRules", "select").Writer)(Amount.Of(a[0])));
        Method(p, "selectRange", 2, (self, a) =>
        {
            var intl = This(self, "PluralRules", "selectRange");
            if (a[0] is null || a[1] is null)
            {
                throw Runtime.TypeError("startRange or endRange is undefined");
            }

            var (from, to) = (Amount.Of(a[0]), Amount.Of(a[1]));
            var select = (Func<Amount, string>)intl.Writer;
            return from.IsNaN || to.IsNaN ? throw Runtime.RangeError("Invalid number value: NaN") : intl.Plurals!.FindRange(select(from), select(to));
        });
    }
}
