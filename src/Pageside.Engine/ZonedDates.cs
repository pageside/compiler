using System.Numerics;

namespace Pageside.Engine;

// The moments in Temporal, with a zone or without, and what time it is now.
public sealed partial class Realm
{
    private static Int128 EpochFrom(object? value) => Runtime.ToBigInt(value) is var number && BigInteger.Abs(number) <= (BigInteger)Clock.Last ? (Int128)number : throw Runtime.RangeError("The time is outside what Temporal can have");

    private void EpochGetters<T>(JsObject p, Func<T, Int128> find) where T : JsTemporal
    {
        Getter(p, "epochMilliseconds", (self, _) => Runtime.Box((double)Clock.Floor(find(This<T>(self)), 1_000_000)));
        Getter(p, "epochNanoseconds", (self, _) => (BigInteger)find(This<T>(self)));
    }

    private void AddInstant(JsObject temporal)
    {
        (var type, _instantPrototype) = TemporalType(temporal, "Instant", 1, a => NewInstant(EpochFrom(a[0])), (value, _) => ToInstant(value), i => Write(i, null, null));
        var p = _instantPrototype;
        Method(p, "toLocaleString", 0, (self, a) => WriteDate(This<JsInstant>(self), a[0], a[1], "any", "all"));
        EpochGetters<JsInstant>(p, i => i.Time);
        Method(type, "fromEpochMilliseconds", 1, (_, a) => Runtime.ToNumber(a[0]) is var number && double.IsInteger(number) && Math.Abs(number) <= 8.64e15 ? NewInstant((Int128)number * 1_000_000) : throw Runtime.RangeError("Invalid time value"));
        Method(type, "fromEpochNanoseconds", 1, (_, a) => NewInstant(EpochFrom(a[0])));
        Method(type, "compare", 2, (_, a) => Order(ToInstant(a[0]).Time.CompareTo(ToInstant(a[1]).Time)));
        AddAndSubtract<JsInstant>(p, (i, duration, _) => duration.Largest <= Unit.Day ? throw Runtime.RangeError("Days and longer units can't be added to an instant, since it depends on the time zone how long they are")
            : NewInstant(i.Time + duration.Length.Time));
        UntilAndSince(p, ToInstant, (from, to, options) =>
        {
            var (largest, smallest, step, mode) = options(Unit.Hour, Unit.Nanosecond, Unit.Nanosecond, Unit.Second);
            return ToDuration(new Length(0, 0, 0, 0, Clock.Round(to.Time - from.Time, step * (Int128)Clock.LengthOf(smallest), mode)), largest);
        });
        Method(p, "round", 1, (self, a) =>
        {
            var (instant, options) = (This<JsInstant>(self), OptionsOr(a[0], "smallestUnit"));
            var step = RoundingStep(options);
            var mode = RoundingMode(options, "halfExpand");
            var size = Clock.LengthOf(Among(UnitOption(options, "smallestUnit", true), Unit.Hour, Unit.Nanosecond, "smallestUnit"));
            CheckStep(step, Clock.Day / size, true);
            return NewInstant(Clock.Round(instant.Time, step * size, mode, true));
        });
        Method(p, "equals", 1, (self, a) => Runtime.Box(This<JsInstant>(self).Time == ToInstant(a[0]).Time));
        Method(p, "toString", 0, (self, a) =>
        {
            var (instant, options) = (This<JsInstant>(self), TemporalOptions(a[0]));
            var digits = DigitsOption(options);
            var mode = RoundingMode(options, "trunc");
            var smallest = UnitOption(options, "smallestUnit");
            var zone = options?.Get("timeZone");
            var precision = PrecisionOf(digits, mode, smallest);
            return Write(NewInstant(Clock.Round(instant.Time, precision.Step, mode, true)), zone is null ? null : ToZone(zone), precision.Digits);
        });
        Method(p, "toZonedDateTimeISO", 1, (self, a) => NewZonedDateTime(This<JsInstant>(self).Time, ToZone(a[0]), Calendar.Iso));
    }

    private static string Write(JsInstant instant, TimeZone? zone, int? digits) =>
        zone is null ? IsoText.Write(instant.Time, digits) + "Z" : IsoText.Write(Zones.LocalOf(zone, instant.Time), digits) + IsoText.WriteOffset(zone.Offset(instant.Time), true);

    private void AddZonedDateTime(JsObject temporal)
    {
        (var type, _zonedDateTimePrototype) = TemporalType(temporal, "ZonedDateTime", 2, a =>
        {
            var time = EpochFrom(a[0]);
            var zone = ZoneNamed(a[1] as string ?? throw Runtime.TypeError($"{Runtime.Describe(a[1])} is not the name of a time zone"));
            return NewZonedDateTime(time, zone, CalendarArgument(a[2]));
        }, ToZonedDateTime, d => Write(d, new(null, 1, "trunc"), "auto", "auto", "auto"));
        var p = _zonedDateTimePrototype;
        Method(p, "toLocaleString", 0, (self, a) => WriteDate(This<JsZonedDateTime>(self), a[0], a[1]));
        DateGetters<JsZonedDateTime>(p, d => Clock.DayOf(d.Local), Field.Date);
        TimeGetters<JsZonedDateTime>(p, d => Clock.TimeOf(d.Local));
        EpochGetters<JsZonedDateTime>(p, d => d.Time);
        Getter(p, "timeZoneId", (self, _) => This<JsZonedDateTime>(self).Zone.Name);
        Getter(p, "hoursInDay", (self, _) => This<JsZonedDateTime>(self) is var d && Clock.DayOf(d.Local) is var day ? Runtime.Box(ExactSum.Divide(Zones.StartOf(d.Zone, day + 1) - Zones.StartOf(d.Zone, day), Clock.Hour)) : null);
        Getter(p, "offsetNanoseconds", (self, _) => This<JsZonedDateTime>(self) is var d ? Runtime.Box(d.Zone.Offset(d.Time)) : null);
        Getter(p, "offset", (self, _) => This<JsZonedDateTime>(self) is var d ? IsoText.WriteOffset(d.Zone.Offset(d.Time), false) : null);
        Method(type, "compare", 2, (_, a) => Order(ToZonedDateTime(a[0]).Time.CompareTo(ToZonedDateTime(a[1]).Time)));
        Method(p, "with", 1, (self, a) =>
        {
            var date = This<JsZonedDateTime>(self);
            var fields = Changed(date.Calendar, Clock.DayOf(date.Local), Clock.TimeOf(date.Local), a[0], Field.Date | Field.Time | Field.Offset);
            var options = TemporalOptions(a[1]);
            var disambiguation = Disambiguation(options);
            var use = Option(options, "offset", "prefer", "use", "ignore", "reject");
            var isStrict = IsStrict(options);
            var local = Clock.Join(DateFrom(date.Calendar, fields, isStrict), TimeOf(fields, isStrict));
            return NewZonedDateTime(Zones.Resolve(date.Zone, local, (long?)fields[Field.Offset] ?? date.Zone.Offset(date.Time), disambiguation, use, false), date.Zone, date.Calendar);
        });
        Method(p, "withPlainTime", 0, (self, a) =>
        {
            var date = This<JsZonedDateTime>(self);
            var day = Clock.DayOf(date.Local);
            return NewZonedDateTime(a[0] is { } time ? Zones.MomentOf(date.Zone, Clock.WithinLocal(Clock.Join(day, ToPlainTime(time).Time)), "compatible") : Zones.StartOf(date.Zone, day), date.Zone, date.Calendar);
        });
        Method(p, "withTimeZone", 1, (self, a) => This<JsZonedDateTime>(self) is var d ? NewZonedDateTime(d.Time, ToZone(a[0]), d.Calendar) : null);
        Method(p, "withCalendar", 1, (self, a) => This<JsZonedDateTime>(self) is var d ? NewZonedDateTime(d.Time, d.Zone, ToCalendar(a[0])) : null);
        AddAndSubtract<JsZonedDateTime>(p, (d, duration, options) => NewZonedDateTime(Add(d, duration.Length, IsStrict(TemporalOptions(options))), d.Zone, d.Calendar));
        UntilAndSince(p, value => ToZonedDateTime(value), (from, to, options) =>
        {
            var (largest, smallest, step, mode) = options(Unit.Year, Unit.Nanosecond, Unit.Nanosecond, Unit.Hour);
            return largest <= Unit.Day && !from.Zone.IsSame(to.Zone) ? throw Runtime.RangeError("Days and longer units need the time zones to be the same")
                : ToDuration(Length.Between(from.Time, to.Time, from.Calendar, from.Zone, largest, step, smallest, mode), (Unit)Math.Max((int)largest, (int)Unit.Hour));
        });
        Method(p, "round", 1, (self, a) =>
        {
            var date = This<JsZonedDateTime>(self);
            var (step, unit, mode) = RoundOptions(a[0], Unit.Day);
            if (unit != Unit.Day)
            {
                return NewZonedDateTime(Zones.Resolve(date.Zone, RoundLocal(date.Local, step * Clock.LengthOf(unit), mode), date.Zone.Offset(date.Time), "compatible", "prefer", false), date.Zone, date.Calendar);
            }

            var day = Clock.DayOf(date.Local);
            var (start, end) = (Zones.StartOf(date.Zone, day), Zones.StartOf(date.Zone, day + 1));

            // Where the clocks are turned back past midnight, the day goes on after the next one has begun.
            return NewZonedDateTime(start + Clock.Round(Int128.Min(date.Time, end - 1) - start, end - start, mode), date.Zone, date.Calendar);
        });
        Method(p, "equals", 1, (self, a) => Runtime.Box(This<JsZonedDateTime>(self) is var d && ToZonedDateTime(a[0]) is var other && d.Time == other.Time && d.Zone.IsSame(other.Zone) && d.Calendar == other.Calendar));
        Method(p, "toString", 0, (self, a) =>
        {
            var (date, options) = (This<JsZonedDateTime>(self), TemporalOptions(a[0]));
            var calendar = ShowCalendar(options);
            var digits = DigitsOption(options);
            var offset = Option(options, "offset", "auto", "never");
            var mode = RoundingMode(options, "trunc");
            var smallest = UnitOption(options, "smallestUnit");
            var zone = Option(options, "timeZoneName", "auto", "never", "critical");
            return Write(date, PrecisionOf(digits, mode, smallest), calendar, offset, zone);
        });
        Method(p, "startOfDay", 0, (self, _) => This<JsZonedDateTime>(self) is var d ? NewZonedDateTime(Zones.StartOf(d.Zone, Clock.DayOf(d.Local)), d.Zone, d.Calendar) : null);
        Method(p, "getTimeZoneTransition", 1, (self, a) =>
        {
            var (date, options) = (This<JsZonedDateTime>(self), OptionsOr(a[0], "direction"));
            var isNext = options.Get("direction") is not { } given ? throw Runtime.RangeError("The option direction is missing") : OneOf(given, "direction", "next", "previous") == "next";
            return (isNext ? date.Zone.ChangeAfter(date.Time) : date.Zone.ChangeBefore(date.Time)) is { } change && Int128.Abs(change) <= Clock.Last ? NewZonedDateTime(change, date.Zone, date.Calendar) : Null.Value;
        });
        Method(p, "toInstant", 0, (self, _) => NewInstant(This<JsZonedDateTime>(self).Time));
        Method(p, "toPlainDate", 0, (self, _) => This<JsZonedDateTime>(self) is var d ? NewPlainDate(Clock.DayOf(d.Local), d.Calendar) : null);
        Method(p, "toPlainTime", 0, (self, _) => NewPlainTime(Clock.TimeOf(This<JsZonedDateTime>(self).Local)));
        Method(p, "toPlainDateTime", 0, (self, _) => This<JsZonedDateTime>(self) is var d ? NewPlainDateTime(d.Local, d.Calendar) : null);
    }

    private static string Write(JsZonedDateTime date, Precision precision, string calendar, string offset, string zone)
    {
        var time = Clock.Round(date.Time, precision.Step, precision.Mode, true);
        var distance = date.Zone.Offset(time);
        return IsoText.Write(time + distance, precision.Digits) + (offset == "never" ? "" : IsoText.WriteOffset(distance, true))
            + (zone == "never" ? "" : $"[{(zone == "critical" ? "!" : "")}{date.Zone.Name}]") + IsoText.WriteCalendar(date.Calendar, calendar);
    }

    private void AddNow(JsObject temporal)
    {
        var now = new JsObject(ObjectPrototype);
        temporal.Define("Now", now, P.Hidden);
        Tag(now, "Temporal.Now");
        static Int128 Time() => (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * (Int128)100;
        static TimeZone Zone(object? given) => given is null ? TimeZone.Local : ToZone(given);
        static Int128 Local(object? given) => Zones.LocalOf(Zone(given), Time());
        Method(now, "timeZoneId", 0, (_, _) => TimeZone.Local.Name);
        Method(now, "instant", 0, (_, _) => NewInstant(Time()));
        Method(now, "plainDateTimeISO", 0, (_, a) => NewPlainDateTime(Local(a[0]), Calendar.Iso));
        Method(now, "zonedDateTimeISO", 0, (_, a) => Zone(a[0]) is var zone ? NewZonedDateTime(Time(), zone, Calendar.Iso) : null);
        Method(now, "plainDateISO", 0, (_, a) => NewPlainDate(Clock.DayOf(Local(a[0])), Calendar.Iso));
        Method(now, "plainTimeISO", 0, (_, a) => NewPlainTime(Clock.TimeOf(Local(a[0]))));
    }
}
