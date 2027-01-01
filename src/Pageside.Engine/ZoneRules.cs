using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Pageside.Engine;

/// <summary>
/// When the clocks of a place have changed and will change, to the second. TimeZoneInfo only knows minutes, and the clocks weren't as exact everywhere
/// before there were zones.
/// </summary>
internal sealed class ZoneRules
{
    // All rules are the same again after 400 years, which are whole weeks.
    private const long Cycle = 146097L * 86400;

    private readonly long[] _times;
    private readonly int[] _offsets;

    // After this, a moment is as the one that is some cycles before it.
    private readonly long _end = long.MaxValue;

    private ZoneRules(List<(long Time, int Offset)> changes, string rule)
    {
        if (Rule.Parse(rule) is { } rules)
        {
            var year = Realm.DateOf((int)Math.Max(0, changes[^1].Time / 86400)).Year;
            _end = Realm.DayOf(year + 401, 1, 1) * 86400L;
            for (var i = 0; i <= 400; i++)
            {
                changes.AddRange(rules.In(year + i).Where(c => c.Time > changes[^1].Time));
            }
        }

        // Some changes are only of the name.
        changes = [.. changes.Where((c, i) => i == 0 || c.Offset != changes[i - 1].Offset)];
        (_times, _offsets) = ([.. changes.Select(c => c.Time)], [.. changes.Select(c => c.Offset)]);
    }

    public static ZoneRules Fixed(int seconds) => new([(long.MinValue, seconds)], "");

    /// <summary>Reads the rules from where Linux and macOS have them, or finds out how the system counts.</summary>
    public static ZoneRules Of(IEnumerable<string> names, TimeZoneInfo info)
    {
        var folder = Environment.GetEnvironmentVariable("TZDIR") ?? "/usr/share/zoneinfo";
        foreach (var name in names)
        {
            var path = Path.Combine(folder, name);
            if (!OperatingSystem.IsWindows() && File.Exists(path) && Read(File.ReadAllBytes(path)) is { } rules)
            {
                return rules;
            }
        }

        // No zone has changed twice in a week.
        var changes = new List<(long, int)> { (long.MinValue, OffsetIn(info, -3786825600)) };
        for (var time = -3786825600; time < 4102444800; time += 7 * 86400)
        {
            if (OffsetIn(info, time + 7 * 86400) == changes[^1].Item2)
            {
                continue;
            }

            var (before, after) = (time, time + 7 * 86400);
            while (after - before > 1)
            {
                var between = (before + after) / 2;
                (before, after) = OffsetIn(info, between) == changes[^1].Item2 ? (between, after) : (before, between);
            }

            changes.Add((after, OffsetIn(info, after)));
        }

        return new(changes, "");
    }

    private static int OffsetIn(TimeZoneInfo info, long time) => (int)info.GetUtcOffset(DateTimeOffset.FromUnixTimeSeconds(time)).TotalSeconds;

    // The format is in RFC 9636. The first half is for programs that only know 32 bits.
    private static ZoneRules? Read(ReadOnlySpan<byte> file)
    {
        if (!file.StartsWith("TZif"u8) || file[4] < (byte)'2')
        {
            return null;
        }

        static int Number(ReadOnlySpan<byte> bytes, int index) => BinaryPrimitives.ReadInt32BigEndian(bytes[(20 + index * 4)..]);
        static int SizeOf(ReadOnlySpan<byte> part, int size) => Number(part, 3) * (size + 1) + Number(part, 4) * 6 + Number(part, 5) + Number(part, 2) * (size + 4) + Number(part, 1) + Number(part, 0);
        file = file[(44 + SizeOf(file, 4))..];
        var count = Number(file, 3);
        var kinds = file[(44 + count * 9)..];
        int OffsetOf(ReadOnlySpan<byte> kinds, int kind) => BinaryPrimitives.ReadInt32BigEndian(kinds[(kind * 6)..]);
        var changes = new List<(long, int)> { (long.MinValue, OffsetOf(kinds, 0)) };
        for (var i = 0; i < count; i++)
        {
            changes.Add((BinaryPrimitives.ReadInt64BigEndian(file[(44 + i * 8)..]), OffsetOf(kinds, file[44 + count * 8 + i])));
        }

        return new(changes, Encoding.ASCII.GetString(file[(44 + SizeOf(file, 8))..]).Trim('\n'));
    }

    private int IndexAt(long time) => Array.BinarySearch(_times, time) is >= 0 and var index ? index : ~Array.BinarySearch(_times, time) - 1;

    private (long Time, long Shift) Reduce(long time) => time < _end ? (time, 0) : ((time - _end) / Cycle + 1) * Cycle is var shift ? (time - shift, shift) : default;

    /// <summary>How many seconds the clocks are before those in UTC.</summary>
    public int OffsetAt(long time) => _offsets.Length == 1 ? _offsets[0] : _offsets[IndexAt(Reduce(time).Time)];

    /// <summary>When the clocks change the next time.</summary>
    public long? After(long time)
    {
        var (reduced, shift) = Reduce(time);
        var next = IndexAt(reduced) + 1;
        return next < _times.Length ? _times[next] + shift : _end == long.MaxValue ? null : After(_end) is { } first ? first + shift : null;
    }

    /// <summary>When the clocks changed the last time before a moment.</summary>
    public long? Before(long time)
    {
        var (reduced, shift) = Reduce(time);
        var last = IndexAt(reduced - 1);
        return last > 0 ? _times[last] + shift : null;
    }

    /// <summary>A rule for all years after the last change that is known, such as CET-1CEST,M3.5.0,M10.5.0/3.</summary>
    private sealed record Rule(int Usual, int Summer, string Start, string End)
    {
        public static Rule? Parse(string text)
        {
            if (text.Split(',') is not [var names, var start, var end])
            {
                return null;
            }

            var at = 0;
            SkipName(names, ref at);
            var usual = -ReadTime(names, ref at);
            SkipName(names, ref at);
            return new(usual, at < names.Length ? -ReadTime(names, ref at) : usual + 3600, start, end);
        }

        private static void SkipName(string text, ref int at)
        {
            if (at < text.Length && text[at] == '<')
            {
                at = text.IndexOf('>', at) + 1;
                return;
            }

            while (at < text.Length && char.IsAsciiLetter(text[at]))
            {
                at++;
            }
        }

        private static int ReadTime(string text, ref int at)
        {
            var sign = at < text.Length && text[at] == '-' ? -1 : 1;
            at += at < text.Length && text[at] is '-' or '+' ? 1 : 0;
            var (time, size) = (0, 3600);
            while (at < text.Length && char.IsAsciiDigit(text[at]))
            {
                var start = at;
                while (at < text.Length && char.IsAsciiDigit(text[at]))
                {
                    at++;
                }

                (time, size) = (time + int.Parse(text.AsSpan(start, at - start), CultureInfo.InvariantCulture) * size, size / 60);
                at += at < text.Length && text[at] == ':' ? 1 : 0;
            }

            return sign * time;
        }

        private static long TimeOf(string text, int year)
        {
            var parts = text.Split('/');
            var at = 0;
            var time = parts.Length > 1 ? ReadTime(parts[1], ref at) : 7200;
            var day = parts[0];
            if (day[0] != 'M')
            {
                // A number of days from the beginning of the year. With J, 29 February isn't counted.
                var number = int.Parse(day.AsSpan(day[0] == 'J' ? 1 : 0), CultureInfo.InvariantCulture);
                number = day[0] == 'J' ? number - 1 + (number > 59 && Calendar.Iso.IsLeapYear(year) ? 1 : 0) : number;
                return (Realm.DayOf(year, 1, 1) + number) * 86400L + time;
            }

            // The first to fourth weekday in a month, or the last one.
            var (month, week, weekday) = day[1..].Split('.').Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray() is [var m, var w, var d] ? (m, w, d) : default;
            var first = Realm.DayOf(year, month, 1);
            var found = first + ((weekday - (first + 4)) % 7 + 7) % 7 + (week - 1) * 7;
            return (found >= first + Calendar.Iso.DaysIn(year, month) ? found - 7 : found) * 86400L + time;
        }

        public IEnumerable<(long Time, int Offset)> In(int year) => new[] { (Time: TimeOf(Start, year) - Usual, Summer), (Time: TimeOf(End, year) - Summer, Usual) }.OrderBy(c => c.Time);
    }
}
