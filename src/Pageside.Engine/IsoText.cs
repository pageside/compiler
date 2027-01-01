using System.Globalization;

namespace Pageside.Engine;

/// <summary>A date, a time, or both, that were written as the standard says, such as 2026-12-08T10:15+01:00[Europe/Stockholm][u-ca=gregory].</summary>
/// <param name="Day">How many days it is after 1 January 1970, or null for a time. It can be outside of what programs can ask for.</param>
/// <param name="Time">The nanoseconds of the day, or null if there is no time.</param>
/// <param name="Offset">How many nanoseconds before UTC the time is, if it says so.</param>
/// <param name="IsUtc">Whether there is a Z.</param>
/// <param name="HasSeconds">Whether the distance from UTC is written with seconds.</param>
/// <param name="Zone">The name of the zone, if there is one.</param>
internal sealed record IsoText(int? Day, long? Time, long? Offset, bool IsUtc, bool HasSeconds, string? Zone, string? Calendar)
{
    /// <summary>What a text can be.</summary>
    internal enum Goal { Zoned, DateTime, Instant, Time, MonthDay, YearMonth }

    /// <summary>Reads a text that is something of what is wanted.</summary>
    public static IsoText Parse(string text, params ReadOnlySpan<Goal> goals)
    {
        foreach (var goal in goals)
        {
            var found = goal is Goal.Time or Goal.MonthDay or Goal.YearMonth ? new Reader(text).ReadPart(goal) : null;
            if ((found ?? new Reader(text).ReadWhole(goal)) is { } read)
            {
                return read;
            }
        }

        throw Runtime.RangeError($"Invalid time value: {text}");
    }

    /// <summary>Reads how far something is from UTC, such as +05:30.</summary>
    public static long? ParseOffset(string text) => new Reader(text).ReadOnlyOffset();

    /// <summary>The name of a calendar that is written by itself, or in another text.</summary>
    public static string ParseCalendar(string text) => text != "" && text.Split('-').All(p => p != "" && p.All(char.IsAsciiLetterOrDigit)) && Pageside.Engine.Calendar.Find(text.ToLowerInvariant()) is not null ? text
        : Parse(text, Goal.Zoned, Goal.DateTime, Goal.Instant, Goal.Time, Goal.MonthDay, Goal.YearMonth).Calendar ?? "iso8601";

    /// <summary>Whether a text can be the name of a zone, though there may be no such zone.</summary>
    public static bool IsZone(string text) => new Reader(text).ReadZone(text.Length);

    private ref struct Reader(string text)
    {
        private int _at;

        private readonly char Next => _at < text.Length ? text[_at] : '\0';

        private bool Skip(char c)
        {
            if (Next != c)
            {
                return false;
            }

            _at++;
            return true;
        }

        private bool ReadNumber(int length, int least, int most, out int number)
        {
            number = 0;
            if (_at + length > text.Length || text.AsSpan(_at, length).ContainsAnyExceptInRange('0', '9'))
            {
                return false;
            }

            number = int.Parse(text.AsSpan(_at, length), CultureInfo.InvariantCulture);
            _at += length;
            return number >= least && number <= most;
        }

        private bool ReadYear(out int year)
        {
            var sign = Next;
            if (sign is '+' or '-')
            {
                _at++;
                var isRead = ReadNumber(6, 0, 999999, out year);
                year = sign == '-' ? -year : year;
                return isRead && (sign == '+' || year != 0);
            }

            return ReadNumber(4, 0, 9999, out year);
        }

        private bool ReadDate(out int day)
        {
            day = 0;
            if (!ReadYear(out var year))
            {
                return false;
            }

            var hasDashes = Skip('-');
            if (!ReadNumber(2, 1, 12, out var month) || Skip('-') != hasDashes || !ReadNumber(2, 1, Pageside.Engine.Calendar.Iso.DaysIn(year, month), out var date))
            {
                return false;
            }

            day = Realm.DayOf(year, month, date);
            return true;
        }

        private bool ReadFraction(out int nanoseconds)
        {
            nanoseconds = 0;
            if (Next is not ('.' or ','))
            {
                return true;
            }

            var start = ++_at;
            while (char.IsAsciiDigit(Next))
            {
                _at++;
            }

            var digits = text[start.._at];
            nanoseconds = digits.Length is > 0 and < 10 ? int.Parse(digits.PadRight(9, '0'), CultureInfo.InvariantCulture) : 0;
            return digits.Length is > 0 and < 10;
        }

        private bool ReadTime(int mostSeconds, out long time, out bool hasSeconds)
        {
            (time, hasSeconds) = (0, false);
            if (!ReadNumber(2, 0, 23, out var hour))
            {
                return false;
            }

            time = hour * Clock.Hour;
            var hasColons = Skip(':');
            if (!hasColons && !char.IsAsciiDigit(Next))
            {
                return true;
            }

            if (!ReadNumber(2, 0, 59, out var minute))
            {
                return false;
            }

            time += minute * Clock.Minute;
            if (hasColons ? !Skip(':') : !char.IsAsciiDigit(Next))
            {
                return true;
            }

            hasSeconds = true;
            if (!ReadNumber(2, 0, mostSeconds, out var second) || !ReadFraction(out var rest))
            {
                return false;
            }

            time += Math.Min(second, 59) * Clock.Second + rest;
            return true;
        }

        private bool ReadOffset(out long offset, out bool hasSeconds)
        {
            var isBehind = Next == '-';
            _at++;
            var isRead = ReadTime(59, out offset, out hasSeconds);
            offset = isBehind ? -offset : offset;
            return isRead;
        }

        public long? ReadOnlyOffset() => Next is '+' or '-' && ReadOffset(out var offset, out _) && _at == text.Length ? offset : null;

        // Such as Europe/Stockholm or +01:00, until some place in the text.
        public bool ReadZone(int end)
        {
            if (Next is '+' or '-')
            {
                return ReadOffset(out _, out var hasSeconds) && !hasSeconds && _at == end;
            }

            var isFirst = true;
            for (; _at < end; _at++)
            {
                if (Next is '/' ? isFirst : !(char.IsAsciiLetter(Next) || Next is '.' or '_' || !isFirst && (char.IsAsciiDigit(Next) || Next is '-' or '+')))
                {
                    return false;
                }

                isFirst = Next == '/';
            }

            return !isFirst;
        }

        // What is in brackets. The first can be a zone, and the rest have keys. Those with ! have to be understood.
        private bool ReadNotes(out string? zone, out string? calendar)
        {
            (zone, calendar) = (null, null);
            var isStrict = false;
            for (var isFirst = true; Skip('['); isFirst = false)
            {
                var isImportant = Skip('!');
                var end = text.IndexOf(']', _at);
                if (end < 0)
                {
                    return false;
                }

                var start = _at;
                var note = text[start..end];
                var equals = note.IndexOf('=');
                if (equals < 0)
                {
                    if (!isFirst || !ReadZone(end))
                    {
                        return false;
                    }

                    zone = note;
                }
                else
                {
                    var (key, value) = (note[..equals], note[(equals + 1)..]);
                    if (key == "" || !(char.IsAsciiLetterLower(key[0]) || key[0] == '_') || !key.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '-') || !value.Split('-').All(p => p != "" && p.All(char.IsAsciiLetterOrDigit)))
                    {
                        return false;
                    }

                    if (key != "u-ca" ? isImportant : calendar is not null && (isImportant || isStrict))
                    {
                        throw Runtime.RangeError($"Invalid annotation in {text}");
                    }

                    (isStrict, calendar) = key == "u-ca" && calendar is null ? (isImportant, value) : (isStrict, calendar);
                }

                _at = end + 1;
            }

            return _at == text.Length;
        }

        public IsoText? ReadWhole(Goal goal)
        {
            if (!ReadDate(out var day))
            {
                return null;
            }

            var (time, offset, isUtc, hasSeconds) = ((long?)null, (long?)null, false, false);
            if (Next is 'T' or 't' or ' ')
            {
                _at++;
                if (!ReadTime(60, out var read, out _))
                {
                    return null;
                }

                time = read;
                if (Next is 'Z' or 'z')
                {
                    _at++;
                    isUtc = true;
                }
                else if (Next is '+' or '-')
                {
                    if (!ReadOffset(out var distance, out hasSeconds))
                    {
                        return null;
                    }

                    offset = distance;
                }
            }

            var isAllowed = goal switch
            {
                Goal.Zoned => true,
                Goal.Instant => time is not null && (isUtc || offset is not null),
                Goal.Time => time is not null && !isUtc,
                _ => !isUtc,
            };
            return isAllowed && ReadNotes(out var zone, out var calendar) && (goal != Goal.Zoned || zone is not null) ? new(day, time, offset, isUtc, hasSeconds, zone, calendar) : null;
        }

        /// <summary>Reads a time, a month or a day in a year by itself.</summary>
        public IsoText? ReadPart(Goal goal)
        {
            var (day, time, offset, hasSeconds) = ((int?)null, (long?)null, (long?)null, false);
            if (goal == Goal.Time)
            {
                var hasLetter = Next is 'T' or 't';
                _at += hasLetter ? 1 : 0;
                if (!ReadTime(60, out var read, out _))
                {
                    return null;
                }

                time = read;
                if (Next is '+' or '-')
                {
                    if (!ReadOffset(out var distance, out hasSeconds))
                    {
                        return null;
                    }

                    offset = distance;
                }

                // Such as 2026-12 or 12-08, which aren't times.
                if (!hasLetter && (new Reader(text[.._at]).ReadMonthDay(out _) || new Reader(text[.._at]).ReadYearMonth(out _)))
                {
                    return null;
                }
            }
            else if (goal == Goal.MonthDay ? ReadMonthDay(out var read) : ReadYearMonth(out read))
            {
                day = read;
            }
            else
            {
                return null;
            }

            return !ReadNotes(out var zone, out var calendar) ? null
                : day is null || calendar is null || calendar.Equals("iso8601", StringComparison.OrdinalIgnoreCase) ? new(day, time, offset, false, hasSeconds, zone, calendar)
                : throw Runtime.RangeError($"{text} needs a whole date for the calendar {calendar}");
        }

        private bool ReadMonthDay(out int day)
        {
            day = 0;
            if (Skip('-') && !Skip('-') || !ReadNumber(2, 1, 12, out var month))
            {
                return false;
            }

            Skip('-');
            if (!ReadNumber(2, 1, Pageside.Engine.Calendar.Iso.DaysIn(1972, month), out var date) || Next is not ('[' or '\0'))
            {
                return false;
            }

            day = Realm.DayOf(1972, month, date);
            return true;
        }

        private bool ReadYearMonth(out int day)
        {
            day = 0;
            if (!ReadYear(out var year))
            {
                return false;
            }

            Skip('-');
            if (!ReadNumber(2, 1, 12, out var month) || Next is not ('[' or '\0'))
            {
                return false;
            }

            day = Realm.DayOf(year, month, 1);
            return true;
        }
    }

    // Writing

    private static string Pad(int number, int length = 2) => number.ToString(CultureInfo.InvariantCulture).PadLeft(length, '0');

    public static string WriteYear(int year) => year is >= 0 and <= 9999 ? Pad(year, 4) : (year < 0 ? "-" : "+") + Pad(Math.Abs(year), 6);

    public static string WriteDate(int day) => Realm.DateOf(day) is var (year, month, date) ? $"{WriteYear(year)}-{Pad(month)}-{Pad(date)}" : "";

    /// <summary>A part of a second, with some digits, or with those that it needs when it is null.</summary>
    public static string WriteFraction(int nanoseconds, int? digits) =>
        digits == 0 || digits is null && nanoseconds == 0 ? "" : "." + (digits is { } count ? Pad(nanoseconds, 9)[..count] : Pad(nanoseconds, 9).TrimEnd('0'));

    /// <summary>A time. With -1 digits there are no seconds at all.</summary>
    public static string WriteTime(long time, int? digits) =>
        Clock.Split(time) is var (hour, minute, second, rest) ? $"{Pad(hour)}:{Pad(minute)}{(digits < 0 ? "" : $":{Pad(second)}{WriteFraction(rest, digits)}")}" : "";

    public static string Write(Int128 local, int? digits) => $"{WriteDate(Clock.DayOf(local))}T{WriteTime(Clock.TimeOf(local), digits)}";

    public static string WriteOffset(long offset, bool isRounded)
    {
        offset = isRounded ? (long)Clock.Round(offset, Clock.Minute, "halfExpand") : offset;
        return (offset < 0 ? "-" : "+") + WriteTime(Math.Abs(offset), offset % Clock.Minute == 0 ? -1 : null);
    }

    /// <summary>The calendar in brackets, when it isn't the usual one or when that is asked for.</summary>
    public static string WriteCalendar(Calendar calendar, string show) => show == "never" || show == "auto" && calendar == Pageside.Engine.Calendar.Iso ? "" : $"[{(show == "critical" ? "!" : "")}u-ca={calendar.Name}]";
}
