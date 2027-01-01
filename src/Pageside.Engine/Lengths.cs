namespace Pageside.Engine;

/// <summary>What Temporal counts time in, from the largest.</summary>
internal enum Unit { Auto = -2, None, Year, Month, Week, Day, Hour, Minute, Second, Millisecond, Microsecond, Nanosecond }

/// <summary>Time in nanoseconds: of a day, or since 1 January 1970.</summary>
internal static class Clock
{
    public const long Second = 1_000_000_000, Minute = 60 * Second, Hour = 60 * Minute, Day = 24 * Hour;

    /// <summary>The first and the last moment that programs can ask for.</summary>
    public static readonly Int128 Last = Calendar.LastDay * (Int128)Day, First = -Last;

    /// <summary>How much larger a time has to be than what a duration can have.</summary>
    public static readonly Int128 TooLong = (Int128)Second << 53;

    public static long LengthOf(Unit unit) => unit switch
    {
        Unit.Day => Day, Unit.Hour => Hour, Unit.Minute => Minute, Unit.Second => Second, Unit.Millisecond => 1_000_000, Unit.Microsecond => 1000, _ => 1,
    };

    public static Int128 Floor(Int128 number, Int128 by) => Int128.DivRem(number, by) is var (whole, rest) && rest < 0 ? whole - 1 : whole;

    public static int DayOf(Int128 time) => (int)Floor(time, Day);

    public static long TimeOf(Int128 time) => (long)(time - Floor(time, Day) * Day);

    public static Int128 Join(int day, long time) => day * (Int128)Day + time;

    /// <summary>A moment, if programs can ask for it.</summary>
    public static Int128 Within(Int128 time) => time >= First && time <= Last ? time : throw Runtime.RangeError("The time is outside what Temporal can have");

    /// <summary>A date and a time that isn't in a zone. They can be almost a day before or after the moments that there are.</summary>
    public static Int128 WithinLocal(Int128 time) => time > First - Day && time < Last + Day ? time : throw Runtime.RangeError("The time is outside what Temporal can have");

    /// <summary>Rounds a number to a number of steps.</summary>
    /// <param name="isFromStart">Whether the modes mean earlier and later, as for moments, and not closer to zero and farther away.</param>
    public static Int128 Round(Int128 number, Int128 step, string mode, bool isFromStart = false)
    {
        var isNegative = number < 0 && !isFromStart;
        number = isNegative ? -number : number;
        var whole = Floor(number, step);
        var rest = number - whole * step;
        whole += rest != 0 && Rounding.IsUp(mode, isNegative, (rest * 2).CompareTo(step), Int128.IsEvenInteger(whole)) ? 1 : 0;
        return isNegative ? -whole * step : whole * step;
    }

    public static (int Hour, int Minute, int Second, int Fraction) Split(long time) => ((int)(time / Hour), (int)(time / Minute % 60), (int)(time / Second % 60), (int)(time % Second));
}

/// <summary>An amount of time. Years, months, weeks and days depend on where they begin, and the rest is in nanoseconds.</summary>
internal readonly record struct Length(long Years, long Months, long Weeks, long Days, Int128 Time = default)
{
    public int Sign => this is { Years: 0, Months: 0, Weeks: 0, Days: 0 } ? Int128.Sign(Time) : Math.Sign(Years != 0 ? Years : Months != 0 ? Months : Weeks != 0 ? Weeks : Days);

    public bool HasDates => this is not { Years: 0, Months: 0, Weeks: 0, Days: 0 };

    /// <summary>The same length, with the days as 24 hours each.</summary>
    public Length WithoutDays => this with { Days = 0, Time = Time + Days * (Int128)Clock.Day };

    private long this[Unit unit] => unit switch { Unit.Year => Years, Unit.Month => Months, Unit.Week => Weeks, _ => Days };

    /// <summary>The length where a unit has another number, and what is smaller is gone.</summary>
    private Length With(Unit unit, long number) => unit switch
    {
        Unit.Year => new(number, 0, 0, 0), Unit.Month => new(Years, number, 0, 0), Unit.Week => new(Years, Months, number, 0), _ => new(Years, Months, Weeks, number),
    };

    /// <summary>Where a length begins. Months, and days in a zone, aren't equally long.</summary>
    /// <param name="Local">The date and the time there.</param>
    internal readonly record struct Origin(Int128 Local, Calendar Calendar, TimeZone? Zone = null)
    {
        public int Day => Clock.DayOf(Local);

        public long Time => Clock.TimeOf(Local);

        public Int128 MomentAt(int day) => Zone is null ? Clock.Join(day, Time) : Zones.MomentOf(Zone, Clock.Join(day, Time), "compatible");

        /// <summary>The moment that is some years, months, weeks and days later.</summary>
        public Int128 After(in Length length) => MomentAt(Calendar.Add(Day, length, false));
    }

    // How the standard rounds: what is asked for is between two numbers of a unit, and it is known when both of them are.

    private readonly record struct Nudged(Length Length, Int128 Moment, bool IsWider, double Total = 0);

    private Nudged RoundDate(int sign, Int128 from, Int128 to, in Origin origin, long step, Unit unit, string mode)
    {
        var number = (this[unit] + (unit == Unit.Week ? Days / 7 : 0)) / step * step;
        var (isWider, first) = (false, With(unit, number).HasDates ? origin.After(With(unit, number)) : from);
        var second = origin.After(With(unit, number + step * sign));
        if (unit is Unit.Year or Unit.Month && (sign > 0 ? to < first || to > second : to > first || to < second))
        {
            (isWider, number, first) = (true, number + step * sign, second);
            second = origin.After(With(unit, number + step * sign));
        }

        var (part, all) = (to - first, second - first);
        var total = ExactSum.Divide(number * all + part * step * sign, all);
        var isUp = part == all || part != 0 && Rounding.IsUp(mode, sign < 0, (Int128.Abs(part) * 2).CompareTo(Int128.Abs(all)), number / step % 2 == 0);
        return isUp ? new(With(unit, number + step * sign), second, true, total) : new(With(unit, number), first, isWider, total);
    }

    private Nudged RoundTimeInZone(int sign, in Origin origin, long step, string mode)
    {
        var day = origin.Calendar.Add(origin.Day, this, false);
        var (start, end) = (origin.MomentAt(day), origin.MomentAt(Calendar.Within(day + sign)));
        var time = Clock.Round(Time, step, mode);
        var beyond = time - (end - start);
        if (Int128.Sign(beyond) == -sign)
        {
            return new(this with { Time = time }, start + time, false);
        }

        // It is so late in the day that it is the next one.
        time = Clock.Round(beyond, step, mode);
        return new(this with { Days = Days + sign, Time = time }, end + time, true);
    }

    private Nudged RoundTime(Int128 to, Unit largest, Int128 step, string mode)
    {
        var time = WithoutDays.Time;
        var rounded = Clock.Round(time, step, mode);
        var (days, before) = ((long)(rounded / Clock.Day), (long)(time / Clock.Day));
        var length = largest <= Unit.Day ? this with { Days = days, Time = rounded - days * (Int128)Clock.Day } : this with { Days = 0, Time = rounded };
        return new(length, to + rounded - time, Math.Sign(days - before) == Int128.Sign(time));
    }

    /// <summary>Rounds a length from a moment to another. What gets as large as a larger unit becomes one of them.</summary>
    public Length Round(Int128 from, Int128 to, in Origin origin, Unit largest, long step, Unit smallest, string mode)
    {
        var sign = Sign < 0 ? -1 : 1;
        var hasUnequalDays = origin.Zone is not null && smallest == Unit.Day;
        var nudged = smallest < Unit.Day || hasUnequalDays ? RoundDate(sign, from, to, origin, step, smallest, mode)
            : origin.Zone is not null ? RoundTimeInZone(sign, origin, step * Clock.LengthOf(smallest), mode) : RoundTime(to, largest, step * (Int128)Clock.LengthOf(smallest), mode);
        var length = nudged.Length;
        if (!nudged.IsWider || smallest == Unit.Week)
        {
            return length;
        }

        for (var unit = (Unit)Math.Min((int)smallest, (int)Unit.Day) - 1; unit >= largest && unit >= Unit.Year; unit--)
        {
            if (unit == Unit.Week && largest != Unit.Week)
            {
                continue;
            }

            var wider = length.With(unit, length[unit] + sign);
            if (Int128.Sign(nudged.Moment - origin.After(wider)) == -sign)
            {
                break;
            }

            length = wider;
        }

        return length;
    }

    /// <summary>How much a length from a moment to another is, all in one unit.</summary>
    public double Total(Int128 from, Int128 to, in Origin origin, Unit unit) =>
        unit < Unit.Day || origin.Zone is not null && unit == Unit.Day ? RoundDate(Sign < 0 ? -1 : 1, from, to, origin, 1, unit, "trunc").Total : ExactSum.Divide(WithoutDays.Time, Clock.LengthOf(unit));

    // Differences

    /// <summary>The time between two dates with times that aren't in a zone.</summary>
    public static Length Between(Int128 from, Int128 to, Calendar calendar, Unit largest)
    {
        var (first, last, time) = (Clock.DayOf(from), Clock.DayOf(to), (Int128)(Clock.TimeOf(to) - Clock.TimeOf(from)));
        if (Int128.Sign(time) is not 0 and var sign && sign == first.CompareTo(last))
        {
            (last, time) = (last + sign, time - sign * (Int128)Clock.Day);
        }

        var length = calendar.Until(first, last, (Unit)Math.Min((int)largest, (int)Unit.Day)) with { Time = time };
        return largest > Unit.Day ? length.WithoutDays : length;
    }

    public static Length Between(Int128 from, Int128 to, Calendar calendar, Unit largest, long step, Unit smallest, string mode)
    {
        if (from == to)
        {
            return default;
        }

        var length = Between(Clock.WithinLocal(from), Clock.WithinLocal(to), calendar, largest);
        return smallest == Unit.Nanosecond && step == 1 ? length : length.Round(from, to, new(from, calendar), largest, step, smallest, mode);
    }

    /// <summary>The time between two moments, where a day is the time until the clocks show the same again.</summary>
    public static Length Between(Int128 from, Int128 to, Calendar calendar, TimeZone zone, Unit largest)
    {
        if (from == to)
        {
            return default;
        }

        var origin = new Origin(Zones.LocalOf(zone, from), calendar, zone);
        var end = Zones.LocalOf(zone, to);
        if (origin.Day == Clock.DayOf(end))
        {
            return new(0, 0, 0, 0, to - from);
        }

        var sign = to > from ? 1 : -1;
        for (var less = Int128.Sign(Clock.TimeOf(end) - origin.Time) == -sign ? 1 : 0; ; less++)
        {
            var day = Clock.DayOf(end) - less * sign;
            var time = to - origin.MomentAt(day);
            if (Int128.Sign(time) != -sign)
            {
                return calendar.Until(origin.Day, day, (Unit)Math.Min((int)largest, (int)Unit.Day)) with { Time = time };
            }
        }
    }

    public static Length Between(Int128 from, Int128 to, Calendar calendar, TimeZone zone, Unit largest, long step, Unit smallest, string mode)
    {
        if (largest > Unit.Day)
        {
            return new(0, 0, 0, 0, Clock.Round(to - from, step * (Int128)Clock.LengthOf(smallest), mode));
        }

        var length = Between(from, to, calendar, zone, largest);
        return smallest == Unit.Nanosecond && step == 1 ? length : length.Round(from, to, new(Zones.LocalOf(zone, from), calendar, zone), largest, step, smallest, mode);
    }
}

/// <summary>What the clocks show in a zone, and when they show it.</summary>
internal static class Zones
{
    public static Int128 LocalOf(TimeZone zone, Int128 time) => time + zone.Offset(time);

    /// <summary>When the clocks show a time. They can do it twice, or never.</summary>
    public static Int128 MomentOf(TimeZone zone, Int128 local, string disambiguation) => Choose(zone, MomentsOf(zone, local), local, disambiguation);

    public static List<Int128> MomentsOf(TimeZone zone, Int128 local)
    {
        var moments = zone.MomentsOf(local);
        moments.ForEach(m => Clock.Within(m));
        return moments;
    }

    public static Int128 Choose(TimeZone zone, List<Int128> moments, Int128 local, string disambiguation)
    {
        if (moments.Count == 1)
        {
            return moments[0];
        }

        if (disambiguation == "reject")
        {
            throw Runtime.RangeError($"The clocks in {zone.Name} show that time {(moments.Count == 0 ? "never" : "twice")}");
        }

        if (moments.Count > 0)
        {
            return moments[disambiguation == "later" ? ^1 : 0];
        }

        // The clocks were turned forward past it.
        var turned = zone.Offset(local + Clock.Day) - zone.Offset(local - Clock.Day);
        return disambiguation == "earlier" ? MomentsOf(zone, local - turned)[0] : MomentsOf(zone, local + turned)[^1];
    }

    /// <summary>The first moment of a day. In some zones the clocks have been turned forward at midnight.</summary>
    public static Int128 StartOf(TimeZone zone, int day)
    {
        var local = Clock.Join(day, 0);
        return MomentsOf(zone, local) is [var first, ..] ? first : zone.ChangeAfter(local - Clock.Day)!.Value;
    }

    /// <summary>A moment from a date, a time and how far that is from UTC, where the zone can say something else.</summary>
    /// <param name="offset">What is said about how far it is from UTC, or null.</param>
    /// <param name="use">What to do if the zone says something else.</param>
    /// <param name="isRounded">Whether it can be said in whole minutes, though the zone isn't.</param>
    public static Int128 Resolve(TimeZone zone, Int128 local, long? offset, string disambiguation, string use, bool isRounded)
    {
        if (offset is not { } said || use == "ignore")
        {
            return MomentOf(zone, local, disambiguation);
        }

        if (use == "use")
        {
            return Clock.Within(local - said);
        }

        if (Math.Abs(Clock.DayOf(local)) > Calendar.LastDay)
        {
            throw Runtime.RangeError("The time is outside what Temporal can have");
        }

        var moments = MomentsOf(zone, local);
        foreach (var moment in moments)
        {
            if (local - moment == said || isRounded && Clock.Round(local - moment, Clock.Minute, "halfExpand") == said)
            {
                return moment;
            }
        }

        return use == "reject" ? throw Runtime.RangeError($"The offset is wrong for {zone.Name}") : Choose(zone, moments, local, disambiguation);
    }
}
