using System.Globalization;

namespace Pageside.Engine;

/// <summary>A way to count years, months and days, such as the one that is usual in Thailand.</summary>
/// <param name="Name">The name that programs know it by, such as buddhist.</param>
/// <param name="Kind">The texts that it has in each language.</param>
internal sealed record Calendar(string Name, char Kind)
{
    private static readonly Calendar[] s_all =
    [
        new("buddhist", 'b'), new("gregory", 'd'), new("islamic-civil", 'i'), new("islamic-tbla", 'i'), new("islamic-umalqura", 'i'), new("iso8601", 'd'), new("japanese", 'j'), new("persian", 'p'), new("roc", 'o'),
    ];

    private static readonly (int Year, int Month, int Day)[] s_japanese = [(1868, 9, 8), (1912, 7, 30), (1926, 12, 25), (1989, 1, 8), (2019, 5, 1)];
    private static readonly UmAlQuraCalendar s_umAlQura = new();

    public static readonly string[] Names = [.. s_all.Select(c => c.Name)];

    /// <summary>Finds a calendar. Nobody can calculate when the moon will be seen, so islamic is the one that is used in Saudi Arabia.</summary>
    public static Calendar? Find(string name) => Array.Find(s_all, c => c.Name == (name is "islamic" or "islamic-rgsa" ? "islamic-umalqura" : name));

    /// <summary>The calendar that is usual in a region.</summary>
    public static Calendar UsualIn(string region) =>
        (Locales.Shared($"calendars/{region}") ?? "").Split(' ').Select(c => c == "gregorian" ? "gregory" : c).Select(Find).FirstOrDefault(c => c is not null) ?? Find("gregory")!;

    /// <summary>What a day in the gregorian calendar is in this one. Months begin with 0, and eras are in the order that languages have names for them.</summary>
    /// <param name="days">How many days it is after 1 January 1970.</param>
    public (int Era, int Year, int Month, int Day) Of(int year, int month, int day, int days)
    {
        switch (Name)
        {
            case "buddhist":
                return (0, year + 543, month, day);
            case "roc":
                return year > 1911 ? (1, year - 1911, month, day) : (0, 1912 - year, month, day);
            case "japanese" when Array.FindLastIndex(s_japanese, e => (year, month + 1, day).CompareTo(e) >= 0) is >= 0 and var era:
                return (era, year - s_japanese[era].Year + 1, month, day);
            case "persian":
                return Persian(days + 2440588 - 1948320);
            case "islamic-umalqura" when DateTime.UnixEpoch.AddDays(Math.Clamp(days, -700000, 2900000)) is var date && date >= s_umAlQura.MinSupportedDateTime && date <= s_umAlQura.MaxSupportedDateTime:
                return (0, s_umAlQura.GetYear(date), s_umAlQura.GetMonth(date) - 1, s_umAlQura.GetDayOfMonth(date));
            case "islamic-civil" or "islamic-tbla" or "islamic-umalqura":
                return Islamic(days + 2440588 - (Name == "islamic-tbla" ? 1948439 : 1948440));
            case "japanese":
                // Before 1868 most languages have no names of their own, so it is as in the gregorian calendar.
                return year > 0 ? (-1, year, month, day) : (-2, 1 - year, month, day);
            default:
                return year > 0 ? (1, year, month, day) : (0, 1 - year, month, day);
        }
    }

    private static int Divide(int value, int by) => (int)Math.Floor((double)value / by);

    // There are 8 leap years in 33 years.
    private static (int, int, int, int) Persian(int days)
    {
        var year = Divide(33 * days + 3, 12053) + 1;
        var day = days - 365 * (year - 1) - Divide(8 * year + 21, 33);
        var month = day < 216 ? day / 31 : (day - 6) / 30;
        return (0, year, month, day - (month < 6 ? month * 31 : month * 30 + 6) + 1);
    }

    // There are 11 leap years in 30 years, and every second month has 30 days.
    private static (int, int, int, int) Islamic(int days)
    {
        var year = Divide(30 * days + 10646, 10631);
        var day = days - (year - 1) * 354 - Divide(3 + 11 * year, 30);
        var month = Math.Min((int)Math.Ceiling((day - 29) / 29.5), 11);
        month = Math.Max(month, 0);
        return (year > 0 ? 0 : 1, year > 0 ? year : 1 - year, month, day - (int)Math.Ceiling(29.5 * month) + 1);
    }
}
