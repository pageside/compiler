// Writes src/Pageside.Engine/Locales.bin, which is how numbers, dates and lists are written in different languages.
//
//   npm pack cldr-{core,numbers-full,dates-full,units-full,misc-full,localenames-full,bcp47,cal-{buddhist,chinese,coptic,dangi,ethiopic,hebrew,indian,islamic,japanese,persian,roc}-full}@48.2.0
//   dotnet run tools/locales.cs -- <a folder with a folder for each package, such as core and dates-full>
//
// The file begins with a list of its parts: the name of each, a tab, and how long it is. An empty line ends the list. A part has a language and
// a kind of text, such as "sv/n" for numbers in Swedish, and is compressed by itself, so that only what is used has to be read. In it, a line with @
// and a locale comes before the lines of that locale. They are a key, a tab and a value, when the value isn't the same as in the locale's parent.
// The value is \0 when only the parent has one, and \u0001 when it is what the calendar that this one is like has.
#:property PublishAot=false

using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

if (args is not [var folder])
{
    Console.Error.WriteLine("Usage: dotnet run tools/locales.cs -- <folder>");
    return 1;
}

JsonObject Read(string package, string path) => JsonNode.Parse(File.ReadAllText(Path.Combine(folder, package, path)))!.AsObject();
JsonObject Supplemental(string name) => Read("core", $"supplemental/{name}.json")["supplemental"]!.AsObject();

var levels = Read("core", "coverageLevels.json")["effectiveCoverageLevels"]!.AsObject();
var languages = levels.Where(l => $"{l.Value}" is "modern" or "moderate").Select(l => LanguageOf(l.Key)).ToHashSet();
var locales = Read("core", "availableLocales.json")["availableLocales"]!["full"]!.AsArray().Select(l => $"{l}")
    .Where(l => l == "und" || languages.Contains(LanguageOf(l)) && File.Exists(Path.Combine(folder, "localenames-full", "main", l, "languages.json"))).ToList();
var parents = Supplemental("parentLocales")["parentLocales"]!["parentLocale"]!.AsObject().ToDictionary(p => p.Key, p => $"{p.Value}");
var parts = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["*"] = WriteShared() };
foreach (var (kind, read) in new (string, Func<string, Dictionary<string, string>>)[] { ("n", ReadNumbers), ("c", ReadCurrencies), ("d", l => ReadDates(l, "gregorian")), ("g", l => ReadCalendar(l, "generic")), ("b", l => ReadCalendar(l, "buddhist")),
    ("h", l => ReadCalendar(l, "chinese")), ("k", l => ReadCalendar(l, "coptic")), ("q", l => ReadCalendar(l, "dangi")), ("e", l => ReadCalendar(l, "ethiopic")), ("w", l => ReadCalendar(l, "hebrew")), ("s", l => ReadCalendar(l, "indian")),
    ("i", l => ReadCalendar(l, "islamic")), ("j", l => ReadCalendar(l, "japanese")), ("o", l => ReadCalendar(l, "roc")), ("p", l => ReadCalendar(l, "persian")), ("r", ReadRelative), ("z", ReadZones), ("u", ReadUnits), ("x", ReadNames) })
{
    var all = locales.AsParallel().ToDictionary(l => l, read);
    foreach (var family in locales.GroupBy(LanguageOf))
    {
        var text = new StringBuilder();
        foreach (var locale in family)
        {
            var same = locale == "und" ? [] : all[ParentOf(locale)];
            var lines = all[locale].Where(p => (same.GetValueOrDefault(p.Key) ?? "\u0001") != p.Value).Select(p => $"{p.Key}\t{p.Value}\n")
                // What only the parent has isn't there.
                .Concat(locale == "und" || ParentOf(locale) == "und" ? [] : same.Keys.Where(k => !all[locale].ContainsKey(k)).Select(k => $"{k}\t\0\n")).ToList();
            if (lines.Count > 0)
            {
                text.Append('@').Append(locale).Append('\n').AppendJoin("", lines);
            }
        }

        parts[$"{family.Key}/{kind}"] = text.ToString();
    }
}

var compressed = parts.AsParallel().AsOrdered().Select(p => (p.Key, Bytes: Compress(p.Value))).ToList();
var target = Path.Combine("src", "Pageside.Engine", "Locales.bin");
using (var file = File.Create(target))
{
    file.Write(Encoding.UTF8.GetBytes(string.Concat(compressed.Select(p => $"{p.Key}\t{p.Bytes.Length}\n")) + "\n"));
    compressed.ForEach(p => file.Write(p.Bytes));
}

Console.WriteLine($"{target}: {new FileInfo(target).Length} bytes, {locales.Count} locales");
foreach (var kind in compressed.GroupBy(p => p.Key[(p.Key.IndexOf('/') + 1)..]))
{
    Console.WriteLine($"  {kind.Key}: {kind.Sum(p => p.Bytes.Length)} bytes, {kind.Sum(p => parts[p.Key].Length)} characters");
}

return 0;

static string LanguageOf(string locale) => locale.Split('-')[0];

string ParentOf(string locale)
{
    var parent = parents.GetValueOrDefault(locale) ?? (locale.LastIndexOf('-') is > 0 and var end ? locale[..end] : "und");
    return locales.Contains(parent) ? parent : ParentOf(parent);
}

static byte[] Compress(string text)
{
    using var stream = new MemoryStream();
    using (var brotli = new BrotliStream(stream, new BrotliCompressionOptions { Quality = 11 }))
    {
        brotli.Write(Encoding.UTF8.GetBytes(text));
    }

    return stream.ToArray();
}

// Puts a value with a key, if there is one, and it can be on a line.
static void Put(Dictionary<string, string> values, string key, JsonNode? value)
{
    if (value is not null)
    {
        var text = $"{value}";
        values[key] = text.AsSpan().ContainsAny("\t\n\0") ? throw new InvalidDataException($"{key} has a character that separates") : text;
    }
}

static string Join(JsonNode? values, string key)
{
    // The seventh month of a leap year in the hebrew calendar comes last.
    var all = values!.AsObject().Where(v => !v.Key.Contains("-alt")).OrderBy(v => v.Key.Contains("-yeartype")).Select(v => $"{v.Value}").ToList();
    return all.Exists(v => v.Contains('|')) ? throw new InvalidDataException($"{key} has a character that separates") : string.Join('|', all);
}

// "unitPattern-count-one" is "one".
static string CountOf(string key) => key[(key.LastIndexOf("-count-", StringComparison.Ordinal) + "-count-".Length)..];

// Numbers: "min" is how many digits there are before the first group. The rest begins with the name of the digits, such as "latn/decimal".
Dictionary<string, string> ReadNumbers(string locale)
{
    var all = Read("numbers-full", $"main/{locale}/numbers.json")["main"]![locale]!["numbers"]!.AsObject();
    var values = new Dictionary<string, string>();
    var used = $"{all["defaultNumberingSystem"]}";
    Put(values, "digits", used);
    Put(values, "native", all["otherNumberingSystems"]?["native"]);
    Put(values, "min", all["minimumGroupingDigits"]);
    foreach (var (key, value) in all.Where(p => p.Key.Contains("-numberSystem-")))
    {
        var digits = key[(key.LastIndexOf('-') + 1)..];
        if (key.StartsWith("symbols-", StringComparison.Ordinal))
        {
            foreach (var (name, short_) in (ReadOnlySpan<(string, string)>)[("decimal", "decimal"), ("group", "group"), ("percentSign", "percent"), ("plusSign", "plus"), ("minusSign", "minus"), ("approximatelySign", "about"),
                ("exponential", "exponent"), ("infinity", "infinity"), ("nan", "nan"), ("currencyDecimal", "money-decimal"), ("currencyGroup", "money-group"), ("timeSeparator", "time")])
            {
                Put(values, $"{digits}/{short_}", value![name]);
            }
        }

        if (digits != used && digits != "latn")
        {
            continue;
        }

        if (key.StartsWith("decimalFormats-", StringComparison.Ordinal))
        {
            Put(values, $"{digits}/number", value!["standard"]);
            foreach (var width in (ReadOnlySpan<string>)["long", "short"])
            {
                PutCompact(values, $"{digits}/{width}", value[width]?["decimalFormat"]);
            }
        }
        else if (key.StartsWith("percentFormats-", StringComparison.Ordinal))
        {
            Put(values, $"{digits}/percentage", value!["standard"]);
        }
        else if (key.StartsWith("scientificFormats-", StringComparison.Ordinal))
        {
            Put(values, $"{digits}/scientific", value!["standard"]);
        }
        else if (key.StartsWith("miscPatterns-", StringComparison.Ordinal))
        {
            Put(values, $"{digits}/range", value!["range"]);
        }
        else if (key.StartsWith("currencyFormats-", StringComparison.Ordinal))
        {
            foreach (var kind in (ReadOnlySpan<string>)["standard", "accounting"])
            {
                Put(values, $"{digits}/{kind}", value![kind]);
                Put(values, $"{digits}/{kind}-letters", value[$"{kind}-alphaNextToNumber"]);
            }

            PutCompact(values, $"{digits}/money", value!["short"]?["standard"]);
            foreach (var (name, pattern) in value.AsObject().Where(p => p.Key.StartsWith("unitPattern-count-", StringComparison.Ordinal)))
            {
                Put(values, $"{digits}/named/{CountOf(name)}", pattern);
            }
        }
    }

    return values;
}

// "1000-count-one" is "3/one": how many digits there are after the first.
static void PutCompact(Dictionary<string, string> values, string key, JsonNode? patterns)
{
    foreach (var (name, pattern) in patterns?.AsObject() ?? [])
    {
        Put(values, $"{key}/{name.IndexOf('-') - 1}/{CountOf(name).Replace("-alt-alphaNextToNumber", "-letters")}", pattern);
    }
}

// Currencies: "SEK" is the symbol, "SEK/narrow" the short one, "SEK/" the name, and "SEK/one" the name after a number.
Dictionary<string, string> ReadCurrencies(string locale)
{
    var values = new Dictionary<string, string>();
    foreach (var (code, currency) in Read("numbers-full", $"main/{locale}/currencies.json")["main"]![locale]!["numbers"]!["currencies"]!.AsObject())
    {
        foreach (var (key, value) in currency!.AsObject())
        {
            var name = key switch { "symbol" => code, "symbol-alt-narrow" => $"{code}/narrow", "displayName" => $"{code}/", _ => key.StartsWith("displayName-count-", StringComparison.Ordinal) ? $"{code}/{CountOf(key)}" : null };
            if (name is not null)
            {
                Put(values, name, value);
            }
        }
    }

    return values;
}

// Another calendar than the gregorian: only what is different from the one that it is like.
Dictionary<string, string> ReadCalendar(string locale, string calendar)
{
    var (own, other) = (ReadDates(locale, calendar), ReadDates(locale, calendar switch { "generic" => "gregorian", "dangi" => "chinese", _ => "generic" }));
    // They have no other ways to write a date at a time.
    return own.Keys.Union(other.Keys).Where(k => !k.StartsWith("at/", StringComparison.Ordinal)).ToDictionary(k => k, k => !own.TryGetValue(k, out var value) ? "\0" : other.GetValueOrDefault(k) == value ? "\u0001" : value);
}

// Dates: "m/f/w" is the names of months in dates, when they are long. "a/yMMMd" is how to write a year, a month and a day.
Dictionary<string, string> ReadDates(string locale, string calendar)
{
    var all = Read(calendar is "gregorian" or "generic" ? "dates-full" : $"cal-{calendar}-full", $"main/{locale}/ca-{calendar}.json")["main"]![locale]!["dates"]!["calendars"]![calendar]!;
    var values = new Dictionary<string, string>();
    foreach (var (use, isAlone) in (ReadOnlySpan<(string, bool)>)[("format", false), ("stand-alone", true)])
    {
        foreach (var width in (ReadOnlySpan<string>)["wide", "abbreviated", "narrow"])
        {
            var end = $"{(isAlone ? 's' : 'f')}/{width[0]}";
            values[$"m/{end}"] = Join(all["months"]![use]![width], "months");
            values[$"w/{end}"] = Join(all["days"]![use]![width], "days");
            foreach (var (name, value) in all["dayPeriods"]![use]![width]!.AsObject().Where(p => !p.Key.Contains("-alt")))
            {
                Put(values, $"p/{end}/{name}", value);
            }
        }
    }

    if (all["eras"] is { } eras)
    {
        foreach (var (key, names) in (ReadOnlySpan<(string, string)>)[("w", "eraNames"), ("a", "eraAbbr"), ("n", "eraNarrow")])
        {
            // Most languages have no names of their own for Japanese eras before 1868.
            values[$"e/{key}"] = calendar == "japanese" ? string.Join('|', Enumerable.Range(232, 5).Select(e => eras[names]![$"{e}"])) : Join(eras[names], "eras");
        }
    }

    // The name that a month has in a leap year, such as {0}bis, and the names of 60 years.
    if (all["monthPatterns"] is { } leap)
    {
        Put(values, "leap", leap["numeric"]!["all"]!["leap"]);
        foreach (var width in (ReadOnlySpan<string>)["wide", "abbreviated", "narrow"])
        {
            Put(values, $"leap/f/{width[0]}", leap["format"]![width]!["leap"]);
            Put(values, $"leap/s/{width[0]}", leap["stand-alone"]![width]!["leap"]);
        }

        values["cyclic"] = Join(all["cyclicNameSets"]!["years"]!["format"]!["abbreviated"], "years");
    }

    foreach (var width in (ReadOnlySpan<string>)["full", "long", "medium", "short"])
    {
        // Such as hebr for all numbers, or d=hanidays for days. The roman months of Hawaiian are left out.
        if (all["dateFormats"]![width] is JsonObject numbered && $"{numbered["_numbers"]}" is "hebr" or "hanidec" or "d=hanidays")
        {
            Put(values, $"numbers/{width}", numbered["_numbers"]);
        }

        Put(values, $"date/{width}", all["dateFormats"]![width] is JsonObject date ? date["_value"] : all["dateFormats"]![width]);
        Put(values, $"time/{width}", all["timeFormats"]![width] is JsonObject time ? time["_value"] : all["timeFormats"]![width]);
        Put(values, $"both/{width}", all["dateTimeFormats"]![width]);
        Put(values, $"at/{width}", all["dateTimeFormats-atTime"]!["standard"]![width]);
    }

    // Weeks and quarters can't be asked for.
    static bool IsUsed(string skeleton) => !skeleton.Contains("-alt") && !skeleton.AsSpan().ContainsAny("wWQ");
    foreach (var (skeleton, pattern) in all["dateTimeFormats"]!["availableFormats"]!.AsObject().Where(p => IsUsed(p.Key)))
    {
        Put(values, $"a/{skeleton}", pattern is JsonObject numbered ? numbered["_value"] : pattern);
    }

    foreach (var (name, pattern) in all["dateTimeFormats"]!["appendItems"]!.AsObject())
    {
        Put(values, $"with/{name}", pattern);
    }

    foreach (var (skeleton, patterns) in all["dateTimeFormats"]!["intervalFormats"]!.AsObject().Where(p => IsUsed(p.Key)))
    {
        if (patterns is JsonObject fields)
        {
            foreach (var (field, pattern) in fields.Where(p => !p.Key.Contains("-alt")))
            {
                Put(values, $"i/{skeleton}/{field}", pattern);
            }
        }
        else
        {
            Put(values, "i", patterns);
        }
    }

    return values;
}

// "day/s/+/one" is "in {0} day", "day/s/1" is "tomorrow", "day/s" is "day", and "and/w/end" is how a list ends.
Dictionary<string, string> ReadRelative(string locale)
{
    var values = new Dictionary<string, string>();
    var fields = Read("dates-full", $"main/{locale}/dateFields.json")["main"]![locale]!["dates"]!["fields"]!;
    foreach (var name in (ReadOnlySpan<string>)["era", "year", "quarter", "month", "week", "weekday", "day", "dayperiod", "hour", "minute", "second", "zone"])
    {
        foreach (var (end, width) in (ReadOnlySpan<(string, char)>)[("", 'l'), ("-short", 's'), ("-narrow", 'n')])
        {
            foreach (var (key, value) in fields[name + end]!.AsObject().Where(p => !p.Key.Contains("-alt")))
            {
                if (key == "displayName")
                {
                    Put(values, $"{name}/{width}", value);
                }
                else if (key.StartsWith("relative-type-", StringComparison.Ordinal))
                {
                    Put(values, $"{name}/{width}/{key["relative-type-".Length..]}", value);
                }
                else if (key.StartsWith("relativeTime-type-", StringComparison.Ordinal))
                {
                    foreach (var (count, pattern) in value!.AsObject())
                    {
                        Put(values, $"{name}/{width}/{(key.EndsWith("future", StringComparison.Ordinal) ? '+' : '-')}/{CountOf(count)}", pattern);
                    }
                }
            }
        }
    }

    var lists = Read("misc-full", $"main/{locale}/listPatterns.json")["main"]![locale]!["listPatterns"]!;
    foreach (var (type, name) in (ReadOnlySpan<(string, string)>)[("standard", "and"), ("or", "or"), ("unit", "unit")])
    {
        foreach (var (end, width) in (ReadOnlySpan<(string, char)>)[("", 'l'), ("-short", 's'), ("-narrow", 'n')])
        {
            foreach (var (place, pattern) in lists[$"listPattern-type-{type}{end}"]!.AsObject())
            {
                Put(values, $"{name}/{width}/{place}", pattern);
            }
        }
    }

    return values;
}

// Time zones: "Europe_Central/l" is the names of a zone, always, in winter and in summer, and "Europe/Paris" is the name of its city.
Dictionary<string, string> ReadZones(string locale)
{
    var values = new Dictionary<string, string>();
    var all = Read("dates-full", $"main/{locale}/timeZoneNames.json")["main"]![locale]!["dates"]!["timeZoneNames"]!;
    foreach (var (name, key) in (ReadOnlySpan<(string, string)>)[("hourFormat", "hours"), ("gmtFormat", "gmt"), ("regionFormat", "region"), ("fallbackFormat", "both")])
    {
        Put(values, key, all[name]);
    }

    void PutNames(string name, JsonObject zone)
    {
        foreach (var width in (ReadOnlySpan<string>)["long", "short"])
        {
            foreach (var (kind, value) in zone[width]?.AsObject() ?? [])
            {
                // ∅∅∅ says that there is none, though the parent has one.
                Put(values, $"{name}/{width[0]}/{kind[0]}", $"{value}" == "∅∅∅" ? "" : value);
            }
        }
    }

    foreach (var (name, zone) in all["metazone"]?.AsObject() ?? [])
    {
        PutNames(name, zone!.AsObject());
    }

    void PutZones(string name, JsonObject zones)
    {
        foreach (var (part, zone) in zones)
        {
            if (zone is JsonObject { } inner && !inner.ContainsKey("_type") && !inner.ContainsKey("exemplarCity") && !inner.ContainsKey("long") && !inner.ContainsKey("short"))
            {
                PutZones($"{name}{part}/", inner);
            }
            else
            {
                Put(values, name + part, zone!["exemplarCity"]);
                PutNames(name + part, zone.AsObject());
            }
        }
    }

    PutZones("", all["zone"]?.AsObject() ?? []);
    return values;
}

// Units: "kilometer/l/one" is "{0} kilometer", and "per/l" is "{0} per {1}".
Dictionary<string, string> ReadUnits(string locale)
{
    // Those that the standard lets programs ask for, and those that durations need.
    string[] units = ["acre", "bit", "byte", "celsius", "centimeter", "day", "degree", "fahrenheit", "fluid-ounce", "foot", "gallon", "gigabit", "gigabyte", "gram", "hectare", "hour", "inch", "kilobit", "kilobyte",
        "kilogram", "kilometer", "liter", "megabit", "megabyte", "meter", "microsecond", "mile", "mile-scandinavian", "milliliter", "millimeter", "millisecond", "minute", "month", "nanosecond", "ounce", "percent",
        "petabyte", "pound", "second", "stone", "terabit", "terabyte", "week", "yard", "year"];
    string[] pairs = ["kilometer-per-hour", "mile-per-hour", "meter-per-second", "mile-per-gallon", "liter-per-kilometer"];
    var values = new Dictionary<string, string>();
    var all = Read("units-full", $"main/{locale}/units.json")["main"]![locale]!["units"]!.AsObject();
    foreach (var width in (ReadOnlySpan<string>)["long", "short", "narrow"])
    {
        foreach (var (key, unit) in all[width]!.AsObject())
        {
            var name = key[(key.IndexOf('-') + 1)..];
            if (key == "per")
            {
                Put(values, $"per/{width[0]}", unit!["compoundUnitPattern"]);
            }
            else if (units.Contains(name) || pairs.Contains(name))
            {
                foreach (var (part, pattern) in unit!.AsObject().Where(p => p.Key.StartsWith("unitPattern-count-", StringComparison.Ordinal)))
                {
                    Put(values, $"{name}/{width[0]}/{CountOf(part)}", pattern);
                }

                Put(values, $"{name}/{width[0]}/per", unit["perUnitPattern"]);
            }
        }
    }

    foreach (var kind in (ReadOnlySpan<string>)["hm", "hms", "ms"])
    {
        Put(values, $"time/{kind}", all[$"durationUnit-type-{kind}"]?["durationUnitPattern"]);
    }

    return values;
}

// Names: "l/sv" of languages, "r/SE" of countries, "s/Latn" of scripts and "c/gregorian" of calendars. ~ is after the shorter ones.
Dictionary<string, string> ReadNames(string locale)
{
    var values = new Dictionary<string, string>();
    JsonNode Names(string file) => Read("localenames-full", $"main/{locale}/{file}.json")["main"]![locale]!["localeDisplayNames"]!;
    var hasVariants = File.Exists(Path.Combine(folder, "localenames-full", "main", locale, "variants.json"));
    foreach (var (file, kind) in locale == "und" ? [] : new[] { ("languages", 'l'), ("territories", 'r'), ("scripts", 's'), ("variants", 'v') }.Where(f => hasVariants || f.Item1 != "variants"))
    {
        foreach (var (key, value) in Names(file)[file]!.AsObject())
        {
            var end = key.IndexOf("-alt-", StringComparison.Ordinal);
            if ((end < 0 || key.EndsWith("-alt-short", StringComparison.Ordinal)) && !key.Contains("-menu"))
            {
                Put(values, $"{kind}/{(end < 0 ? key : key[..end] + '~')}", value);
            }
        }
    }

    var names = Names("localeDisplayNames");
    Put(values, "with", names["localeDisplayPattern"]!["localePattern"]);
    Put(values, "and", names["localeDisplayPattern"]!["localeSeparator"]);
    foreach (var (name, value) in names["types"]?["calendar"]?.AsObject() ?? [])
    {
        Put(values, $"c/{name}", value);
    }

    return values;
}

// What isn't about one locale.
string WriteShared()
{
    var values = new Dictionary<string, string>();
    values["locales"] = string.Join(' ', locales.Concat(Read("core", "defaultContent.json")["defaultContent"]!.AsArray().Select(l => $"{l}").Where(l => languages.Contains(LanguageOf(l)))).Where(l => l != "und").Order(StringComparer.Ordinal));
    foreach (var (locale, parent) in parents.Where(p => languages.Contains(LanguageOf(p.Key))))
    {
        values[$"parent/{locale}"] = parent;
    }

    foreach (var (locale, full) in Supplemental("likelySubtags")["likelySubtags"]!.AsObject())
    {
        Put(values, $"likely/{locale}", full);
    }

    foreach (var (kind, name) in (ReadOnlySpan<(string, string)>)[("languageAlias", "language"), ("scriptAlias", "script"), ("territoryAlias", "region"), ("variantAlias", "variant"), ("subdivisionAlias", "subdivision")])
    {
        foreach (var (old, alias) in Supplemental("aliases")["metadata"]!["alias"]![kind]!.AsObject())
        {
            Put(values, $"{name}/{old}", alias!["_replacement"]);
        }
    }

    // Which form of a word that is right for a number, such as "one: i = 1 and v = 0".
    foreach (var (file, type, key) in (ReadOnlySpan<(string, string, string)>)[("plurals", "cardinal", "count"), ("ordinals", "ordinal", "order")])
    {
        foreach (var (language, rules) in Supplemental(file)[$"plurals-type-{type}"]!.AsObject().Where(p => languages.Contains(LanguageOf(p.Key))))
        {
            values[$"{key}/{language}"] = string.Join(';', rules!.AsObject().Where(r => !r.Key.EndsWith("-other", StringComparison.Ordinal)).Select(r => $"{CountOf(r.Key)}: {$"{r.Value}".Split('@')[0].Trim()}"));
        }
    }

    foreach (var (language, ranges) in Supplemental("pluralRanges")["plurals"]!.AsObject().Where(p => languages.Contains(LanguageOf(p.Key))))
    {
        values[$"range/{language}"] = string.Join(';', ranges!.AsObject().Select(r => $"{Regex.Replace(r.Key, "pluralRange-start-(.*)-end-(.*)", "$1-$2")}={r.Value}"));
    }

    foreach (var (currency, fractions) in Supplemental("currencyData")["currencyData"]!["fractions"]!.AsObject().Where(f => $"{f.Value!["_digits"]}" != "2"))
    {
        Put(values, $"money/{currency}", fractions!["_digits"]);
    }

    foreach (var (name, digits) in Supplemental("numberingSystems")["numberingSystems"]!.AsObject().Where(n => $"{n.Value!["_type"]}" == "numeric"))
    {
        Put(values, $"digits/{name}", digits!["_digits"]);
    }

    foreach (var (region, hours) in Supplemental("timeData")["timeData"]!.AsObject())
    {
        Put(values, $"hours/{region.Replace('_', '-')}", $"{hours!["_preferred"]} {hours["_allowed"]}");
    }

    foreach (var (name, days) in Supplemental("weekData")["weekData"]!.AsObject().Where(p => p.Key is "minDays" or "firstDay" or "weekendStart" or "weekendEnd"))
    {
        foreach (var (region, value) in days!.AsObject().Where(p => !p.Key.Contains("-alt")))
        {
            Put(values, $"{name}/{region}", value);
        }
    }

    foreach (var (region, calendars) in Supplemental("calendarPreferenceData")["calendarPreferenceData"]!.AsObject())
    {
        values[$"calendars/{region}"] = calendars is JsonArray list ? string.Join(' ', list) : $"{calendars}";
    }

    foreach (var (language, periods) in Supplemental("dayPeriods")["dayPeriodRuleSet"]!.AsObject().Where(p => languages.Contains(LanguageOf(p.Key))))
    {
        values[$"day/{language}"] = string.Join(';', periods!.AsObject().Select(p => $"{p.Key}={(p.Value!["_at"] is { } at ? $"{at}" : $"{p.Value["_from"]}-{p.Value["_before"]}")}"));
    }

    void PutZones(string name, JsonObject zones)
    {
        foreach (var (part, zone) in zones)
        {
            if (zone is JsonObject inner)
            {
                PutZones($"{name}{part}/", inner);
            }
            else
            {
                values[$"zone/{name}{part}"] = string.Join(';', zone!.AsArray().Select(z => z!["usesMetazone"]!).Select(z => $"{z["_mzone"]},{z["_from"]},{z["_to"]}"));
            }
        }
    }

    PutZones("", Supplemental("metaZones")["metaZones"]!["metazoneInfo"]!["timezone"]!.AsObject());
    foreach (var (code, zone) in Read("bcp47", "bcp47/timezone.json")["keyword"]!["u"]!["tz"]!.AsObject().Where(z => z.Value is JsonObject { } o && !o.ContainsKey("_deprecated") && o.ContainsKey("_alias")))
    {
        // The first is the name that CLDR has, and another can be the one that is used now.
        var names = $"{zone!["_alias"]}".Split(' ');
        values[$"names/{names[0]}"] = $"{string.Join(' ', names[1..])}{(zone["_iana"] is { } now ? $"={now}" : "")}";

        // The code begins with the country, as in sesto for Stockholm.
        if (($"{zone["_region"]}" is { Length: > 0 } region ? region : code.Length == 5 && !names[0].StartsWith("Etc/", StringComparison.Ordinal) ? code[..2].ToUpperInvariant() : null) is { } where)
        {
            values[$"where/{names[0]}"] = where;
        }
    }

    foreach (var (region, zone) in Supplemental("primaryZones")["primaryZones"]!.AsObject())
    {
        Put(values, $"primary/{region}", zone);
    }

    // Other names of what can be after a locale, such as "u-ks/primary" for level1.
    foreach (var file in Directory.EnumerateFiles(Path.Combine(folder, "bcp47", "bcp47"), "*.json").Order(StringComparer.Ordinal))
    {
        foreach (var (extension, keys) in Read("bcp47", $"bcp47/{Path.GetFileName(file)}")["keyword"]!.AsObject())
        {
            foreach (var (key, types) in keys!.AsObject().Where(k => k.Value is JsonObject))
            {
                foreach (var (type, about) in types!.AsObject().Where(t => t.Value is JsonObject))
                {
                    Put(values, $"{extension}-{key}/{type}", about!["_preferred"]);
                    foreach (var alias in about["_preferred"] is not null ? [] : $"{about["_alias"]}".ToLowerInvariant().Split(' ').Where(a => Regex.IsMatch(a, "^[a-z0-9]{3,8}(-[a-z0-9]{3,8})*$")))
                    {
                        values[$"{extension}-{key}/{alias}"] = type;
                    }
                }
            }
        }
    }

    foreach (var (name, answer) in (ReadOnlySpan<(string, string)>)[("leftwards", "YES"), ("rightwards", "NO")])
    {
        values[name] = string.Join(' ', Read("core", "scriptMetadata.json")["scriptMetadata"]!.AsObject().Where(s => $"{s.Value!["rtl"]}" == answer).Select(s => s.Key));
    }

    return "@*\n" + string.Concat(values.Select(v => $"{v.Key}\t{v.Value}\n"));
}
