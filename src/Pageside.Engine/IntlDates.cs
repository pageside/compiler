namespace Pageside.Engine;

public sealed partial class Realm
{
    private void AddDateTimeFormat(JsObject intl)
    {
        var p = new JsObject(ObjectPrototype);
        IntlConstructor(intl, "DateTimeFormat", 0, p, (proto, a) => MakeDateTimeFormat(proto, a[0], a[1], "any", "date"), isCalled: true);
        BoundMethod(p, "DateTimeFormat", "format", 1, (intl, a) => ((DateWriter)intl.Writer).WriteText(MomentFrom(a[0])));
        Method(p, "formatToParts", 1, (self, a) => PartsOf(((DateWriter)This(self, "DateTimeFormat", "formatToParts").Writer).Write(MomentFrom(a[0]))));
        T Range<T>(object? self, Args a, string method, Func<DateWriter, double, double, T> write)
        {
            var writer = (DateWriter)This(self, "DateTimeFormat", method).Writer;
            return a[0] is null || a[1] is null ? throw Runtime.TypeError("startDate or endDate cannot be undefined") : write(writer, Valid(Runtime.ToNumber(a[0])), Valid(Runtime.ToNumber(a[1])));
        }

        Method(p, "formatRange", 2, (self, a) => Range(self, a, "formatRange", (w, from, to) => w.WriteRangeText(from, to)));
        Method(p, "formatRangeToParts", 2, (self, a) => PartsOf(Range(self, a, "formatRangeToParts", (w, from, to) => w.WriteRange(from, to))));
    }

    private static double Valid(double time) => Clip(time) is var clipped && double.IsNaN(clipped) ? throw Runtime.RangeError("Invalid time value") : clipped;

    private static double MomentFrom(object? date) => Valid(date is null ? Math.Floor((DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds) : Runtime.ToNumber(date));

    private static readonly string[] s_styles = ["full", "long", "medium", "short"];

    // The parts of a date, in the order that they are asked for, with the letters that patterns have for them.
    private static readonly (string Name, (string Value, string Letters)[] Values)[] s_fields =
    [
        ("weekday", [("narrow", "EEEEE"), ("short", "EEE"), ("long", "EEEE")]), ("era", [("narrow", "GGGGG"), ("short", "GGG"), ("long", "GGGG")]), ("year", [("2-digit", "yy"), ("numeric", "y")]),
        ("month", [("2-digit", "MM"), ("numeric", "M"), ("narrow", "MMMMM"), ("short", "MMM"), ("long", "MMMM")]), ("day", [("2-digit", "dd"), ("numeric", "d")]),
        ("dayPeriod", [("narrow", "BBBBB"), ("short", "B"), ("long", "BBBB")]), ("hour", [("2-digit", "jj"), ("numeric", "j")]), ("minute", [("2-digit", "mm"), ("numeric", "m")]), ("second", [("2-digit", "ss"), ("numeric", "s")]),
        ("fractionalSecondDigits", []), ("timeZoneName", [("short", "z"), ("long", "zzzz"), ("shortOffset", "O"), ("longOffset", "OOOO"), ("shortGeneric", "v"), ("longGeneric", "vvvv")]),
    ];

    /// <summary>What Intl.DateTimeFormat makes. A method such as toLocaleTimeString needs a time, and uses all of it when nothing else is said.</summary>
    private static JsIntl MakeDateTimeFormat(JsObject? proto, object? locales, object? given, string required, string defaults)
    {
        var requested = LocalesOf(locales);
        var o = given is null ? null : Runtime.ToObject(given);
        Matcher(o);
        var (calendar, digits) = (TypeOption(o, "calendar"), TypeOption(o, "numberingSystem"));
        var hour12 = Truth(o, "hour12");
        var hourCycle = Choice(o, "hourCycle", ["h11", "h12", "h23", "h24"]);
        var (locale, texts, found) = Resolve(requested, [("ca", calendar, (_, c) => Calendar.FindForText(c) is not null), ("hc", hour12 is null ? hourCycle : null, (_, c) => HourCycles.Of(HourCycles.LetterOf(c)) == c), ("nu", digits, HasDigits)]);
        locale = hour12 is null ? locale : string.Concat(LocaleId.Parse(locale) is var id && id!.Keywords.Remove("hc") && id.Keywords.Count + id.Attributes.Count == 0 ? id.Base : id!.ToString());
        digits = DigitsFor(texts, found);
        var zone = o?.Get("timeZone") is { } name ? TimeZone.Find(Runtime.ToStr(name)) ?? throw Runtime.RangeError($"Invalid time zone specified: {Runtime.ToStr(name)}") : TimeZone.Local;

        var region = Locales.RegionOf(locale);
        var counted = found.TryGetValue("ca", out var ca) ? Calendar.FindForText(ca)! : Calendar.UsualIn(region);
        var patterns = DatePatterns.Of(texts, counted);
        var usual = HourCycles.Usual(texts, region);
        var cycle = hour12 is { } isTwelve ? isTwelve ? usual is "h11" or "h12" ? usual : LocaleId.Parse(locale)!.Region == "JP" ? "h11" : "h12" : "h23" : found.GetValueOrDefault("hc") ?? usual;
        var (skeleton, has) = ("", new HashSet<string>());
        foreach (var (field, values) in s_fields)
        {
            if (field == "fractionalSecondDigits")
            {
                if (Number(o?.Get(field), field, 1, 3) is { } count)
                {
                    skeleton += new string('S', count);
                    has.Add(field);
                }

                continue;
            }

            if (Choice(o, field, values.Select(v => v.Value).ToArray()) is { } value)
            {
                skeleton += System.Array.Find(values, v => v.Value == value).Letters.Replace('j', HourCycles.LetterOf(cycle));
                has.Add(field);
            }
        }

        Choice(o, "formatMatcher", ["basic", "best fit"]);
        var (dateStyle, timeStyle) = (Choice(o, "dateStyle", s_styles), Choice(o, "timeStyle", s_styles));
        string pattern;
        if (dateStyle is not null || timeStyle is not null)
        {
            if (has.Count > 0)
            {
                throw Runtime.TypeError($"Can't set option {s_fields.First(f => has.Contains(f.Name)).Name} when {(dateStyle is null ? "timeStyle" : "dateStyle")} is used");
            }

            if (required == "date" && timeStyle is not null || required == "time" && dateStyle is not null)
            {
                throw Runtime.TypeError($"Invalid option : {(required == "date" ? "timeStyle" : "dateStyle")}");
            }

            pattern = StylePattern(patterns, dateStyle, timeStyle, cycle);
        }
        else
        {
            var needsDefaults = !(required is "date" or "any" && has.Overlaps(["weekday", "year", "month", "day"]) || required is "time" or "any" && has.Overlaps(["dayPeriod", "hour", "minute", "second", "fractionalSecondDigits"]));
            skeleton += needsDefaults && (defaults is "date" or "all") ? "yMd" : "";
            skeleton += needsDefaults && (defaults is "time" or "all") ? $"{HourCycles.LetterOf(cycle)}ms" : "";
            pattern = WithCycle(patterns.Find(skeleton), cycle);
        }

        List<(string, object?)> resolved = [("locale", locale), ("calendar", counted.Name), ("numberingSystem", digits), ("timeZone", zone.Name)];
        var fields = DatePatterns.Split(pattern).Where(f => f.Letter != '\0').DistinctBy(f => DatePatterns.FieldOf(f.Letter)).ToDictionary(f => DatePatterns.FieldOf(f.Letter), f => f.Text);
        if (fields.TryGetValue(DatePatterns.Hour, out var hour))
        {
            cycle = HourCycles.Of(hour[0])!;
            resolved.AddRange([("hourCycle", cycle), ("hour12", Runtime.Box(cycle is "h11" or "h12"))]);
        }

        if (dateStyle is null && timeStyle is null)
        {
            foreach (var (field, letters) in s_fields.Select((f, i) => (f, fields.GetValueOrDefault(s_places[i]))))
            {
                if (letters is null || field.Name == "dayPeriod" && letters[0] is not 'B' || letters == "G")
                {
                    continue;
                }

                var same = letters[0] switch { 'L' => letters.Replace('L', 'M'), 'c' => letters.Replace('c', 'E'), 'H' or 'h' or 'k' or 'K' => new('j', letters.Length), _ => letters };
                resolved.Add((field.Name, field.Values.Length == 0 ? Runtime.Box(letters.Length) : field.Values.FirstOrDefault(v => v.Letters == same).Value ?? "short"));
            }
        }

        if (dateStyle is not null)
        {
            resolved.Add(("dateStyle", dateStyle));
        }

        if (timeStyle is not null)
        {
            resolved.Add(("timeStyle", timeStyle));
        }

        return new(proto, "DateTimeFormat", Writer((texts.Locale, counted, digits, zone, pattern), () => new DateWriter(texts, counted, digits, zone, pattern))) { Resolved = resolved };
    }

    private static readonly int[] s_places = [DatePatterns.Weekday, DatePatterns.Era, DatePatterns.Year, DatePatterns.Month, DatePatterns.Day, DatePatterns.Period, DatePatterns.Hour, DatePatterns.Minute, DatePatterns.Second, DatePatterns.Fraction, DatePatterns.Zone];

    private static string StylePattern(DatePatterns patterns, string? dateStyle, string? timeStyle, string cycle)
    {
        var date = dateStyle is null ? null : patterns.Text($"date/{dateStyle}")!;
        if (timeStyle is null)
        {
            return date!;
        }

        var time = patterns.Text($"time/{timeStyle}")!;
        var pattern = date is null ? time : patterns.Join(dateStyle!, date, time);
        var fields = DatePatterns.Split(pattern).Where(f => f.Letter is not ('\0' or 'a' or 'b' or 'B')).ToList();
        var hour = fields.Find(f => DatePatterns.FieldOf(f.Letter) == DatePatterns.Hour).Letter;

        // Swedish has no pattern for 12 hours that goes with a style, so another one is found.
        return HourCycles.Of(hour) == cycle ? pattern
            : WithCycle(patterns.Find(string.Concat(fields.Select(f => f.Letter == hour ? new(HourCycles.LetterOf(cycle), f.Text.Length) : f.Text))), cycle);
    }

    private static string WithCycle(string pattern, string cycle) => DatePatterns.Map(pattern, (letter, text) => HourCycles.Of(letter) is null ? text : new(HourCycles.LetterOf(cycle), text.Length));
}
