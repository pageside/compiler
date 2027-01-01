using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Pageside.Engine;

/// <summary>Writes dates and times in the way that is usual in a language.</summary>
internal sealed partial class DateWriter
{
    private readonly LocaleTexts _locale;
    private readonly Calendar _calendar;
    private readonly DatePatterns _patterns;
    private readonly string[]? _digits;
    private readonly Func<string, string> _localize;
    private readonly TimeZone _zone;
    private readonly string _minus;
    private readonly string? _decimal, _numbers;
    private readonly bool _hasMinute, _hasSecond;
    private volatile Dictionary<char, (string From, string To)>? _ranges;
    private string? _whole;

    /// <summary>A moment, in parts.</summary>
    /// <param name="Month">Which of the names of months it has.</param>
    /// <param name="Number">Which month it is, when it is written as a number.</param>
    private readonly record struct Moment(double Time, int Era, int Year, int Month, int Number, bool IsLeap, int Day, int Weekday, int Hour, int Minute, int Second, int Millisecond);

    /// <param name="numbers">The numbers that years, months and days have, when it isn't the usual ones, such as hebr.</param>
    public DateWriter(LocaleTexts locale, Calendar calendar, string digits, TimeZone zone, string pattern, string? numbers = null)
    {
        _numbers = numbers ?? (locale.Language == "ja" && calendar.HasShortEras && pattern.Contains('年') ? "jpanyear" : null);
        (_locale, _calendar, _zone, Pattern, _patterns) = (locale, calendar, zone, pattern, DatePatterns.Of(locale, calendar));
        _digits = digits == "latn" ? null : NumberWriter.DigitsOf(digits);
        _localize = text => _digits is null ? text : string.Concat(text.Select(c => char.IsAsciiDigit(c) ? _digits[c - '0'] : c.ToString()));
        _decimal = digits == locale.Get('n', "digits") ? null : locale.Get('n', $"{digits}/decimal") ?? (digits is "arab" or "arabext" ? "\u066b" : null);
        _minus = locale.Get('n', $"{digits}/minus") ?? "-";
        (_hasMinute, _hasSecond) = (Has(pattern, DatePatterns.Minute), Has(pattern, DatePatterns.Second));
    }

    public string Pattern { get; }

    public Calendar Calendar => _calendar;

    private static bool Has(string pattern, int field) => DatePatterns.Split(pattern).Any(p => p.Letter != '\0' && DatePatterns.FieldOf(p.Letter) == field);

    private Moment MomentOf(double time)
    {
        var local = time + _zone.Offset(time);
        var p = Realm.PartsOf(local);
        var day = (int)Math.Floor(local / 86400000);
        var read = _calendar.Read(day);
        var era = (_calendar == Calendar.Iso ? Calendar.Find("gregory")! : _calendar).EraOf(day, read.Year);
        var (code, isHebrew) = (read.Code, _calendar.Name == "hebrew");

        // The names have the month that only leap years have before the sixth one, which has another name then.
        var month = !isHebrew || code.Number < 6 && !code.IsLeap ? code.Number - 1 : code.IsLeap ? 5 : code.Number == 6 && _calendar.IsLeapYear(read.Year) ? 13 : code.Number;
        return new(time, era?.Text ?? 0, era?.Count(read.Year) ?? read.Year, month, isHebrew ? read.Month : code.Number, code.IsLeap && !isHebrew, read.Day, (int)p[7], (int)p[3], (int)p[4], (int)p[5], (int)p[6]);
    }

    public List<Part> Write(double time) => Write(MomentOf(time), Pattern);

    /// <summary>Browsers write ordinary spaces in texts, though the languages have narrow ones before AM, since programs that read the texts didn't expect them.</summary>
    public string WriteText(double time) => NumberWriter.TextOf(Write(time)).Replace('\u202f', ' ');

    private List<Part> Write(Moment moment, string pattern, string? source = null)
    {
        var parts = new List<Part>();
        foreach (var (letter, text) in DatePatterns.Split(pattern))
        {
            var part = letter == '\0' ? new("literal", text) : Write(moment, letter, text.Length);
            if (letter == 'S' && parts.Count > 0 && _decimal is not null)
            {
                parts[^1] = parts[^1] with { Text = _decimal };
            }

            parts.Add(part with { Source = source });
        }

        // What isn't between two fields belongs to both dates.
        for (var (i, isFirst) = (0, true); source is not null && i < parts.Count; i++)
        {
            isFirst &= parts[i].Type == "literal";
            parts[i] = parts[i] with { Source = isFirst || parts.FindIndex(i, p => p.Type != "literal") < 0 ? "shared" : source };
        }

        return parts;
    }

    private Part Write(in Moment m, char letter, int length)
    {
        string Date(int value, int least, bool isDay = false) => _numbers is "hebr" or "hanidec" || isDay && _numbers == "d=hanidays" ? OtherNumber(value, least) : Number(value, least);
        string Number(int value, int least) => (value < 0 ? _minus : "") + _localize(Math.Abs(value).ToString(CultureInfo.InvariantCulture).PadLeft(least, '0'));
        var width = length switch { 4 => 'w', 5 => 'n', _ => 'a' };
        switch (letter)
        {
            case 'G':
                return new("era", m.Era < 0 ? _locale.Get('d', $"e/{width}")?.Split('|')[m.Era == -1 ? 1 : 0] ?? "" : Name("e", width, m.Era));
            case 'y':
                var year = _calendar.HasCycles ? CycleOf(m.Year) : m.Year;
                return new("year", _numbers is "hebr" or "jpanyear" ? OtherNumber(year, length) : Date(length == 2 ? year % 100 : year, length));
            case 'r':
                return new("relatedYear", Date(m.Year, length));
            case 'U':
                return new("yearName", _locale.Get(_calendar.Kind, "cyclic")?.Split('|')[CycleOf(m.Year) - 1] ?? "");
            case 'M' or 'L':
                var use = letter == 'M' ? 'f' : 's';
                var month = length <= 2 ? Date(m.Number, length) : Name($"m/{use}", width, m.Month);
                return new("month", m.IsLeap ? _locale.Get(_calendar.Kind, length <= 2 ? "leap" : $"leap/{use}/{width}")?.Replace("{0}", month) ?? month : month);
            case 'd':
                return new("day", Date(m.Day, length, true));
            case 'E' or 'c':
                return new("weekday", Name($"w/{(letter == 'E' ? 'f' : 's')}", width, m.Weekday));
            case 'a':
                return new("dayPeriod", _locale.Get(_calendar.Kind, $"p/f/{width}/{(m.Hour < 12 ? "am" : "pm")}") ?? (m.Hour < 12 ? "AM" : "PM"));
            case 'b' or 'B':
                return new("dayPeriod", PeriodOf(m, width));
            case 'H':
                return new("hour", Number(m.Hour, length));
            case 'k':
                return new("hour", Number(m.Hour == 0 ? 24 : m.Hour, length));
            case 'h':
                return new("hour", Number(m.Hour % 12 == 0 ? 12 : m.Hour % 12, length));
            case 'K':
                return new("hour", Number(m.Hour % 12, length));
            case 'm':
                return new("minute", Number(m.Minute, length));
            case 's':
                return new("second", Number(m.Second, length));
            case 'S':
                return new("fractionalSecond", _localize(m.Millisecond.ToString("000", CultureInfo.InvariantCulture).PadRight(length, '0')[..length]));
            default:
                return new("timeZoneName", _zone.Write(_locale, m.Time, letter, length, _localize));
        }
    }

    private static int CycleOf(int year) => ((year - 4) % 60 + 60) % 60 + 1;

    // Numbers that only some dates have.
    private string OtherNumber(int value, int least)
    {
        const string Han = "一二三四五六七八九";
        switch (_numbers)
        {
            case "jpanyear":
                return value == 1 ? "元" : _localize(value.ToString(CultureInfo.InvariantCulture).PadLeft(least, '0'));
            case "hanidec":
                return string.Concat(value.ToString(CultureInfo.InvariantCulture).Select(c => c == '0' ? '〇' : Han[c - '1']));
            case "d=hanidays":
                return value switch { <= 10 => "初", < 20 => "十", 20 => "二十", < 30 => "廿", _ => "三十" } + (value is 10 ? "十" : value % 10 == 0 ? "" : Han[value % 10 - 1]);
        }

        // Hebrew letters. The thousands aren't written for the years that it is now.
        value = value is > 5000 and < 6000 ? value - 5000 : value;
        var (text, rest) = (new StringBuilder(), value % 1000);
        text.Append(value >= 1000 ? $"{OtherNumber(value / 1000, 1)}" : "");
        var start = text.Length;
        foreach (var (letter, size) in (ReadOnlySpan<(char, int)>)[('ת', 400), ('ת', 400), ('ש', 300), ('ר', 200), ('ק', 100)])
        {
            (text, rest) = rest >= size ? (text.Append(letter), rest - size) : (text, rest);
        }

        // 15 and 16 would be letters of the name of God.
        var (tens, ones) = rest is 15 or 16 ? (0, rest - 9) : (rest / 10, rest % 10);
        text.Append(rest is 15 or 16 ? "ט" : tens > 0 ? $"{"יכלמנסעפצ"[tens - 1]}" : "").Append(ones > 0 ? $"{"אבגדהוזחט"[ones - 1]}" : "");
        return (text.Length - start) switch { 0 => text, 1 => text.Append('׳'), _ => text.Insert(text.Length - 1, '״') } is var all ? all.ToString() : "";
    }

    private string Name(string key, char width, int index) => _locale.Get(_calendar.Kind, $"{key}/{width}")?.Split('|') is { } names && index < names.Length ? names[index] : "";

    // Such as in the morning. When that begins depends on the language.
    private string PeriodOf(in Moment m, char width)
    {
        string? Find(string name) => _locale.Get(_calendar.Kind, $"p/f/{width}/{name}");
        var isWhole = (!_hasMinute || m.Minute == 0) && (!_hasSecond || m.Second == 0);
        string? found = null;
        foreach (var rule in _locale.Shared("day")?.Split(';') ?? [])
        {
            // Midnight isn't written, as in browsers.
            var end = rule.IndexOf('=');
            if (rule.AsSpan(0, end) is "midnight")
            {
                continue;
            }

            var (name, hours) = (rule[..end], rule[(end + 1)..].Split('-'));
            var from = int.Parse(hours[0].AsSpan(0, 2), CultureInfo.InvariantCulture);
            if (hours.Length == 1)
            {
                if (isWhole && m.Hour == from && Find(name) is { } exact)
                {
                    return exact;
                }

                continue;
            }

            var to = int.Parse(hours[1].AsSpan(0, 2), CultureInfo.InvariantCulture);
            if (from < to ? m.Hour >= from && m.Hour < to : m.Hour >= from || m.Hour < to)
            {
                found = Find(name);
            }
        }

        return found ?? Find(m.Hour < 12 ? "am" : "pm") ?? "";
    }

    // Ranges. This works as the interval format in ICU, which browsers use: https://unicode.org/reports/tr35/tr35-dates.html#intervalFormats.

    private const string Different = "GyMdahmsS";

    /// <summary>Writes the time between two moments. What is the same in both is only written once, when the language has a way to do that.</summary>
    public List<Part> WriteRange(double from, double to)
    {
        var (first, last) = (MomentOf(from), MomentOf(to));
        var different = first.Era != last.Era ? 'G' : first.Year != last.Year ? 'y' : (first.Number, first.IsLeap) != (last.Number, last.IsLeap) ? 'M' : first.Day != last.Day ? 'd' : first.Hour / 12 != last.Hour / 12 ? 'a'
            : first.Hour != last.Hour ? 'h' : first.Minute != last.Minute ? 'm' : first.Second != last.Second ? 's' : first.Millisecond != last.Millisecond ? 'S' : '\0';
        var ranges = _ranges ??= FindRanges();
        var isFound = ranges.TryGetValue(different, out var pattern);
        if (different == '\0' || !isFound && IsHidden(_whole!, different))
        {
            return Write(first, Pattern, "shared");
        }

        if (pattern.From is not { Length: > 0 })
        {
            // Both are written.
            var whole = pattern.To ?? _whole!;
            return Joined([.. Write(first, whole, "startRange"), new("literal", s_places.Replace(Between, "")) { Source = "shared" }, .. Write(last, whole, "endRange")]);
        }

        // What both halves have is from one of them, and what only one half has belongs to both.
        var (start, end) = (DatePatterns.Split(pattern.From).ToList(), DatePatterns.Split(pattern.To).ToList());
        HashSet<int> Kinds(List<(char Letter, string)> parts) => [.. parts.Where(p => p.Letter != '\0').Select(p => DatePatterns.FieldOf(p.Letter))];
        var both = Kinds(start);
        both.IntersectWith(Kinds(end));
        List<Part> Half(Moment moment, string half, List<(char Letter, string)> parts, string source)
        {
            bool IsOwn((char Letter, string) p) => p.Letter != '\0' && both.Contains(DatePatterns.FieldOf(p.Letter));
            var (one, other) = (parts.FindIndex(IsOwn), parts.FindLastIndex(IsOwn));
            return [.. Write(moment, half).Select((p, i) => p with { Source = i >= one && i <= other ? source : "shared" })];
        }

        return Joined([.. Half(first, pattern.From, start, "startRange"), .. Half(last, pattern.To, end, "endRange")]);
    }

    private static List<Part> Joined(List<Part> parts)
    {
        for (var i = parts.Count - 1; i > 0; i--)
        {
            if (parts[i] is { Type: "literal", Source: "shared" } && parts[i - 1] is { Type: "literal", Source: "shared" })
            {
                parts[i - 1] = parts[i - 1] with { Text = parts[i - 1].Text + parts[i].Text };
                parts.RemoveAt(i);
            }
        }

        return parts;
    }

    /// <summary>The text of a range. When only one date is written, it is as when it is written by itself.</summary>
    public string WriteRangeText(double from, double to) => WriteRange(from, to) is var parts && parts.TrueForAll(p => p.Source == "shared") ? WriteText(from) : NumberWriter.TextOf(parts);

    [GeneratedRegex(@"\{\d\}")]
    private static partial Regex Places();

    private static readonly Regex s_places = Places();

    private string Between => _patterns.Text("i") ?? "{0} – {1}";

    // How small the things are that a letter stands for, in the order of what can be different.
    private static int SizeOf(char letter) => letter switch
    {
        'y' or 'r' or 'U' => 1, 'M' or 'L' => 2, 'E' or 'c' or 'd' => 3, 'a' or 'b' or 'B' => 4, 'h' or 'H' or 'k' or 'K' => 5, 'm' => 6, 's' => 7, 'S' => 8, _ => 0,
    };

    // Whether nothing in the pattern shows a difference.
    private static bool IsHidden(string pattern, char different) => !DatePatterns.Split(pattern).Any(p => p.Letter != '\0' && SizeOf(p.Letter) >= Different.IndexOf(different));

    // How ranges are written, by the greatest thing that is different. Without a first half, the whole second half is written twice.
    private Dictionary<char, (string, string)> FindRanges()
    {
        var ranges = new Dictionary<char, (string, string)>();
        var skeleton = string.Concat(DatePatterns.Split(Pattern).Where(p => p.Letter != '\0').OrderBy(p => DatePatterns.FieldOf(p.Letter)).Select(p => p.Text));
        _whole = _patterns.Find(skeleton, false);
        var (date, time) = (string.Concat(skeleton.Where(c => SizeOf(c) < 4 && c is not ('z' or 'v' or 'O'))), string.Concat(skeleton.Where(c => SizeOf(c) >= 4 || c is 'z' or 'v' or 'O')));
        var wanted = time == "" ? Usual(date) : Usual(time);
        if (FindRange(wanted) is { Alike: >= 0 } best)
        {
            if (time == "")
            {
                // When the month is different though only the day is wanted, both are written, and so on.
                AddRange('d');
                foreach (var letter in "MyG")
                {
                    if (AddRange(letter))
                    {
                        (wanted, best.Key) = (letter + wanted, letter + best.Key);
                    }
                }

                return ranges;
            }

            foreach (var letter in "mha")
            {
                AddRange(letter);
            }

        }
        else if (time == "" || date != "")
        {
            if (date != "")
            {
                AddTimes();
            }

            return ranges;
        }

        if (date == "")
        {
            ranges['d'] = ranges['M'] = ranges['y'] = ("", _patterns.Find("yMd" + time, false));
            ranges['G'] = ("", _patterns.Find("GyMd" + time, false));
            return ranges;
        }

        AddTimes();
        foreach (var letter in "dMyG")
        {
            if (!date.Contains(letter))
            {
                skeleton = letter + skeleton;
                ranges[letter] = ("", _patterns.Find(skeleton, false));
            }
        }

        return ranges;

        // The date is written once when it is the same.
        void AddTimes()
        {
            var one = _patterns.Find(Usual(time), false);
            foreach (var letter in "ahmsS")
            {
                if (time != "" && !ranges.ContainsKey(letter) && !IsHidden(_whole, letter))
                {
                    ranges[letter] = Cut(Together(Usual(date), Between.Replace("{0}", "\0").Replace("{1}", one).Replace("\0", one)));
                }
            }
        }

        string Together(string date, string times) => _patterns.Join("medium", _patterns.Find(date), times, isRange: true);

        // Tells whether the pattern was found by adding the letter to what is wanted.
        bool AddRange(char letter)
        {
            var (key, isWider) = (best.Key, false);
            var (pattern, alike, width) = (_patterns.Text($"i/{key}/{(letter == 'h' && key.Contains('H') ? 'H' : letter)}"), best.Alike, wanted);
            if (pattern is null)
            {
                if (IsHidden(key, letter))
                {
                    return false;
                }

                if (letter == 'a')
                {
                    pattern = _patterns.Text($"i/{key}/B") ?? _patterns.Text($"i/{key}/H") ?? _patterns.Text($"i/{key}/h");
                }
                else if (time == "")
                {
                    (key, width, isWider) = (letter + key, letter + wanted, true);
                    pattern = _patterns.Text($"i/{key}/{letter}");
                    if (pattern is null && alike == 0 && FindRange(key) is { Alike: >= 0 } wider)
                    {
                        (pattern, key, alike) = (_patterns.Text($"i/{wider.Key}/{letter}"), wider.Key, wider.Alike);
                    }
                }
            }

            if (pattern is not null)
            {
                pattern = alike == 0 ? pattern : Widen(pattern, key, width, alike);
                ranges[letter] = Cut(time == "" || date == "" ? pattern : Together(date, pattern));
            }

            return isWider && pattern is not null;
        }
    }

    // What the ranges in the languages have: only one letter for each number.
    private static string Usual(string skeleton)
    {
        int CountOf(char letter) => skeleton.Count(c => c == letter);
        string Letters(char letter, int least, int most) => new(letter, CountOf(letter) is var count && count < least ? Math.Min(1, count) : Math.Min(count, most));
        return string.Concat(skeleton.Where(c => c is 'G' or 'U' or 'r' or 'L' or 'c' or 'a' or 'b' or 'B' or 's' or 'S')) + Letters('y', 0, 9) + Letters('M', 3, 5) + Letters('E', 4, 5) + Letters('d', 9, 1)
            + string.Concat("HhkK".Where(skeleton.Contains)) + Letters('m', 9, 1) + Letters('z', 9, 1) + Letters('v', 9, 1);
    }

    // The fields that a range in the language has and that are most like those that are wanted. It is 0 when they are the same, 1 when only lengths differ, 2 when the letters do, and -1 when the fields do.
    private (string Key, int Alike)? FindRange(string wanted)
    {
        (string Key, int Alike)? best = null;
        var least = int.MaxValue;
        var usual = wanted.Replace('z', 'v').Replace('k', 'H').Replace('K', 'h').Replace("a", "").Replace("b", "");
        foreach (var key in _patterns.Keys("i/").Select(k => k[2..k.LastIndexOf('/')]).Distinct().Order(StringComparer.Ordinal))
        {
            var (distance, alike) = (0, 1);
            foreach (var letter in (usual + key).Distinct())
            {
                var (mine, other) = (usual.Count(c => c == letter), key.Count(c => c == letter));
                if (mine == 0 || other == 0)
                {
                    (distance, alike) = (distance + 0x1000, -1);
                }
                else if (mine != other)
                {
                    distance += letter == 'M' && mine <= 2 != other <= 2 ? 0x100 : Math.Abs(mine - other);
                }
            }

            if (distance < least)
            {
                (best, least) = ((key, distance == 0 ? 0 : alike), distance);
            }
        }

        return best is { Alike: >= 0 } found && usual != wanted ? (found.Key, 2) : best;
    }

    // MMM in the pattern becomes MMMM, when that is wanted.
    private static string Widen(string pattern, string key, string wanted, int alike) => DatePatterns.Map(pattern, (letter, text) =>
    {
        var other = letter == 'a' ? 1 : key.Count(c => c == (letter == 'L' ? 'M' : letter));
        if (alike == 2)
        {
            letter = letter switch { 'v' when wanted.Contains('z') => 'z', 'h' when wanted.Contains('K') => 'K', 'H' when wanted.Contains('k') => 'k', 'a' when wanted.Contains('b') => 'b', _ => letter };
        }

        var mine = wanted.Count(c => c == (letter == 'L' ? 'M' : letter));
        return new(letter, text.Length == other && mine > other ? mine : text.Length);
    });

    // The second half begins where a field is there again.
    private static (string From, string To) Cut(string pattern)
    {
        var seen = new HashSet<int>();
        var (start, end, isSecond) = (new StringBuilder(), new StringBuilder(), false);
        foreach (var (letter, text) in DatePatterns.Split(pattern))
        {
            isSecond |= letter != '\0' && !seen.Add(DatePatterns.FieldOf(letter));
            (isSecond ? end : start).Append(letter == '\0' ? $"'{text.Replace("'", "''")}'" : text);
        }

        return (start.ToString(), end.ToString());
    }
}
