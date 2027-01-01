namespace Pageside.Engine;

/// <summary>What a date from Temporal has: a whole date, only a month, a time and so on.</summary>
internal enum DateForm { Date, YearMonth, MonthDay, Time, DateTime, Instant }

public sealed partial class Realm
{
    private void AddDateTimeFormat(JsObject intl)
    {
        var p = new JsObject(ObjectPrototype);
        IntlConstructor(intl, "DateTimeFormat", 0, p, (proto, a) => MakeDateTimeFormat(proto, a[0], a[1], "any", "date"), isCalled: true);
        BoundMethod(p, "DateTimeFormat", "format", 1, (intl, a) => Ready(intl, a[0]) is var (writer, time) ? writer.WriteText(time) : null);
        Method(p, "formatToParts", 1, (self, a) => Ready(This(self, "DateTimeFormat", "formatToParts"), a[0]) is var (writer, time) ? PartsOf(writer.Write(time)) : null);
        T Range<T>(object? self, Args a, string method, Func<DateWriter, double, double, T> write)
        {
            var intl = This(self, "DateTimeFormat", method);
            if (a[0] is null || a[1] is null)
            {
                throw Runtime.TypeError("startDate or endDate cannot be undefined");
            }

            var (from, to) = (Dated(a[0]), Dated(a[1]));
            return from.GetType() == to.GetType() ? Ready(intl, from) is var (writer, start) ? write(writer, start, Ready(intl, to).Time) : default! : throw Runtime.TypeError("The start and the end have to be of the same type");
        }

        Method(p, "formatRange", 2, (self, a) => Range(self, a, "formatRange", (w, from, to) => w.WriteRangeText(from, to)));
        Method(p, "formatRangeToParts", 2, (self, a) => PartsOf(Range(self, a, "formatRangeToParts", (w, from, to) => w.WriteRange(from, to))));
    }

    private static double Valid(double time) => Clip(time) is var clipped && double.IsNaN(clipped) ? throw Runtime.RangeError("Invalid time value") : clipped;

    /// <summary>A date from Temporal, or else a number.</summary>
    private static object Dated(object? date) => date is JsTemporal and not JsDuration ? date : Runtime.ToNumber(date);

    /// <summary>What writes a date, and when it is. For a date that isn't in a zone it is when it would be that in UTC.</summary>
    private static (DateWriter Writer, double Time) Ready(JsIntl intl, object? given)
    {
        var date = given is null ? Math.Floor((DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds) : Dated(given);
        if (date is not JsTemporal temporal)
        {
            return ((DateWriter)intl.Writer, Valid((double)date));
        }

        const double Day = 86_400_000;
        var (form, time) = temporal switch
        {
            JsPlainDate d => (DateForm.Date, (d.Day + 0.5) * Day),
            JsPlainYearMonth d => (DateForm.YearMonth, (d.Day + 0.5) * Day),
            JsPlainMonthDay d => (DateForm.MonthDay, (d.Day + 0.5) * Day),
            JsPlainTime t => (DateForm.Time, Math.Floor(t.Time / 1e6)),
            JsPlainDateTime d => (DateForm.DateTime, (double)Clock.Floor(d.Local, 1_000_000)),
            JsInstant i => (DateForm.Instant, (double)Clock.Floor(i.Time, 1_000_000)),
            _ => throw Runtime.TypeError("Use toLocaleString to write a Temporal.ZonedDateTime, which has a time zone of its own"),
        };
        var writer = intl.Forms!(form) ?? throw Runtime.TypeError($"There is nothing in a Temporal.{temporal.GetType().Name[2..]} that is asked for");
        return temporal.Calendar is not { } own || own == writer.Calendar || own == Calendar.Iso && form is DateForm.Date or DateForm.DateTime ? (writer, time)
            : throw Runtime.RangeError($"A date in the calendar {own.Name} can't be written in the calendar {writer.Calendar.Name}");
    }

    private static string WriteDate(JsTemporal date, object? locales, object? options, string required, string defaults) =>
        Ready(MakeDateTimeFormat(null, locales, options, required, defaults), date) is var (writer, time) ? writer.WriteText(time) : "";

    private static string WriteDate(JsZonedDateTime date, object? locales, object? options)
    {
        var made = MakeDateTimeFormat(null, locales, options, "any", "all", date.Zone);
        var writer = made.Forms!(DateForm.Instant)!;
        return date.Calendar == Calendar.Iso || date.Calendar == writer.Calendar ? writer.WriteText((double)Clock.Floor(date.Time, 1_000_000))
            : throw Runtime.RangeError($"A date in the calendar {date.Calendar.Name} can't be written in the calendar {writer.Calendar.Name}");
    }

    private static readonly string[] s_partsOfDate = ["weekday", "year", "month", "day"], s_partsOfTime = ["dayPeriod", "hour", "minute", "second", "fractionalSecondDigits"];

    private static string[] FieldsOf(DateForm form) => form switch { DateForm.Date => s_partsOfDate, DateForm.YearMonth => ["year", "month"], DateForm.MonthDay => ["month", "day"], DateForm.Time => s_partsOfTime, _ => [.. s_partsOfDate, .. s_partsOfTime] };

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
    private static JsIntl MakeDateTimeFormat(JsObject? proto, object? locales, object? given, string required, string defaults, TimeZone? own = null)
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
        var zone = o?.Get("timeZone") is not { } name ? own ?? TimeZone.Local : own is not null ? throw Runtime.TypeError("The date has a time zone of its own")
            : TimeZone.Find(Runtime.ToStr(name)) ?? throw Runtime.RangeError($"Invalid time zone specified: {Runtime.ToStr(name)}");

        var region = Locales.RegionOf(locale);
        var counted = found.TryGetValue("ca", out var ca) ? Calendar.FindForText(ca)! : Calendar.UsualIn(region);
        var patterns = DatePatterns.Of(texts, counted);
        var usual = HourCycles.Usual(texts, region);
        var cycle = hour12 is { } isTwelve ? isTwelve ? usual is "h11" or "h12" ? usual : LocaleId.Parse(locale)!.Region == "JP" ? "h11" : "h12" : "h23" : found.GetValueOrDefault("hc") ?? usual;
        var (skeleton, has) = ("", new Dictionary<string, string>());
        foreach (var (field, values) in s_fields)
        {
            if (field == "fractionalSecondDigits")
            {
                if (Number(o?.Get(field), field, 1, 3) is { } count)
                {
                    has[field] = new string('S', count);
                }

                continue;
            }

            if (Choice(o, field, values.Select(v => v.Value).ToArray()) is { } value)
            {
                has[field] = System.Array.Find(values, v => v.Value == value).Letters.Replace('j', HourCycles.LetterOf(cycle));
            }
        }

        Choice(o, "formatMatcher", ["basic", "best fit"]);
        var (dateStyle, timeStyle) = (Choice(o, "dateStyle", s_styles), Choice(o, "timeStyle", s_styles));
        string pattern;
        if (dateStyle is not null || timeStyle is not null)
        {
            if (has.Count > 0)
            {
                throw Runtime.TypeError($"Can't set option {s_fields.First(f => has.ContainsKey(f.Name)).Name} when {(dateStyle is null ? "timeStyle" : "dateStyle")} is used");
            }

            if (required == "date" && timeStyle is not null || required == "time" && dateStyle is not null)
            {
                throw Runtime.TypeError($"Invalid option : {(required == "date" ? "timeStyle" : "dateStyle")}");
            }

            pattern = StylePattern(patterns, dateStyle, timeStyle, cycle);
        }
        else
        {
            var needsDefaults = !(required is "date" or "any" && s_partsOfDate.Any(has.ContainsKey) || required is "time" or "any" && s_partsOfTime.Any(has.ContainsKey));
            skeleton = string.Concat(has.Values);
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

                var same = letters[0] switch { 'L' => letters.Replace('L', 'M'), 'c' => letters.Replace('c', 'E'), 'r' or 'U' => "y", 'H' or 'h' or 'k' or 'K' => new('j', letters.Length), _ => letters };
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

        var numbers = dateStyle is null ? null : patterns.Text($"numbers/{dateStyle}");
        DateWriter Write(string pattern, TimeZone zone) => Writer((texts.Locale, counted, digits, zone, pattern, numbers), () => new DateWriter(texts, counted, digits, zone, pattern, numbers));
        return new(proto, "DateTimeFormat", Write(pattern, zone)) { Resolved = resolved, Forms = form => PatternOf(form) is { } found ? Write(found, form == DateForm.Instant ? zone : TimeZone.Find("UTC")!) : null };

        // The pattern for a date from Temporal, or null when it has nothing of what is asked for.
        string? PatternOf(DateForm form)
        {
            var (fields, hasEra, letter) = (FieldsOf(form), form is DateForm.Date or DateForm.YearMonth or DateForm.DateTime, HourCycles.LetterOf(cycle));
            if (dateStyle is not null || timeStyle is not null)
            {
                if (form == DateForm.Instant || (form == DateForm.Time ? timeStyle : form == DateForm.DateTime ? "" : dateStyle) is null)
                {
                    return form == DateForm.Instant ? pattern : null;
                }

                var all = DatePatterns.Split(pattern).Where(f => f.Letter != '\0').ToList();
                var kept = all.FindAll(f => s_fields[System.Array.IndexOf(s_places, DatePatterns.FieldOf(f.Letter))].Name is var name && (hasEra && name == "era" || fields.Contains(name)));
                return kept.Count == all.Count ? pattern : WithCycle(patterns.Find(string.Concat(kept.Select(f => f.Text))), cycle);
            }

            var wanted = string.Concat(fields.Select(has.GetValueOrDefault));
            var isEmpty = wanted == "";
            if (isEmpty)
            {
                if (form != DateForm.Instant && has.Keys.Any(k => k is not ("era" or "timeZoneName")))
                {
                    return null;
                }

                wanted = form switch { DateForm.Date => "yMd", DateForm.YearMonth => "yM", DateForm.MonthDay => "Md", DateForm.Time => $"{letter}ms", _ => $"yMd{letter}ms" };
            }

            wanted += hasEra || form == DateForm.Instant ? has.GetValueOrDefault("era") : "";
            wanted += form == DateForm.Instant ? has.GetValueOrDefault("timeZoneName") ?? (isEmpty && own is not null ? "z" : "") : "";
            return WithCycle(patterns.Find(wanted), cycle);
        }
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
