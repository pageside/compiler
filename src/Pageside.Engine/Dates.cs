using System.Globalization;

namespace Pageside.Engine;

public sealed partial class Realm
{
    private static readonly string[] s_days = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
    private static readonly string[] s_months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    private static double DaysFrom(double year, double month)
    {
        if (month is >= 0 and < 12 && Math.Abs(year) < 1e6)
        {
            return DaysFrom((int)year, (int)month);
        }

        year += Math.Floor(month / 12);
        month = (month % 12 + 12) % 12;
        // From 1 March, so that the leap day comes last.
        var y = month < 2 ? year - 1 : year;
        var era = Math.Floor(y / 400);
        var yearOfEra = y - era * 400;
        var dayOfYear = Math.Floor((153 * (month + (month > 1 ? -2 : 10)) + 2) / 5);
        return era * 146097 + yearOfEra * 365 + Math.Floor(yearOfEra / 4) - Math.Floor(yearOfEra / 100) + dayOfYear - 719468;
    }

    private static int DaysFrom(int year, int month)
    {
        var y = month < 2 ? year - 1 : year;
        var era = FloorOf(y, 400);
        var yearOfEra = y - era * 400;
        return era * 146097 + yearOfEra * 365 + yearOfEra / 4 - yearOfEra / 100 + (153 * (month + (month > 1 ? -2 : 10)) + 2) / 5 - 719468;
    }

    /// <summary>How many days a day in the gregorian calendar is after 1 January 1970. Months begin with 1.</summary>
    internal static int DayOf(int year, int month, int day) => DaysFrom(year, month - 1) + day - 1;

    /// <summary>The day in the gregorian calendar that is some days after 1 January 1970. Months begin with 1.</summary>
    internal static (int Year, int Month, int Day) DateOf(int days)
    {
        var z = days + 719468;
        var era = FloorOf(z, 146097);
        var dayOfEra = z - era * 146097;
        var yearOfEra = (dayOfEra - dayOfEra / 1460 + dayOfEra / 36524 - dayOfEra / 146096) / 365;
        var dayOfYear = dayOfEra - (365 * yearOfEra + yearOfEra / 4 - yearOfEra / 100);
        var m = (5 * dayOfYear + 2) / 153;
        var month = m < 10 ? m + 3 : m - 9;
        return (yearOfEra + era * 400 + (month < 3 ? 1 : 0), month, dayOfYear - (153 * m + 2) / 5 + 1);
    }

    private static int FloorOf(int a, int b) => (a < 0 ? a - b + 1 : a) / b;

    private static double TimeOf(ReadOnlySpan<double> parts)
    {
        foreach (var part in parts)
        {
            if (!double.IsFinite(part))
            {
                return double.NaN;
            }
        }

        return (DaysFrom(Math.Truncate(parts[0]), Math.Truncate(parts[1])) + Math.Truncate(parts[2]) - 1) * 86400000
            + (Math.Truncate(parts[3]) * 3600000 + Math.Truncate(parts[4]) * 60000 + Math.Truncate(parts[5]) * 1000 + Math.Truncate(parts[6]));
    }

    // Year, month, day, hour, minute, second, millisecond and day of the week
    internal static double[] PartsOf(double time)
    {
        if (double.IsNaN(time))
        {
            return [.. Enumerable.Repeat(double.NaN, 8)];
        }

        var parts = new double[8];
        PartsOf(time, parts);
        return parts;
    }

    private static void PartsOf(double time, Span<double> parts)
    {
        const int Day = 86400000;
        var all = (long)time;
        var days = (int)((all < 0 ? all - Day + 1 : all) / Day);
        var rest = (int)(all - (long)days * Day);
        var (year, month, date) = DateOf(days);
        (parts[0], parts[1], parts[2]) = (year, month - 1, date);
        (parts[3], parts[4], parts[5], parts[6]) = (rest / 3600000, rest / 60000 % 60, rest / 1000 % 60, rest % 1000);
        parts[7] = ((days + 4) % 7 + 7) % 7;
    }

    private static double PartOf(double time, int part)
    {
        if (double.IsNaN(time))
        {
            return time;
        }

        Span<double> parts = stackalloc double[8];
        PartsOf(time, parts);
        return parts[part];
    }

    private static double Offset(double utc) => double.IsNaN(utc) || Math.Abs(utc) > 6e13 ? 0
        : TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds((long)utc)).TotalMilliseconds;

    private static double ToLocal(double utc) => utc + Offset(utc);

    private static double ToUtc(double local)
    {
        var guess = local - Offset(local);
        return local - Offset(guess);
    }

    private static double Clip(double time) => Math.Abs(time) <= 8.64e15 ? Math.Truncate(time) + 0 : double.NaN;

    // Reading dates

    internal static double ParseDate(string text)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text,
            @"^([+-]\d{6}|\d{4})(?:-(\d\d)(?:-(\d\d))?)?(?:[T ](\d\d):(\d\d)(?::(\d\d)(?:[.,](\d{1,9}))?)?(Z|[+-]\d\d:?\d\d)?)?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            return Clip(ParseOldDate(text));
        }

        double Part(int group, double missing) => match.Groups[group].Success ? double.Parse(match.Groups[group].ValueSpan, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : missing;
        var milliseconds = match.Groups[7].Success ? Math.Floor(double.Parse($"0.{match.Groups[7].Value}", CultureInfo.InvariantCulture) * 1000 + 1e-6) : 0;
        var (year, month, day, hour) = (Part(1, 0), Part(2, 1), Part(3, 1), Part(4, 0));
        if (month is < 1 or > 12 || day < 1 || day > DaysFrom(year, month) - DaysFrom(year, month - 1) || hour > 24 || Part(5, 0) > 59 || Part(6, 0) > 59
            || hour == 24 && Part(5, 0) + Part(6, 0) + milliseconds > 0 || match.Groups[1].ValueSpan is "-000000")
        {
            return double.NaN;
        }

        var time = TimeOf([year, month - 1, day, hour, Part(5, 0), Part(6, 0), milliseconds]);
        var zone = match.Groups[8].Value;
        // A day alone is in UTC, but a day with a time is local.
        return Clip(!match.Groups[4].Success || zone == "Z" ? time
            : zone.Length == 0 ? ToUtc(time)
            : time - (zone[0] == '-' ? -1 : 1) * (int.Parse(zone.AsSpan(1, 2), CultureInfo.InvariantCulture) * 60 + int.Parse(zone.AsSpan(zone.Length - 2), CultureInfo.InvariantCulture)) * 60000);
    }

    /// <summary>Dates as they were written before the standard said how, such as those from toString: words and numbers in almost any order.</summary>
    private static double ParseOldDate(string text)
    {
        var parts = new double[] { double.NaN, double.NaN, double.NaN, 0, 0, 0, 0 };
        var numbers = new List<double>();
        double? zone = null;
        var (hasTime, isAfternoon, isMorning) = (false, false, false);
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (c == '(')
            {
                // What is in parentheses is only for people.
                var end = text.IndexOf(')', i);
                i = end < 0 ? text.Length : end + 1;
            }
            else if (char.IsAsciiDigit(c))
            {
                var from = i;
                var number = Digits(ref i);
                if (i < text.Length && text[i] == ':' && !hasTime)
                {
                    hasTime = true;
                    parts[3] = number;
                    for (var part = 4; part < 6 && i < text.Length && text[i] == ':'; part++)
                    {
                        i++;
                        parts[part] = Digits(ref i);
                    }

                    if (i < text.Length && text[i] == '.')
                    {
                        i++;
                        from = i;
                        var fraction = Digits(ref i);
                        parts[6] = Math.Floor(fraction * Math.Pow(10, 3 - (i - from)));
                    }
                }
                else
                {
                    numbers.Add(i - from >= 3 ? number + 1e6 : number);
                }
            }
            else if (c is '+' or '-' && (hasTime || zone is not null) && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1]))
            {
                var from = ++i;
                var number = Digits(ref i);
                var minutes = i - from > 2 ? Math.Floor(number / 100) * 60 + number % 100 : number * 60;
                if (i < text.Length && text[i] == ':')
                {
                    i++;
                    minutes = number * 60 + Digits(ref i);
                }

                zone = c == '-' ? -minutes : minutes;
            }
            else if (char.IsAsciiLetter(c))
            {
                var from = i;
                while (i < text.Length && char.IsAsciiLetter(text[i]))
                {
                    i++;
                }

                var word = text[from..i].ToUpperInvariant();
                var month = word.Length < 3 ? -1 : System.Array.FindIndex(s_months, m => word.StartsWith(m, StringComparison.OrdinalIgnoreCase));
                switch (word)
                {
                    case "Z" or "GMT" or "UT" or "UTC": zone = 0; break;
                    case "EST" or "EDT" or "CST" or "CDT" or "MST" or "MDT" or "PST" or "PDT":
                        zone = -60 * ("ECMP".IndexOf(word[0]) + (word[1] == 'S' ? 5 : 4));
                        break;
                    case "AM": isMorning = true; break;
                    case "PM": isAfternoon = true; break;
                    case "T" when numbers.Count > 0: break;
                    case var _ when month >= 0: parts[1] = month; break;
                    case var _ when word.Length >= 3 && System.Array.Exists(s_days, d => word.StartsWith(d, StringComparison.OrdinalIgnoreCase)): break;
                    case var _ when numbers.Count == 0 && double.IsNaN(parts[1]): break;
                    default: return double.NaN;
                }
            }
            else
            {
                i++;
            }
        }

        // 1/2/2022 is 2 January, and 2022/1/2 too.
        if (double.IsNaN(parts[1]))
        {
            if (numbers.Count < 2)
            {
                return double.NaN;
            }

            var place = numbers[0] >= 1e6 ? 1 : 0;
            parts[1] = numbers[place] - 1;
            numbers.RemoveAt(place);
        }

        if (numbers.Count == 0)
        {
            return double.NaN;
        }

        var yearFirst = numbers[0] >= 1e6 || numbers[0] > 31;
        var (year, day) = yearFirst ? (numbers[0], numbers.Count > 1 ? numbers[1] : 1) : (numbers.Count > 1 ? numbers[1] : 2001, numbers[0]);
        year = year >= 1e6 ? year - 1e6 : year < 50 ? year + 2000 : year < 100 ? year + 1900 : year;
        if (parts[1] is < 0 or > 11 || day is < 1 or > 31 || parts[3] > 24 || parts[4] > 59 || parts[5] > 59 || (isAfternoon || isMorning) && parts[3] is 0 or > 12)
        {
            return double.NaN;
        }

        (parts[0], parts[2]) = (year, day);
        parts[3] = isAfternoon ? parts[3] % 12 + 12 : isMorning ? parts[3] % 12 : parts[3];
        var time = TimeOf(parts);
        return zone is { } offset ? time - offset * 60000 : ToUtc(time);

        double Digits(ref int at)
        {
            double number = 0;
            while (at < text.Length && char.IsAsciiDigit(text[at]))
            {
                number = number * 10 + text[at++] - '0';
            }

            return number;
        }
    }

    // Writing dates

    private static string Pad(double value, int length = 2) => Runtime.ToStr(value).PadLeft(length, '0');

    private static string YearText(double year) => (year < 0 ? "-" : "") + Pad(Math.Abs(year), 4);

    private static string DayText(double time)
    {
        var p = PartsOf(ToLocal(time));
        return $"{s_days[(int)p[7]]} {s_months[(int)p[1]]} {Pad(p[2])} {YearText(p[0])}";
    }

    private static string TimeText(double time)
    {
        var (p, offset) = (PartsOf(ToLocal(time)), Offset(time) / 60000);
        return $"{Pad(p[3])}:{Pad(p[4])}:{Pad(p[5])} GMT{(offset < 0 ? "-" : "+")}{Pad(Math.Floor(Math.Abs(offset) / 60))}{Pad(Math.Abs(offset) % 60)}";
    }

    private void AddDate()
    {
        static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        static double Time(object? self) => (self as JsDate)?.Time ?? throw Runtime.TypeError("this is not a Date object.");
        static double FullYear(double year) => Math.Truncate(year) is >= 0 and <= 99 and var two ? 1900 + two : year;
        static double FromParts(Args a)
        {
            var parts = new double[] { double.NaN, 0, 1, 0, 0, 0, 0 };
            for (var i = 0; i < Math.Min(a.Count, 7); i++)
            {
                parts[i] = Runtime.ToNumber(a[i]);
            }

            parts[0] = FullYear(parts[0]);
            return TimeOf(parts);
        }

        var type = Constructor("Date", 7, DatePrototype, (_, _) => $"{DayText(Now())} {TimeText(Now())}", (_, a) =>
        {
            if (a.Count == 0)
            {
                return new JsDate(DatePrototype, Now());
            }

            if (a.Count > 1)
            {
                return new JsDate(DatePrototype, Clip(ToUtc(FromParts(a))));
            }

            var value = a[0] is JsDate date ? date.Time : Runtime.ToPrimitive(a[0]);
            return new JsDate(DatePrototype, value is string text ? ParseDate(text) : Clip(Runtime.ToNumber(value)));
        });
        Method(type, "now", 0, (_, _) => Now());
        Method(type, "parse", 1, (_, a) => Runtime.Box(ParseDate(Runtime.ToStr(a[0]))));
        Method(type, "UTC", 7, (_, a) => Runtime.Box(Clip(FromParts(a))));

        var d = DatePrototype;
        void Text(string name, Func<double, string> write) => Method(d, name, 0, (self, _) => Time(self) is var time && double.IsNaN(time) ? "Invalid Date" : write(time));
        Method(d, "getTime", 0, (self, _) => Time(self));
        Method(d, "valueOf", 0, (self, _) => Time(self));
        Method(d, "getTimezoneOffset", 0, (self, _) => Runtime.Box(double.IsNaN(Time(self)) ? double.NaN : 0 - Offset(Time(self)) / 60000));
        Text("toString", time => $"{DayText(time)} {TimeText(time)}");
        Text("toDateString", DayText);
        Text("toTimeString", TimeText);
        Text("toUTCString", time => PartsOf(time) is var p ? $"{s_days[(int)p[7]]}, {Pad(p[2])} {s_months[(int)p[1]]} {YearText(p[0])} {Pad(p[3])}:{Pad(p[4])}:{Pad(p[5])} GMT" : "");
        d.Define("toGMTString", d.Get("toUTCString"), P.Hidden);
        Method(d, "toISOString", 0, (self, _) =>
        {
            var p = PartsOf(double.IsNaN(Time(self)) ? throw Runtime.RangeError("Invalid time value") : Time(self));
            var year = p[0] is >= 0 and <= 9999 ? Pad(p[0], 4) : (p[0] < 0 ? "-" : "+") + Pad(Math.Abs(p[0]), 6);
            return $"{year}-{Pad(p[1] + 1)}-{Pad(p[2])}T{Pad(p[3])}:{Pad(p[4])}:{Pad(p[5])}.{Pad(p[6], 3)}Z";
        });
        Method(d, "toJSON", 1, (self, _) =>
        {
            var o = Runtime.ToObject(self);
            return Runtime.ToPrimitive(o, "number") is double number && !double.IsFinite(number) ? Null.Value : Runtime.Call(o.Get("toISOString"), o);
        });
        foreach (var (name, kind) in (ReadOnlySpan<(string, string)>)[("toLocaleDateString", "date"), ("toLocaleTimeString", "time"), ("toLocaleString", "all")])
        {
            Method(d, name, 0, (self, a) => WriteDate(Time(self), kind, a[0], a[1]));
        }

        d.Define(JsSymbol.ToPrimitive, Function("[Symbol.toPrimitive]", 1, (self, a) =>
        {
            var o = self as JsObject ?? throw Runtime.TypeError("Date.prototype[Symbol.toPrimitive] called on non-object");
            return Runtime.OrdinaryToPrimitive(o, a[0] is string hint and ("string" or "number" or "default") ? hint == "default" ? "string" : hint : throw Runtime.TypeError($"Invalid hint: {Runtime.Describe(a[0])}"));
        }), P.Configurable);
        Method(d, "setTime", 1, (self, a) =>
        {
            Time(self);
            return Runtime.Box(((JsDate)self!).Time = Clip(Runtime.ToNumber(a[0])));
        });
        foreach (var (name, part, count) in (ReadOnlySpan<(string, int, int)>)
            [("FullYear", 0, 3), ("Month", 1, 2), ("Date", 2, 1), ("Hours", 3, 4), ("Minutes", 4, 3), ("Seconds", 5, 2), ("Milliseconds", 6, 1), ("Day", 7, 0)])
        {
            foreach (var isUtc in (ReadOnlySpan<bool>)[false, true])
            {
                Method(d, $"get{(isUtc ? "UTC" : "")}{name}", 0, (self, _) => Runtime.Box(PartOf(isUtc ? Time(self) : ToLocal(Time(self)), part)));
                if (count > 0)
                {
                    Method(d, $"set{(isUtc ? "UTC" : "")}{name}", count, (self, a) => Change(self, a, part, count, isUtc));
                }
            }
        }

        Method(d, "getYear", 0, (self, _) => Runtime.Box(PartsOf(ToLocal(Time(self)))[0] - 1900));
        Method(d, "setYear", 1, (self, a) =>
        {
            // What happens to the date while the year is read doesn't count.
            var time = Time(self);
            var year = Runtime.Box(FullYear(Runtime.ToNumber(a[0])));
            ((JsDate)self!).Time = time;
            return Change(self, new(1, year, null, null, null), 0, 1, false);
        });

        static object? Change(object? self, Args a, int part, int count, bool isUtc)
        {
            var time = Time(self);
            var given = new double[Math.Clamp(a.Count, 1, count)];
            for (var i = 0; i < given.Length; i++)
            {
                given[i] = Runtime.ToNumber(a[i]);
            }

            // Only a year can make an invalid date into a real one.
            if (double.IsNaN(time) && part > 0)
            {
                return double.NaN;
            }

            var parts = PartsOf(double.IsNaN(time) ? 0 : isUtc ? time : ToLocal(time));
            given.CopyTo(parts, part);
            var changed = TimeOf(parts.AsSpan(0, 7));
            return Runtime.Box(((JsDate)self!).Time = Clip(isUtc ? changed : ToUtc(changed)));
        }
    }
}
