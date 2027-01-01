using System.Globalization;

namespace Pageside.Engine;

// The dates and times in Temporal that aren't in a zone.
public sealed partial class Realm
{
    private const Field ParsedDate = Field.Year | Field.MonthCode | Field.Day;

    /// <summary>Adds what can be asked about a date, which differs between calendars.</summary>
    private void DateGetters<T>(JsObject p, Func<T, int> find, Field which) where T : JsTemporal
    {
        void Add(string name, Func<Calendar, CalendarDay, int, object?> get) => Getter(p, name, (self, _) =>
        {
            var date = This<T>(self);
            var day = find(date);
            return get(date.Calendar!, date.Calendar!.Read(day), day);
        });
        Getter(p, "calendarId", (self, _) => This<T>(self).Calendar!.Name);
        Add("monthCode", (_, d, _) => d.Code.ToString());
        if ((which & Field.Day) != 0)
        {
            Add("day", (_, d, _) => Runtime.Box(d.Day));
        }

        if ((which & Field.Year) == 0)
        {
            return;
        }

        Add("era", (c, d, day) => c.EraOf(day, d.Year)?.Name);
        Add("eraYear", (c, d, day) => c.EraOf(day, d.Year) is { } era ? Runtime.Box(era.Count(d.Year)) : null);
        Add("year", (_, d, _) => Runtime.Box(d.Year));
        Add("month", (_, d, _) => Runtime.Box(d.Month));
        Add("daysInMonth", (c, d, _) => Runtime.Box(c.DaysIn(d.Year, d.Month)));
        Add("daysInYear", (c, d, _) => Runtime.Box(c.DaysIn(d.Year)));
        Add("monthsInYear", (c, d, _) => Runtime.Box(c.MonthsIn(d.Year)));
        Add("inLeapYear", (c, d, _) => Runtime.Box(c.IsLeapYear(d.Year)));
        if ((which & Field.Day) != 0)
        {
            Add("dayOfWeek", (_, _, day) => Runtime.Box(WeekdayOf(day)));
            Add("dayOfYear", (_, d, _) => Runtime.Box(d.DayOfYear));
            Add("daysInWeek", (_, _, _) => Runtime.Box(7));
            Add("weekOfYear", (c, _, day) => c == Calendar.Iso ? Runtime.Box(WeekOf(day).Week) : null);
            Add("yearOfWeek", (c, _, day) => c == Calendar.Iso ? Runtime.Box(WeekOf(day).Year) : null);
        }
    }

    // Monday is 1.
    private static int WeekdayOf(int day) => ((day + 3) % 7 + 7) % 7 + 1;

    // A week is in the year that its Thursday is in.
    private static (int Week, int Year) WeekOf(int day)
    {
        var thursday = day + 4 - WeekdayOf(day);
        var year = DateOf(thursday).Year;
        return ((thursday - DayOf(year, 1, 1)) / 7 + 1, year);
    }

    private void TimeGetters<T>(JsObject p, Func<T, long> find) where T : JsTemporal
    {
        void Add(string name, long size, int most) => Getter(p, name, (self, _) => Runtime.Box(find(This<T>(self)) / size % most));
        Add("hour", Clock.Hour, 24);
        Add("minute", Clock.Minute, 60);
        Add("second", Clock.Second, 60);
        Add("millisecond", 1_000_000, 1000);
        Add("microsecond", 1000, 1000);
        Add("nanosecond", 1, 1000);
    }

    /// <summary>Adds add and subtract.</summary>
    private void AddAndSubtract<T>(JsObject p, Func<T, JsDuration, object?, object?> add) where T : JsTemporal
    {
        Method(p, "add", 1, (self, a) => add(This<T>(self), ToDuration(a[0]), a[1]));
        Method(p, "subtract", 1, (self, a) => add(This<T>(self), Negated(ToDuration(a[0])), a[1]));
    }

    /// <summary>Adds until and since, which are the same duration with different signs.</summary>
    private void UntilAndSince<T>(JsObject p, Func<object?, T> convert, Func<T, T, Func<Unit, Unit, Unit, Unit, Difference>, JsDuration> find) where T : JsTemporal
    {
        object? Find(object? self, Args a, bool isSince)
        {
            var (from, to) = (This<T>(self), convert(a[0]));
            CheckSame(from.Calendar, to.Calendar);
            var found = find(from, to, (first, last, smallest, largest) => DifferenceOptions(a[1], isSince, first, last, smallest, largest));
            return isSince ? Negated(found) : found;
        }

        Method(p, "until", 1, (self, a) => Find(self, a, false));
        Method(p, "since", 1, (self, a) => Find(self, a, true));
    }

    private static void CheckSame(Calendar? one, Calendar? other)
    {
        if (one != other)
        {
            throw Runtime.RangeError($"Dates in the calendars {one!.Name} and {other!.Name} can't be compared");
        }
    }

    private void AddPlainDate(JsObject temporal)
    {
        (var type, _plainDatePrototype) = TemporalType(temporal, "PlainDate", 3, a =>
        {
            var (year, month, day) = (WholeOf(a[0]), WholeOf(a[1]), WholeOf(a[2]));
            var calendar = CalendarArgument(a[3]);
            return NewPlainDate(DayFrom(year, month, day), calendar);
        }, ToPlainDate, d => Write(d, "auto"));
        var p = _plainDatePrototype;
        Method(p, "toLocaleString", 0, (self, a) => WriteDate(This<JsPlainDate>(self), a[0], a[1], "date", "date"));
        DateGetters<JsPlainDate>(p, d => d.Day, Field.Date);
        Method(type, "compare", 2, (_, a) => Order(ToPlainDate(a[0]).Day - ToPlainDate(a[1]).Day));
        Method(p, "toPlainYearMonth", 0, (self, _) => This<JsPlainDate>(self) is var d ? YearMonthOf(d.Calendar, d.Day) : null);
        Method(p, "toPlainMonthDay", 0, (self, _) => This<JsPlainDate>(self) is var d ? NewPlainMonthDay(MonthDayFrom(d.Calendar, Fields.Of(d.Calendar, d.Day, Field.Day), false), d.Calendar) : null);
        AddAndSubtract<JsPlainDate>(p, (d, duration, options) => NewPlainDate(d.Calendar.Add(d.Day, duration.Length with { Days = (long)(JsDuration.TimeOf(duration.Parts, Unit.Day) / Clock.Day) }, IsStrict(TemporalOptions(options))), d.Calendar));
        Method(p, "with", 1, (self, a) =>
        {
            var date = This<JsPlainDate>(self);
            var fields = Changed(date.Calendar, date.Day, null, a[0], Field.Date);
            return NewPlainDate(DateFrom(date.Calendar, fields, IsStrict(TemporalOptions(a[1]))), date.Calendar);
        });
        Method(p, "withCalendar", 1, (self, a) => NewPlainDate(This<JsPlainDate>(self).Day, ToCalendar(a[0])));
        UntilAndSince(p, value => ToPlainDate(value), (from, to, options) =>
        {
            var (largest, smallest, step, mode) = options(Unit.Year, Unit.Day, Unit.Day, Unit.Day);
            return DatesBetween(from.Day, to.Day, from.Calendar, largest, smallest, step, mode);
        });
        Method(p, "equals", 1, (self, a) => Runtime.Box(This<JsPlainDate>(self) is var d && ToPlainDate(a[0]) is var other && d.Day == other.Day && d.Calendar == other.Calendar));
        Method(p, "toPlainDateTime", 0, (self, a) => This<JsPlainDate>(self) is var d ? NewPlainDateTime(Clock.Join(d.Day, a[0] is { } time ? ToPlainTime(time).Time : 0), d.Calendar) : null);
        Method(p, "toZonedDateTime", 1, (self, a) =>
        {
            var date = This<JsPlainDate>(self);
            var (zone, time) = (a[0] as JsObject)?.Get("timeZone") is { } given ? (ToZone(given), ((JsObject)a[0]!).Get("plainTime")) : (ToZone(a[0]), null);
            var moment = time is null ? Zones.StartOf(zone, date.Day) : Zones.MomentOf(zone, Clock.WithinLocal(Clock.Join(date.Day, ToPlainTime(time).Time)), "compatible");
            return NewZonedDateTime(moment, zone, date.Calendar);
        });
        Method(p, "toString", 0, (self, a) => Write(This<JsPlainDate>(self), ShowCalendar(TemporalOptions(a[0]))));
    }

    private static string Write(JsPlainDate date, string show) => IsoText.WriteDate(date.Day) + IsoText.WriteCalendar(date.Calendar, show);

    private JsPlainYearMonth YearMonthOf(Calendar calendar, int day) => NewPlainYearMonth(YearMonthFrom(calendar, Fields.Of(calendar, day, Field.Year), false), calendar);

    private JsDuration DatesBetween(int from, int to, Calendar calendar, Unit largest, Unit smallest, long step, string mode)
    {
        if (from == to)
        {
            return ToDuration(default(Length), Unit.Day);
        }

        var length = calendar.Until(from, to, largest);
        length = smallest >= Unit.Month && step == 1 && smallest != Unit.Week && (smallest == Unit.Day || length.Weeks == 0 && length.Days == 0) ? length
            : length.Round(Clock.Join(from, 0), Clock.Join(to, 0), new(Clock.Join(from, 0), calendar), largest, step, smallest, mode);
        return ToDuration(length, Unit.Day);
    }

    /// <summary>The fields of a date, where some are changed to what somebody has given.</summary>
    private static Fields Changed(Calendar calendar, int day, long? time, object? given, Field which)
    {
        var part = PartOf(given);
        var fields = Fields.Of(calendar, day, which);
        if (time is { } own)
        {
            fields.With(own);
        }

        fields.Merge(ReadFields(calendar, part, which, null), calendar);
        return fields;
    }

    private void AddPlainDateTime(JsObject temporal)
    {
        (var type, _plainDateTimePrototype) = TemporalType(temporal, "PlainDateTime", 3, a =>
        {
            var (year, month, day) = (WholeOf(a[0]), WholeOf(a[1]), WholeOf(a[2]));
            var time = TimeFrom(a, 3);
            var calendar = CalendarArgument(a[9]);
            return NewPlainDateTime(Clock.Join(DayFrom(year, month, day), time), calendar);
        }, ToPlainDateTime, d => Write(d.Local, d.Calendar, null, "auto"));
        var p = _plainDateTimePrototype;
        Method(p, "toLocaleString", 0, (self, a) => WriteDate(This<JsPlainDateTime>(self), a[0], a[1], "any", "all"));
        DateGetters<JsPlainDateTime>(p, d => Clock.DayOf(d.Local), Field.Date);
        TimeGetters<JsPlainDateTime>(p, d => Clock.TimeOf(d.Local));
        Method(type, "compare", 2, (_, a) => Order(ToPlainDateTime(a[0]).Local.CompareTo(ToPlainDateTime(a[1]).Local)));
        Method(p, "with", 1, (self, a) =>
        {
            var date = This<JsPlainDateTime>(self);
            var fields = Changed(date.Calendar, Clock.DayOf(date.Local), Clock.TimeOf(date.Local), a[0], Field.Date | Field.Time);
            var isStrict = IsStrict(TemporalOptions(a[1]));
            return NewPlainDateTime(Clock.Join(DateFrom(date.Calendar, fields, isStrict), TimeOf(fields, isStrict)), date.Calendar);
        });
        Method(p, "withPlainTime", 0, (self, a) => This<JsPlainDateTime>(self) is var d ? NewPlainDateTime(Clock.Join(Clock.DayOf(d.Local), a[0] is { } time ? ToPlainTime(time).Time : 0), d.Calendar) : null);
        Method(p, "withCalendar", 1, (self, a) => NewPlainDateTime(This<JsPlainDateTime>(self).Local, ToCalendar(a[0])));
        AddAndSubtract<JsPlainDateTime>(p, (d, duration, options) =>
        {
            var isStrict = IsStrict(TemporalOptions(options));
            var time = Clock.TimeOf(d.Local) + JsDuration.TimeOf(duration.Parts, Unit.Day);
            var days = Clock.Floor(time, Clock.Day);
            var day = d.Calendar.Add(Clock.DayOf(d.Local), duration.Length with { Days = (long)days, Time = 0 }, isStrict);
            return NewPlainDateTime(Clock.Join(day, (long)(time - days * Clock.Day)), d.Calendar);
        });
        UntilAndSince(p, value => ToPlainDateTime(value), (from, to, options) =>
        {
            var (largest, smallest, step, mode) = options(Unit.Year, Unit.Nanosecond, Unit.Nanosecond, Unit.Day);
            return ToDuration(Length.Between(from.Local, to.Local, from.Calendar, largest, step, smallest, mode), largest);
        });
        Method(p, "round", 1, (self, a) =>
        {
            var date = This<JsPlainDateTime>(self);
            var (step, unit, mode) = RoundOptions(a[0], Unit.Day);
            return NewPlainDateTime(RoundLocal(date.Local, step * Clock.LengthOf(unit), mode), date.Calendar);
        });
        Method(p, "equals", 1, (self, a) => Runtime.Box(This<JsPlainDateTime>(self) is var d && ToPlainDateTime(a[0]) is var other && d.Local == other.Local && d.Calendar == other.Calendar));
        Method(p, "toString", 0, (self, a) =>
        {
            var (date, options) = (This<JsPlainDateTime>(self), TemporalOptions(a[0]));
            var show = ShowCalendar(options);
            var (digits, step, mode) = PrecisionOptions(options);
            return Write(Clock.WithinLocal(RoundLocal(date.Local, step, mode)), date.Calendar, digits, show);
        });
        Method(p, "toZonedDateTime", 1, (self, a) =>
        {
            var (date, zone) = (This<JsPlainDateTime>(self), ToZone(a[0]));
            return NewZonedDateTime(Zones.MomentOf(zone, date.Local, Disambiguation(TemporalOptions(a[1]))), zone, date.Calendar);
        });
        Method(p, "toPlainDate", 0, (self, _) => This<JsPlainDateTime>(self) is var d ? NewPlainDate(Clock.DayOf(d.Local), d.Calendar) : null);
        Method(p, "toPlainTime", 0, (self, _) => NewPlainTime(Clock.TimeOf(This<JsPlainDateTime>(self).Local)));
    }

    /// <summary>Rounds the time of a day, which can become the next day.</summary>
    private static Int128 RoundLocal(Int128 local, long step, string mode) => Clock.Join(Clock.DayOf(local), 0) + Clock.Round(Clock.TimeOf(local), step, mode);

    private static string Write(Int128 local, Calendar calendar, int? digits, string show) => IsoText.Write(local, digits) + IsoText.WriteCalendar(calendar, show);

    private void AddPlainTime(JsObject temporal)
    {
        (var type, _plainTimePrototype) = TemporalType(temporal, "PlainTime", 0, a => NewPlainTime(TimeFrom(a, 0)), ToPlainTime, t => IsoText.WriteTime(t.Time, null));
        var p = _plainTimePrototype;
        Method(p, "toLocaleString", 0, (self, a) => WriteDate(This<JsPlainTime>(self), a[0], a[1], "time", "time"));
        TimeGetters<JsPlainTime>(p, t => t.Time);
        Method(type, "compare", 2, (_, a) => Order(ToPlainTime(a[0]).Time.CompareTo(ToPlainTime(a[1]).Time)));
        AddAndSubtract<JsPlainTime>(p, (t, duration, _) => NewPlainTime(Clock.TimeOf(t.Time + JsDuration.TimeOf(duration.Parts, Unit.Hour))));
        Method(p, "with", 1, (self, a) =>
        {
            var (time, part) = (This<JsPlainTime>(self), PartOf(a[0]));
            var fields = new Fields().With(time.Time);
            fields.Merge(ReadFields(Calendar.Iso, part, Field.Time, null), Calendar.Iso);
            return NewPlainTime(TimeOf(fields, IsStrict(TemporalOptions(a[1]))));
        });
        UntilAndSince(p, value => ToPlainTime(value), (from, to, options) =>
        {
            var (largest, smallest, step, mode) = options(Unit.Hour, Unit.Nanosecond, Unit.Nanosecond, Unit.Hour);
            return ToDuration(new Length(0, 0, 0, 0, Clock.Round(to.Time - from.Time, step * Clock.LengthOf(smallest), mode)), largest);
        });
        Method(p, "round", 1, (self, a) =>
        {
            var time = This<JsPlainTime>(self);
            var (step, unit, mode) = RoundOptions(a[0], Unit.Hour);
            return NewPlainTime(Clock.TimeOf(RoundLocal(time.Time, step * Clock.LengthOf(unit), mode)));
        });
        Method(p, "equals", 1, (self, a) => Runtime.Box(This<JsPlainTime>(self).Time == ToPlainTime(a[0]).Time));
        Method(p, "toString", 0, (self, a) =>
        {
            var time = This<JsPlainTime>(self);
            var (digits, step, mode) = PrecisionOptions(TemporalOptions(a[0]));
            return IsoText.WriteTime(Clock.TimeOf(RoundLocal(time.Time, step, mode)), digits);
        });
    }

    private void AddPlainYearMonth(JsObject temporal)
    {
        (var type, _plainYearMonthPrototype) = TemporalType(temporal, "PlainYearMonth", 2, a =>
        {
            var (year, month) = (WholeOf(a[0]), WholeOf(a[1]));
            var calendar = CalendarArgument(a[2]);
            return NewPlainYearMonth(DayFrom(year, month, a[3] is { } day ? WholeOf(day) : 1), calendar);
        }, ToPlainYearMonth, d => Write(d, "auto"));
        var p = _plainYearMonthPrototype;
        Method(p, "toLocaleString", 0, (self, a) => WriteDate(This<JsPlainYearMonth>(self), a[0], a[1], "date", "date"));
        DateGetters<JsPlainYearMonth>(p, d => d.Day, Field.YearMonth);
        Method(type, "compare", 2, (_, a) => Order(ToPlainYearMonth(a[0]).Day - ToPlainYearMonth(a[1]).Day));
        Method(p, "with", 1, (self, a) =>
        {
            var month = This<JsPlainYearMonth>(self);
            var fields = Changed(month.Calendar, month.Day, null, a[0], Field.YearMonth);
            return NewPlainYearMonth(YearMonthFrom(month.Calendar, fields, IsStrict(TemporalOptions(a[1]))), month.Calendar);
        });
        AddAndSubtract<JsPlainYearMonth>(p, (m, duration, options) =>
        {
            var isStrict = IsStrict(TemporalOptions(options));
            return duration.Length is { Weeks: 0, Days: 0, Time: var time } length && time == 0 ? YearMonthOf(m.Calendar, m.Calendar.Add(FirstOf(m), length, isStrict))
                : throw Runtime.RangeError("Only years and months can be added to a month");
        });
        UntilAndSince(p, value => ToPlainYearMonth(value), (from, to, options) =>
        {
            var (largest, smallest, step, mode) = options(Unit.Year, Unit.Month, Unit.Month, Unit.Year);
            return from.Day == to.Day ? ToDuration(default(Length), Unit.Day) : DatesBetween(FirstOf(from), FirstOf(to), from.Calendar, largest, smallest, step, mode);
        });
        Method(p, "equals", 1, (self, a) => Runtime.Box(This<JsPlainYearMonth>(self) is var d && ToPlainYearMonth(a[0]) is var other && d.Day == other.Day && d.Calendar == other.Calendar));
        Method(p, "toPlainDate", 1, (self, a) =>
        {
            var (month, given) = (This<JsPlainYearMonth>(self), NeedsObject(a[0]));
            var fields = Fields.Of(month.Calendar, month.Day, Field.Year);
            fields.Merge(ReadFields(month.Calendar, given, Field.Day, 0), month.Calendar);
            return NewPlainDate(DateFrom(month.Calendar, fields, false), month.Calendar);
        });
        Method(p, "toString", 0, (self, a) => Write(This<JsPlainYearMonth>(self), ShowCalendar(TemporalOptions(a[0]))));
    }

    private static JsObject NeedsObject(object? value) => value as JsObject ?? throw Runtime.TypeError($"{Runtime.Describe(value)} is not an object");

    // The first day of the month, which has to be one that there is.
    private static int FirstOf(JsPlainYearMonth month) => month.Calendar.Read(month.Day) is var read ? Calendar.Within(month.Calendar.DayOf(read.Year, read.Month, 1)) : 0;

    private static string Write(JsPlainYearMonth month, string show) => WritePart(month.Day, month.Calendar, show, 0, 3);

    private static string Write(JsPlainMonthDay day, string show) => WritePart(day.Day, day.Calendar, show, 6, 0);

    // The whole date is written for other calendars, since it isn't known otherwise which month it is.
    private static string WritePart(int day, Calendar calendar, string show, int lastLetters, int without)
    {
        var text = IsoText.WriteDate(day);
        text = calendar != Calendar.Iso || show is "always" or "critical" ? text : without > 0 ? text[..^without] : text[(text.Length - lastLetters + 1)..];
        return text + IsoText.WriteCalendar(calendar, show);
    }

    private void AddPlainMonthDay(JsObject temporal)
    {
        (_, _plainMonthDayPrototype) = TemporalType(temporal, "PlainMonthDay", 2, a =>
        {
            var (month, day) = (WholeOf(a[0]), WholeOf(a[1]));
            var calendar = CalendarArgument(a[2]);
            return NewPlainMonthDay(DayFrom(a[3] is { } year ? WholeOf(year) : 1972, month, day), calendar);
        }, ToPlainMonthDay, d => Write(d, "auto"));
        var p = _plainMonthDayPrototype;
        Method(p, "toLocaleString", 0, (self, a) => WriteDate(This<JsPlainMonthDay>(self), a[0], a[1], "date", "date"));
        DateGetters<JsPlainMonthDay>(p, d => d.Day, Field.Day);
        Method(p, "with", 1, (self, a) =>
        {
            var (day, part) = (This<JsPlainMonthDay>(self), PartOf(a[0]));
            var fields = Fields.Of(day.Calendar, day.Day, Field.Day);
            fields.Merge(ReadFields(day.Calendar, part, Field.Date, null), day.Calendar);
            return NewPlainMonthDay(MonthDayFrom(day.Calendar, fields, IsStrict(TemporalOptions(a[1]))), day.Calendar);
        });
        Method(p, "equals", 1, (self, a) => Runtime.Box(This<JsPlainMonthDay>(self) is var d && ToPlainMonthDay(a[0]) is var other && d.Day == other.Day && d.Calendar == other.Calendar));
        Method(p, "toPlainDate", 1, (self, a) =>
        {
            var (day, given) = (This<JsPlainMonthDay>(self), NeedsObject(a[0]));
            var fields = Fields.Of(day.Calendar, day.Day, Field.Day);
            fields.Merge(ReadFields(day.Calendar, given, Field.Year, 0), day.Calendar);
            return NewPlainDate(DateFrom(day.Calendar, fields, false), day.Calendar);
        });
        Method(p, "toString", 0, (self, a) => Write(This<JsPlainMonthDay>(self), ShowCalendar(TemporalOptions(a[0]))));
    }
}
