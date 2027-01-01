using System.Collections.Concurrent;
using System.Globalization;

namespace Pageside.Engine;

/// <summary>
/// The number that a month has in every year, such as M05. In some calendars there is another month after it in some years, such as M05L. What comes
/// after that has another place in the year, but the same number.
/// </summary>
internal readonly record struct MonthCode(int Number, bool IsLeap = false) : IComparable<MonthCode>
{
    public int CompareTo(MonthCode other) => (Number, IsLeap).CompareTo((other.Number, other.IsLeap));

    public override string ToString() => $"M{Number:00}{(IsLeap ? "L" : "")}";

    public static MonthCode? Parse(string text) =>
        text is ['M', >= '0' and <= '9', >= '0' and <= '9'] or ['M', >= '0' and <= '9', >= '0' and <= '9', 'L'] && text != "M00" ? new((text[1] - '0') * 10 + text[2] - '0', text.Length == 4) : null;
}

/// <summary>Some years that are counted by themselves, such as those before the first one.</summary>
/// <param name="First">Which year the first one is, when all years are counted together.</param>
/// <param name="Text">Which of the names it has in the texts of a language.</param>
internal sealed record Era(string Name, int First = 1, int Text = 0, string? OtherName = null, bool IsBackwards = false)
{
    public double YearOf(double year) => IsBackwards ? First - year : First + year - 1;

    public int Count(int year) => IsBackwards ? First - year : year - First + 1;
}

/// <summary>A day, as it is in a calendar. Months and days begin with 1.</summary>
internal readonly record struct CalendarDay(int Year, int Month, MonthCode Code, int Day, int DayOfYear);

/// <summary>A way to count years, months and days, such as the one that is usual in Thailand. A day is how many days it is after 1 January 1970.</summary>
/// <param name="name">The name that programs know it by, such as buddhist.</param>
/// <param name="kind">The texts that it has in each language.</param>
internal abstract class Calendar(string name, char kind)
{
    /// <summary>The first and the last day that programs can ask for.</summary>
    public const int FirstDay = -100_000_001, LastDay = 100_000_000;

    private const int MostYears = 400_000;

    /// <summary>The calendar of ISO 8601, which programs use when they don't ask for another.</summary>
    public static readonly Calendar Iso = new Gregorian("iso8601", 'd', 0);

    private static readonly Calendar[] s_all =
    [
        new Gregorian("buddhist", 'b', -543, new Era("be")),
        new Chinese("chinese", 'h', new ChineseLunisolarCalendar(), 2100),
        new Coptic("coptic", 'k', -615558, new Era("am")),
        new Chinese("dangi", 'q', new KoreanLunisolarCalendar(), 2050),
        new Coptic("ethioaa", 'e', -716367 - 2008875, new Era("aa")),
        new Coptic("ethiopic", 'e', -716367, new Era("am", Text: 1), new Era("aa", -5499)),
        new Gregorian("gregory", 'd', 0, new Era("ce", Text: 1, OtherName: "ad"), new Era("bce", OtherName: "bc", IsBackwards: true)),
        new Hebrew(),
        new Indian(),
        new Islamic("islamic-civil", -492148),
        new Islamic("islamic-tbla", -492149),
        new UmmAlQura(),
        Iso,
        new Japanese(),
        new Persian(),
        new Gregorian("roc", 'o', 1911, new Era("roc", Text: 1), new Era("broc", IsBackwards: true)),
    ];

    public static readonly string[] Names = [.. s_all.Select(c => c.Name)];

    public string Name { get; } = name;

    public char Kind { get; } = kind;

    public static Calendar? Find(string name) => Array.Find(s_all, c => c.Name == name switch { "islamicc" => "islamic-civil", "ethiopic-amete-alem" => "ethioaa", "gregorian" => "gregory", _ => name });

    /// <summary>Finds a calendar to write dates with. Nobody can calculate when the moon will be seen, so islamic is one that only counts days.</summary>
    public static Calendar? FindForText(string name) => Find(name == "islamic" ? "islamic-tbla" : name);

    /// <summary>The calendar that is usual in a region.</summary>
    public static Calendar UsualIn(string region) =>
        (Locales.Shared($"calendars/{region}") ?? "").Split(' ').Select(FindForText).FirstOrDefault(c => c is not null) ?? Find("gregory")!;

    // What each calendar knows

    /// <summary>The first day of a year.</summary>
    protected abstract int StartOf(int year);

    /// <summary>The year of a day, or one that is close to it.</summary>
    protected abstract int YearNear(int day);

    protected abstract int LengthOf(int year, int month);

    public virtual int MonthsIn(int year) => 12;

    /// <summary>Which month of a year is the one that isn't in all years, or 0.</summary>
    protected virtual int LeapMonthIn(int year) => 0;

    public virtual bool IsLeapYear(int year) => LeapMonthIn(year) > 0;

    /// <summary>Whether a month can be in some year.</summary>
    public virtual bool HasMonth(MonthCode code) => code is { Number: >= 1 and <= 12, IsLeap: false };

    /// <summary>The month that is used when the one that isn't in all years is missing.</summary>
    protected virtual MonthCode Replace(MonthCode code) => code with { IsLeap = false };

    /// <summary>The eras, where the first is the one that years usually are in.</summary>
    public virtual IReadOnlyList<Era> Eras => [];

    /// <summary>Whether an era can begin inside a year.</summary>
    public virtual bool HasShortEras => false;

    /// <summary>Whether years have names that come back after 60 years, such as the year of the wood rat.</summary>
    public virtual bool HasCycles => false;

    /// <summary>The era of a day, or null.</summary>
    public virtual Era? EraOf(int day, int year) => Eras.Count == 0 ? null : Eras[Eras.Count > 1 && year < 1 ? 1 : 0];

    // What follows from it

    public int DaysIn(int year) => StartOf(year + 1) - StartOf(year);

    public int DaysIn(int year, int month) => LengthOf(year, month);

    public virtual CalendarDay Read(int day)
    {
        var year = YearNear(day);
        while (StartOf(year) > day)
        {
            year--;
        }

        while (StartOf(year + 1) <= day)
        {
            year++;
        }

        var (rest, month) = (day - StartOf(year), 1);
        for (; LengthOf(year, month) is var length && rest >= length; month++)
        {
            rest -= length;
        }

        return new(year, month, CodeOf(year, month), rest + 1, day - StartOf(year) + 1);
    }

    /// <summary>A day, which can be before or after the month.</summary>
    public virtual int DayOf(int year, int month, int day)
    {
        var start = StartOf(year);
        for (var i = 1; i < month; i++)
        {
            start += LengthOf(year, i);
        }

        return start + day - 1;
    }

    public MonthCode CodeOf(int year, int month) => LeapMonthIn(year) is > 0 and var leap && month >= leap ? new(month - 1, month == leap) : new(month);

    /// <summary>Where a month is in a year, or 0 when it isn't there.</summary>
    public int MonthOf(int year, MonthCode code)
    {
        var leap = LeapMonthIn(year);
        return code.IsLeap ? leap == code.Number + 1 ? leap : 0 : leap > 0 && code.Number >= leap ? code.Number + 1 : code.Number;
    }

    /// <summary>Where a month is in a year, or the one that is used instead of it. That isn't done for programs that only want what is right.</summary>
    public int MonthOf(int year, MonthCode code, bool isStrict) => MonthOf(year, code) is > 0 and var month ? month
        : !isStrict ? MonthOf(year, Replace(code)) : throw Runtime.RangeError($"There is no {code} in {year} in the calendar {Name}");

    /// <summary>A year that isn't so far away that it takes time to find it.</summary>
    public static int YearOf(double year) => Math.Abs(year) <= MostYears ? (int)year : throw Runtime.RangeError("The date is too far away");

    private (int Year, int Month) AddMonths(int year, long month)
    {
        if (MonthsIn(year) == MonthsIn(year + 1) && MonthsIn(year) == MonthsIn(year + 2) && MonthsIn(year) == MonthsIn(year + 3))
        {
            // Here all years have as many.
            var count = MonthsIn(year);
            var whole = (long)Math.Floor((double)(month - 1) / count);
            return (YearOf(year + (double)whole), (int)(month - 1 - whole * count) + 1);
        }

        for (; month < 1; month += MonthsIn(year))
        {
            year = YearOf(year - 1);
        }

        for (; month > MonthsIn(year); year = YearOf(year + 1))
        {
            month -= MonthsIn(year);
        }

        return (year, (int)month);
    }

    private long MonthsBetween(int year, int month, int toYear, int toMonth)
    {
        long count = toMonth - month;
        for (; year < toYear; year++)
        {
            count += MonthsIn(year);
        }

        for (; year > toYear; year--)
        {
            count -= MonthsIn(year - 1);
        }

        return count;
    }

    /// <summary>The day that is some time after another. When the month has no such day, it is the last one, or an error.</summary>
    public int Add(int day, in Length length, bool isStrict)
    {
        var result = (double)day;
        if (length.Years != 0 || length.Months != 0)
        {
            var from = Read(day);
            var year = YearOf(from.Year + (double)length.Years);
            (year, var month) = AddMonths(year, MonthOf(year, from.Code, isStrict) + length.Months);
            var most = LengthOf(year, month);
            result = DayOf(year, month, from.Day <= most ? from.Day : !isStrict ? most : throw Runtime.RangeError($"The month has no day {from.Day}"));
        }

        return Within(result + 7.0 * length.Weeks + length.Days);
    }

    /// <summary>A day, if programs can ask for it.</summary>
    public static int Within(double day) => day is >= FirstDay and <= LastDay ? (int)day : throw Runtime.RangeError("The date is outside what Temporal can have");

    /// <summary>The time between two days. Years and months are only counted if they aren't larger than what is wanted.</summary>
    public Length Until(int from, int to, Unit largest)
    {
        if (largest >= Unit.Week || from == to)
        {
            return largest == Unit.Week ? new(0, 0, (to - from) / 7, (to - from) % 7) : new(0, 0, 0, to - from);
        }

        var (first, last, sign) = (Read(from), Read(to), Math.Sign(to - from));
        bool IsAfter(int year, int month) => (year - last.Year, month - last.Month, first.Day - last.Day) is var (years, months, days) && sign * (years != 0 ? years : months != 0 ? months : days) > 0;
        var years = 0;
        if (largest == Unit.Year && first.Year != last.Year)
        {
            years = last.Year - first.Year;
            var order = first.Code.CompareTo(last.Code) is var codes && codes != 0 ? codes : first.Day - last.Day;
            years -= sign * order > 0 || IsAfter(last.Year, MonthOf(last.Year, first.Code, false)) ? sign : 0;
        }

        var start = first.Year + years;
        var month = MonthOf(start, first.Code, false);
        var months = MonthsBetween(start, month, last.Year, last.Month);
        months -= IsAfter(last.Year, last.Month) ? sign : 0;
        months = sign * Math.Max(0, sign * months);
        var (year, place) = AddMonths(start, month + months);
        return new(years, months, 0, to - DayOf(year, place, Math.Min(first.Day, LengthOf(year, place))));
    }

    private static int Divide(int value, int by) => (int)Math.Floor((double)value / by);

    private sealed class Japanese() : Gregorian("japanese", 'j', 0, new Era("ce", Text: -1, OtherName: "ad"), new Era("bce", Text: -2, OtherName: "bc", IsBackwards: true),
        new Era("meiji", 1868), new Era("taisho", 1912, 1), new Era("showa", 1926, 2), new Era("heisei", 1989, 3), new Era("reiwa", 2019, 4))
    {
        // It was in 1873 that Japan began to use this calendar.
        private static readonly int[] s_starts = [Realm.DayOf(1873, 1, 1), Realm.DayOf(1912, 7, 30), Realm.DayOf(1926, 12, 25), Realm.DayOf(1989, 1, 8), Realm.DayOf(2019, 5, 1)];

        public override bool HasShortEras => true;

        public override Era? EraOf(int day, int year) => Array.FindLastIndex(s_starts, s => day >= s) is >= 0 and var era ? Eras[era + 2] : base.EraOf(day, year);
    }

    private class Gregorian(string name, char kind, int before, params Era[] eras) : Calendar(name, kind)
    {
        private static ReadOnlySpan<byte> Lengths => [31, 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];

        public override IReadOnlyList<Era> Eras => eras;

        public override bool IsLeapYear(int year) => IsLeap(year + before);

        protected override int StartOf(int year) => Realm.DayOf(year + before, 1, 1);

        protected override int YearNear(int day) => Realm.DateOf(day).Year - before;

        protected override int LengthOf(int year, int month) => Lengths[month - 1] + (month == 2 && IsLeapYear(year) ? 1 : 0);

        public override CalendarDay Read(int day) => Realm.DateOf(day) is var (year, month, date) ? new(year - before, month, new(month), date, day - Realm.DayOf(year, 1, 1) + 1) : default;

        public override int DayOf(int year, int month, int day) => Realm.DayOf(year + before, month, day);

        private static bool IsLeap(int year) => year % 4 == 0 && (year % 100 != 0 || year % 400 == 0);
    }

    // There are 12 months with 30 days, and then 5 or 6 days.
    private sealed class Coptic(string name, char kind, int first, params Era[] eras) : Calendar(name, kind)
    {
        public override IReadOnlyList<Era> Eras => eras;

        protected override int StartOf(int year) => first + 365 * (year - 1) + Divide(year, 4);

        protected override int YearNear(int day) => Divide(4 * (day - first), 1461) + 1;

        protected override int LengthOf(int year, int month) => month < 13 ? 30 : IsLeapYear(year) ? 6 : 5;

        public override int MonthsIn(int year) => 13;

        public override bool IsLeapYear(int year) => (year & 3) == 3;

        public override bool HasMonth(MonthCode code) => code is { Number: >= 1 and <= 13, IsLeap: false };
    }

    // It follows the gregorian calendar, and begins on 22 March, or on 21 March in a leap year.
    private sealed class Indian() : Calendar("indian", 's')
    {
        public override IReadOnlyList<Era> Eras { get; } = [new("shaka")];

        public override bool IsLeapYear(int year) => Iso.IsLeapYear(year + 78);

        protected override int StartOf(int year) => Realm.DayOf(year + 78, 3, IsLeapYear(year) ? 21 : 22);

        protected override int YearNear(int day) => Realm.DateOf(day).Year - 78;

        protected override int LengthOf(int year, int month) => month > 6 || month == 1 && !IsLeapYear(year) ? 30 : 31;
    }

    // There are 8 leap years in 33 years. That is right until 2124, when the day that spring begins on is another once.
    private sealed class Persian() : Calendar("persian", 'p')
    {
        private const int First = 1948320 - 2440588;

        public override IReadOnlyList<Era> Eras { get; } = [new("ap")];

        public override bool IsLeapYear(int year) => DaysIn(year) == 366;

        protected override int StartOf(int year) => First + 365 * (year - 1) + Divide(8 * year + 21, 33);

        protected override int YearNear(int day) => (int)Math.Floor((33.0 * (day - First) + 3) / 12053) + 1;

        protected override int LengthOf(int year, int month) => month < 7 ? 31 : month < 12 || IsLeapYear(year) ? 30 : 29;
    }

    // There are 11 leap years in 30 years, and every second month has 30 days.
    private class Islamic(string name, int first) : Calendar(name, 'i')
    {
        public override IReadOnlyList<Era> Eras { get; } = [new("ah"), new("bh", Text: 1, IsBackwards: true)];

        public override bool IsLeapYear(int year) => DaysIn(year) == 355;

        protected override int StartOf(int year) => first + (year - 1) * 354 + Divide(3 + 11 * year, 30);

        protected override int YearNear(int day) => (int)Math.Floor((30.0 * (day - first) + 10646) / 10631);

        protected override int LengthOf(int year, int month) => month % 2 == 1 || month == 12 && StartOf(year + 1) - StartOf(year) == 355 ? 30 : 29;
    }

    // What is used in Saudi Arabia. Somebody has to decide how long the months are, and has done it for the years from 1300 to 1600.
    private sealed class UmmAlQura() : Islamic("islamic-umalqura", -492148)
    {
        private const int First = 1300, Last = 1600;

        // Twelve bits for each year, where the first is 1 when the first month has 30 days.
        private const string Lengths =
            "AAAD54EC96D46EA36CAAD5556A9792BA95D4ADA55CD2D69574AB54B6A5AD4AEA4F51768B6A5AD52D695B49DA4DD26D955AC9B62BAA5B52BA956CAAE92F49762B6956ACABA4BD25D92DC96D54DAA5B52BA55B49B655729754B6A3" +
            "752B6556AAAB52BC95D4ADA55CAAD69574AB94BAA5B52B6A5752768B745B5555A95B49DA4DD26E936AAAD54DB25D52DA95B4ABA55B49B64B715B4AB5A55D25E92EC96D4AE996B4ABA93D49DA4DB2AB94BAA5B52BA95B2AB5555C" +
            "4BD23D91DA95B4AB5A56D2B693B49B6556A9754B6A56CAAD555B29B92BA95D4ADA55AAAB595749764BAA5B52B6A56E4DB25B52B6A5AD2AE92F49764B6A56ACAD655D49DA4DD16D955AA5B52DA95B4AD5956CA6E4AEA4F52B6956" +
            "AAAB54BD25D92EA96D4ADA95B4ABA55B29B54D6A97547693749B5556AA6B52BA8BD46DA35CAAD64DB26B94BAA5B52B695751768B725B52B5655B49DA4ED16D8B6AA6D52DA95D4ADA95B4AB653729762BA95B2AB5555B25D92EC9" +
            "6D2AE956B4ABA55D29D54DAA9B54BAA3B49BA4DAAAAD52DA95D45EA2EC9AD556B26B94BAA5D52DA95B52BA8BB45B92DA95AB4ADA4ED16E8B6A56D535695D4ADA8DD46DA55B29D62BB15B4AB955AAAAE92EC8F5276956AAAD655D" +
            "29D";

        private static readonly int[] s_starts = FindStarts();

        private static int MonthsOf(int year) => int.Parse(Lengths.AsSpan((year - First) * 3, 3), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

        private static int[] FindStarts()
        {
            var starts = new int[Last - First + 2];
            starts[0] = Realm.DayOf(1882, 11, 12);
            for (var i = 1; i < starts.Length; i++)
            {
                starts[i] = starts[i - 1] + 348 + int.PopCount(MonthsOf(First + i - 1));
            }

            return starts;
        }

        protected override int StartOf(int year) => year is >= First and <= Last + 1 ? s_starts[year - First] : base.StartOf(year);

        protected override int LengthOf(int year, int month) => year is >= First and <= Last ? 29 + (MonthsOf(year) >> (12 - month) & 1)
            : month == 12 ? StartOf(year + 1) - StartOf(year) - 325 : base.LengthOf(year, month);
    }

    // The months follow the moon, and a year begins later if it otherwise would begin on a wrong weekday or be too long.
    private sealed class Hebrew() : Calendar("hebrew", 'w')
    {
        private const int First = -1373427 - 719163;

        public override IReadOnlyList<Era> Eras { get; } = [new("am")];

        private static int StartWithoutDelay(int year)
        {
            var months = (long)Math.Floor((235.0 * year - 234) / 19);
            var parts = 12084 + 13753 * months;
            var day = 29 * months + (long)Math.Floor(parts / 25920.0);
            return (int)(((3 * (day + 1)) % 7 + 7) % 7 < 3 ? day + 1 : day);
        }

        protected override int StartOf(int year)
        {
            var (before, start, after) = (StartWithoutDelay(year - 1), StartWithoutDelay(year), StartWithoutDelay(year + 1));
            return First + start + (after - start == 356 ? 2 : start - before == 382 ? 1 : 0);
        }

        protected override int YearNear(int day) => (int)Math.Floor((day - First) / 365.2468) + 1;

        protected override int LeapMonthIn(int year) => ((7 * year + 1) % 19 + 19) % 19 < 7 ? 6 : 0;

        public override int MonthsIn(int year) => LeapMonthIn(year) > 0 ? 13 : 12;

        public override bool HasMonth(MonthCode code) => base.HasMonth(code) || code == new MonthCode(5, true);

        // What happens in the month that is missing happens in the one after it.
        protected override MonthCode Replace(MonthCode code) => code.IsLeap ? new(6) : code;

        protected override int LengthOf(int year, int month) => CodeOf(year, month) switch
        {
            { Number: 2 } => DaysIn(year) % 10 == 5 ? 30 : 29,
            { Number: 3 } => DaysIn(year) % 10 == 3 ? 29 : 30,
            { IsLeap: true } => 30,
            { Number: var number } => number is 1 or 5 or 7 or 9 or 11 ? 30 : 29,
        };
    }

    // The months follow the moon. The winter solstice is always in the eleventh month, and when there are 13 months between two of them, the first
    // that the sun isn't in a new sign in has the number of the one before it.
    private sealed class Chinese(string name, char kind, EastAsianLunisolarCalendar known, int last) : Calendar(name, kind)
    {
        private const double Month = 29.530588853, Year = 365.2425;

        // When there was a new moon and a winter solstice, in the time of China.
        private const double Moon = 10962 + (18 + 14 / 60.0 + 8) / 24, Solstice = 10947 + (7 + 44 / 60.0 + 8) / 24;

        private sealed record YearOfMoons(int[] Starts, int Leap);

        private readonly ConcurrentDictionary<int, YearOfMoons> _years = new();

        private YearOfMoons Find(int year)
        {
            if (_years.TryGetValue(year, out var found))
            {
                return found;
            }

            found = year >= 1900 && year <= last ? Known(year) : Calculate(year);
            if (_years.Count < 5000)
            {
                _years[year] = found;
            }

            return found;
        }

        // These have been looked up, as a calculation would have to be very exact.
        private YearOfMoons Known(int year)
        {
            var starts = new List<int> { Realm.DayOf(1900, 1, 31) };
            var leap = 9;
            if (year > 1900)
            {
                leap = known.GetLeapMonth(year);
                starts[0] = (int)(known.ToDateTime(year, 1, 1, 0, 0, 0, 0) - DateTime.UnixEpoch).TotalDays;
            }

            for (var month = 1; month <= (leap > 0 ? 13 : 12); month++)
            {
                starts.Add(starts[^1] + (year == 1900 ? 29 + (0b0100101101101 >> (13 - month) & 1) : known.GetDaysInMonth(year, month)));
            }

            return new([.. starts], leap);
        }

        private static double MoonBefore(double day) => Math.Floor((day - Moon) / Month);

        private static int DayOfMoon(double number) => (int)Math.Floor(Moon + number * Month);

        // The months from the one with the winter solstice in a year to the next, and which of them that has no number of its own.
        private static (double First, int Count, int Leap) Between(int year)
        {
            static double MoonAtSolstice(int year) => MoonBefore(Math.Floor(Solstice + (year - 1999) * Year) + 1);
            var first = MoonAtSolstice(year);
            var count = (int)(MoonAtSolstice(year + 1) - first);
            for (var i = 1; count == 13 && i < 13; i++)
            {
                // The sun is in a new sign twelve times each year.
                var sign = Math.Ceiling((DayOfMoon(first + i) - Solstice) / (Year / 12));
                if (Math.Floor(Solstice + sign * (Year / 12)) >= DayOfMoon(first + i + 1))
                {
                    return (first, count, i);
                }
            }

            return (first, count, 0);
        }

        private YearOfMoons Calculate(int year)
        {
            var (before, after) = (Between(year - 1), Between(year));
            static double FirstOf((double First, int Count, int Leap) months) => months.First + (months.Leap is 1 or 2 ? 3 : 2);
            var (first, next) = (FirstOf(before), FirstOf(after));
            var leap = before.Leap > 2 ? (int)(before.First + before.Leap - first) + 1 : after.Leap is 1 or 2 ? (int)(after.First + after.Leap - first) + 1 : 0;
            var starts = Enumerable.Range(0, (int)(next - first) + 1).Select(i => DayOfMoon(first + i)).ToArray();
            if (year == 1899 || year == last)
            {
                starts[^1] = StartOf(year + 1);
            }

            if (year == last + 1)
            {
                starts[0] = Find(last).Starts[^1];
            }

            return new(starts, leap);
        }

        protected override int StartOf(int year) => Find(year).Starts[0];

        protected override int YearNear(int day) => Realm.DateOf(day).Year;

        protected override int LengthOf(int year, int month) => Find(year).Starts is var starts ? starts[month] - starts[month - 1] : 0;

        protected override int LeapMonthIn(int year) => Find(year).Leap;

        public override bool HasCycles => true;

        public override int MonthsIn(int year) => Find(year).Starts.Length - 1;

        public override bool HasMonth(MonthCode code) => code.Number is >= 1 and <= 12;
    }
}
