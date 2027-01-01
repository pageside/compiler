using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;

namespace Pageside.Engine;

/// <summary>A place's time: how far it is from UTC at some moment, and what it is called.</summary>
internal sealed class TimeZone
{
    // All names that zones have, and those that CLDR knows them by.
    private static readonly FrozenDictionary<string, (string Name, string Key)> s_names = Names().DistinctBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
        .ToFrozenDictionary(n => n.Name, StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, TimeZone> s_zones = new();
    private readonly TimeZoneInfo? _info;
    private readonly string _key;
    private readonly ZoneRules _rules;

    private TimeZone(string name, string key, TimeZoneInfo? info, ZoneRules rules)
    {
        (Name, _key, _info, _rules) = (name, key, info, rules);
    }

    public string Name { get; }

    private static IEnumerable<(string Name, string Key)> Names() => Locales.SharedWith("names/").SelectMany(z => NamesIn(z.Value).Append(z.Key).Select(name => (name, z.Key)));

    private static string[] NamesIn(string others) => others.Split('=')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The names that zones have now.</summary>
    public static IEnumerable<string> All => Locales.SharedWith("names/").Where(z => z.Key.Contains('/') && z.Key is not ("Etc/UTC" or "Etc/GMT" or "Etc/Unknown")).Select(z => z.Value.IndexOf('=') is >= 0 and var at ? z.Value[(at + 1)..] : z.Key)
        .Append("UTC").Order(StringComparer.Ordinal);

    /// <summary>Finds a zone by its name, or by how far it is from UTC, such as +05:30.</summary>
    public static TimeZone? Find(string name)
    {
        if (s_zones.TryGetValue(name, out var zone))
        {
            return zone;
        }

        if (name.StartsWith('+') || name.StartsWith('-'))
        {
            var digits = name[1..];
            if (digits.Length == 5 && digits[2] == ':')
            {
                digits = digits.Remove(2, 1);
            }

            if (digits.Length is not (2 or 4) || !digits.All(char.IsAsciiDigit) || name.Length == 6 && name[3] != ':')
            {
                return null;
            }

            var (hours, minutes) = (int.Parse(digits.AsSpan(0, 2), CultureInfo.InvariantCulture), digits.Length == 4 ? int.Parse(digits.AsSpan(2), CultureInfo.InvariantCulture) : 0);
            if (hours > 23 || minutes > 59)
            {
                return null;
            }

            var all = (hours * 60 + minutes) * (name[0] == '-' ? -1 : 1);
            name = $"{(all < 0 ? '-' : '+')}{hours:00}:{minutes:00}";
            return s_zones.GetOrAdd(name, new TimeZone(name, "", null, ZoneRules.Fixed(all * 60)));
        }

        if (!s_names.TryGetValue(name, out var names))
        {
            return null;
        }

        var isUtc = names.Key is "Etc/UTC" or "Etc/GMT";
        names.Key = isUtc ? "Etc/UTC" : names.Key;
        TimeZoneInfo? info = null;
        // Ubuntu only has the new names, such as Asia/Kolkata, if tzdata-legacy isn't installed. Chrome says Asia/Calcutta.
        var same = NamesIn(Locales.Shared($"names/{names.Key}") ?? "").Prepend(names.Name).Prepend(names.Key).ToList();
        if (!isUtc && !same.Exists(n => TimeZoneInfo.TryFindSystemTimeZoneById(n, out info)))
        {
            return null;
        }

        return s_zones.GetOrAdd(names.Name, new TimeZone(names.Name, names.Key, isUtc ? TimeZoneInfo.Utc : info!, isUtc ? ZoneRules.Fixed(0) : ZoneRules.Of(same, info!)));
    }

    /// <summary>Whether it is a place, and not only a distance from UTC.</summary>
    public bool IsPlace => _key != "";

    /// <summary>Whether another zone is the same, though it can have another name.</summary>
    public bool IsSame(TimeZone other) => this == other || IsPlace && _key == other._key;

    /// <summary>The zone that the computer is in.</summary>
    public static TimeZone Local => (Find(TimeZoneInfo.Local.Id) ?? (TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var name) ? Find(name) : null)) is { _key: not "Etc/UTC" } zone ? zone : Find("UTC")!;

    private static DateTimeOffset MomentOf(double time) => DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Clamp(time, -62135596800000 + 86400000, 253402300799999 - 86400000));

    /// <summary>How many milliseconds the clocks are before those in UTC.</summary>
    public double Offset(double time) => _rules.OffsetAt((long)Math.Floor(time / 1000)) * 1000.0;

    private static long SecondOf(Int128 time) => (long)Clock.Floor(time, Clock.Second);

    /// <summary>How many nanoseconds the clocks are before those in UTC.</summary>
    public long Offset(Int128 time) => _rules.OffsetAt(SecondOf(time)) * Clock.Second;

    /// <summary>When the clocks change the next time, or changed the last time.</summary>
    public Int128? ChangeAfter(Int128 time) => _rules.After(SecondOf(time)) is { } change ? change * (Int128)Clock.Second : null;

    public Int128? ChangeBefore(Int128 time) => _rules.Before(SecondOf(time + Clock.Second - 1)) is { } change ? change * (Int128)Clock.Second : null;

    /// <summary>The moments when the clocks show a time. There are two when they have been turned back, and none when they have been turned forward.</summary>
    public List<Int128> MomentsOf(Int128 local)
    {
        var (before, after) = (local - Offset(local - Clock.Day), local - Offset(local + Clock.Day));
        List<Int128> found = before == after ? [before] : [before, after];
        found.RemoveAll(m => m + Offset(m) != local);
        found.Sort();
        return found;
    }

    private bool IsSummer(double time) => _info is not null && (_key == "Europe/Dublin" ? Offset(time) > 0 : _info.IsDaylightSavingTime(MomentOf(time)));

    // Zones that have the same time have a name together, such as Europe_Central. It can be another at another time.
    private string? Group(double time)
    {
        // Nothing is the time in Greenwich too, and is called that.
        foreach (var part in Locales.Shared($"zone/{(Name == "+00:00" ? "Africa/Abidjan" : _key)}")?.Split(';') ?? [])
        {
            if (part.Split(',') is [var name, var from, var to] && (from == "" || time >= Parse(from)) && (to == "" || time < Parse(to)))
            {
                return name;
            }
        }

        return null;

        static double Parse(string text) => new DateTimeOffset(DateTime.ParseExact(text, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), TimeSpan.Zero).ToUnixTimeMilliseconds();
    }

    /// <summary>The name of the zone, as the letter in a pattern wants it.</summary>
    public string Write(LocaleTexts locale, double time, char letter, int length, Func<string, string> localize)
    {
        var width = length >= 4 ? 'l' : 's';
        if (letter == 'O')
        {
            return Distance(locale, time, width == 'l', localize);
        }

        var isSummer = IsSummer(time);
        var kind = letter == 'v' ? 'g' : isSummer ? 'd' : 's';
        var group = Group(time);
        string? Find(char kind) => _key == "" && group is null ? null : (locale.Get('z', $"{_key}/{width}/{kind}") ?? (group is null ? null : locale.Get('z', $"{group}/{width}/{kind}"))) is { Length: > 0 } name ? name : null;
        var found = Find(kind);
        if (letter == 'v')
        {
            // Where the clocks never change, it is the usual time.
            found = found is not null && locale.Get('z', $"{_key}/{width}/{kind}") is { Length: > 0 } || HasSummer(time) ? found : Find('s') is { } usual && !string.Equals(usual, found, StringComparison.OrdinalIgnoreCase) ? usual : found;
            found = _key == "Etc/UTC" ? null : found ?? Place(locale);
        }

        return found ?? Distance(locale, time, width == 'l', localize);
    }

    private bool HasSummer(double time) => _info is not null && Enumerable.Range(-6, 13).Any(m => IsSummer(time + m * 30 * 86400000.0));

    // Such as Sweden Time.
    private string? Place(LocaleTexts locale)
    {
        if (_key == "" || _key.StartsWith("Etc/", StringComparison.Ordinal))
        {
            return null;
        }

        var region = RegionOf(_key);
        var place = region is not null && (In(region).Count == 1 || Locales.Shared($"primary/{region}") == _key) ? locale.Get('x', $"r/{region}") : null;
        return (locale.Get('z', "region") ?? "{0}").Replace("{0}", place ?? locale.Get('z', _key) ?? _key[(_key.LastIndexOf('/') + 1)..].Replace('_', ' '));
    }

    private static readonly FrozenDictionary<string, string> s_regions = Locales.SharedWith("where/").ToFrozenDictionary(p => p.Key, p => p.Value);

    private static string? RegionOf(string key) => s_regions.GetValueOrDefault(key);

    /// <summary>The names of the zones in a country.</summary>
    public static List<string> In(string region) => [.. s_regions.Where(r => r.Value == region).Select(r => r.Key).Order(StringComparer.Ordinal)];

    // Such as GMT+1 or GMT+01:00.
    private string Distance(LocaleTexts locale, double time, bool isLong, Func<string, string> localize)
    {
        var offset = TimeSpan.FromMilliseconds(Offset(time));
        var parts = (locale.Get('z', "hours") ?? "+HH:mm;-HH:mm").Split(';');
        var pattern = parts[offset < TimeSpan.Zero ? 1 : 0];
        offset = offset.Duration();
        var (hours, minutes) = ((offset.Days * 24 + offset.Hours).ToString(CultureInfo.InvariantCulture), offset.Minutes.ToString("00", CultureInfo.InvariantCulture));
        var start = pattern.IndexOf('H');
        var end = pattern.LastIndexOf('H') + 1;
        var separator = pattern[end..pattern.IndexOf('m')];
        var text = pattern[..start] + localize(isLong ? hours.PadLeft(2, '0') : hours) + (isLong || offset.Minutes != 0 ? separator + localize(minutes) : "")
            + (offset.Seconds != 0 ? separator + localize(offset.Seconds.ToString("00", CultureInfo.InvariantCulture)) : "") + pattern[(pattern.LastIndexOf('m') + 1)..];
        return (locale.Get('z', "gmt") ?? "GMT{0}").Replace("{0}", text);
    }
}

/// <summary>Whether hours go to 12 or to 24.</summary>
internal static class HourCycles
{
    /// <summary>What is usual, such as h23, by the letter that patterns have for it.</summary>
    public static string Usual(LocaleTexts locale, string region) =>
        (Locales.Shared($"hours/{locale.Language}-{region}") ?? Locales.Shared($"hours/{region}") ?? Locales.Shared("hours/001") ?? "H").Split(' ')[0] switch { "h" => "h12", "K" => "h11", "k" => "h24", _ => "h23" };

    public static char LetterOf(string cycle) => cycle switch { "h11" => 'K', "h12" => 'h', "h24" => 'k', _ => 'H' };

    public static string? Of(char letter) => letter switch { 'K' => "h11", 'h' => "h12", 'k' => "h24", 'H' => "h23", _ => null };
}
