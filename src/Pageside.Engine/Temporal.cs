using System.Numerics;

namespace Pageside.Engine;

/// <summary>What the types in Temporal have together.</summary>
internal abstract class JsTemporal(JsObject proto) : JsObject(proto)
{
    /// <summary>The calendar, for those that have one.</summary>
    public virtual Calendar? Calendar => null;
}

/// <summary>Time in ten units, from years to nanoseconds. None of them has another sign than the others.</summary>
internal sealed class JsDuration(JsObject proto, double[] parts) : JsTemporal(proto)
{
    public double[] Parts => parts;

    public double this[Unit unit] => parts[(int)unit];

    public int Sign => Math.Sign(parts.FirstOrDefault(p => p != 0));

    public bool IsZero => Sign == 0;

    /// <summary>The largest unit that there is something of.</summary>
    public Unit Largest => (Unit)(System.Array.FindIndex(parts, p => p != 0) is >= 0 and var first ? first : (int)Unit.Nanosecond);

    public Length Length => new((long)parts[0], (long)parts[1], (long)parts[2], (long)parts[3], TimeOf(parts, Unit.Hour));

    /// <summary>What the units from one of them are in nanoseconds.</summary>
    public static Int128 TimeOf(double[] parts, Unit first)
    {
        Int128 time = 0;
        for (var unit = first; unit <= Unit.Nanosecond; unit++)
        {
            time += (Int128)parts[(int)unit] * Clock.LengthOf(unit);
        }

        return time;
    }
}

internal sealed class JsInstant(JsObject proto, Int128 time) : JsTemporal(proto)
{
    public Int128 Time => time;
}

internal sealed class JsPlainTime(JsObject proto, long time) : JsTemporal(proto)
{
    public long Time => time;
}

internal sealed class JsPlainDate(JsObject proto, int day, Calendar calendar) : JsTemporal(proto)
{
    public int Day => day;

    public override Calendar Calendar => calendar;
}

internal sealed class JsPlainDateTime(JsObject proto, Int128 local, Calendar calendar) : JsTemporal(proto)
{
    public Int128 Local => local;

    public override Calendar Calendar => calendar;
}

/// <summary>A month in a year. The day is the first one of it in the calendar.</summary>
internal sealed class JsPlainYearMonth(JsObject proto, int day, Calendar calendar) : JsTemporal(proto)
{
    public int Day => day;

    public override Calendar Calendar => calendar;
}

/// <summary>A day in any year. The day is in a year that has it.</summary>
internal sealed class JsPlainMonthDay(JsObject proto, int day, Calendar calendar) : JsTemporal(proto)
{
    public int Day => day;

    public override Calendar Calendar => calendar;
}

internal sealed class JsZonedDateTime(JsObject proto, Int128 time, TimeZone zone, Calendar calendar) : JsTemporal(proto)
{
    public Int128 Time => time;

    public TimeZone Zone => zone;

    public override Calendar Calendar => calendar;

    /// <summary>What the clocks show there.</summary>
    public Int128 Local { get; } = Zones.LocalOf(zone, time);
}

// https://tc39.es/proposal-temporal/. What a method does first and last can be seen by the script, so options and fields are read in the order that the
// standard has, which mostly is that of the alphabet.
public sealed partial class Realm
{
    private JsObject _durationPrototype = null!, _instantPrototype = null!, _plainTimePrototype = null!, _plainDatePrototype = null!, _plainDateTimePrototype = null!, _plainYearMonthPrototype = null!,
        _plainMonthDayPrototype = null!, _zonedDateTimePrototype = null!;

    private void AddTemporal()
    {
        var temporal = new JsLate(ObjectPrototype, temporal =>
        {
            Tag(temporal, "Temporal");
            AddInstant(temporal);
            AddPlainDateTime(temporal);
            AddPlainDate(temporal);
            AddPlainTime(temporal);
            AddPlainYearMonth(temporal);
            AddPlainMonthDay(temporal);
            AddDuration(temporal);
            AddZonedDateTime(temporal);
            AddNow(temporal);
        });
        Global.Define("Temporal", temporal, P.Hidden);
        Method(DatePrototype, "toTemporalInstant", 0, (self, _) =>
        {
            var time = self is JsDate date ? date.Time : throw Runtime.TypeError("this is not a Date object.");
            temporal.Fill();
            return double.IsNaN(time) ? throw Runtime.RangeError("Invalid time value") : NewInstant((Int128)time * 1_000_000);
        });
    }

    /// <summary>Adds a type, with what all types in Temporal have.</summary>
    private (JsFunction Type, JsObject Prototype) TemporalType<T>(JsObject temporal, string name, int length, Func<Args, T> make, Func<object?, object?, T> from, Func<T, string> write) where T : JsTemporal
    {
        var p = new JsObject(ObjectPrototype);
        var type = new NativeFunction(this, name, length, (_, _) => throw Runtime.TypeError($"Class constructor {name} cannot be invoked without 'new'"), (target, a) =>
        {
            var made = make(a);
            made.SetProto(PrototypeFor(target, p));
            return made;
        }) { FindsPrototype = true };
        type.SetPrototype(p, P.None);
        p.Define("constructor", type, P.Hidden);
        temporal.Define(name, type, P.Hidden);
        Tag(p, $"Temporal.{name}");
        Method(type, "from", 1, (_, a) => from(a[0], a[1]));
        Method(p, "toJSON", 0, (self, _) => write(This<T>(self)));
        Method(p, "valueOf", 0, (_, _) => throw Runtime.TypeError($"Use Temporal.{name}.compare or equals to compare, and not < or >"));
        return (type, p);
    }

    private static T This<T>(object? self) where T : JsTemporal => self as T ?? throw Runtime.TypeError($"Method called on incompatible receiver {Runtime.Describe(self)}");

    private static object Order(int order) => Runtime.Box(Math.Sign(order));

    // Options. They are read in the order of the alphabet.

    private static JsObject? TemporalOptions(object? options) => options is null ? null : options as JsObject ?? throw Runtime.TypeError($"{Runtime.Describe(options)} can't be options");

    /// <summary>Options, where a text can be used instead when it is the most important one.</summary>
    private JsObject OptionsOr(object? options, string name)
    {
        if (options is not string text)
        {
            return TemporalOptions(options) ?? throw Runtime.TypeError("There have to be options");
        }

        var made = new JsObject(null);
        made.Add(name, text, P.All);
        return made;
    }

    private static string Option(JsObject? options, string name, params ReadOnlySpan<string> among) => options?.Get(name) is { } value ? OneOf(value, name, among) : among[0];

    private static string OneOf(object value, string name, params ReadOnlySpan<string> among) => Runtime.ToStr(value) is var text && among.Contains(text) ? text : throw Runtime.RangeError($"{text} can't be the option {name}");

    private static bool IsStrict(JsObject? options) => Option(options, "overflow", "constrain", "reject") == "reject";

    private static string Disambiguation(JsObject? options) => Option(options, "disambiguation", "compatible", "earlier", "later", "reject");

    private static string ShowCalendar(JsObject? options) => Option(options, "calendarName", "auto", "always", "never", "critical");

    private static readonly string[] s_roundingModes = ["ceil", "floor", "expand", "trunc", "halfCeil", "halfFloor", "halfExpand", "halfTrunc", "halfEven"];

    private static string RoundingMode(JsObject? options, string usual) => Option(options, "roundingMode", [usual, .. s_roundingModes]);

    private static long RoundingStep(JsObject? options) => options?.Get("roundingIncrement") is not { } value ? 1
        : WholeOf(value) is >= 1 and <= 1e9 and var step ? (long)step : throw Runtime.RangeError("roundingIncrement is out of range");

    internal static readonly string[] s_unitNames = ["year", "month", "week", "day", "hour", "minute", "second", "millisecond", "microsecond", "nanosecond"];

    private static Unit UnitOption(JsObject? options, string name, bool isNeeded = false)
    {
        if (options?.Get(name) is not { } value)
        {
            return isNeeded ? throw Runtime.RangeError($"The option {name} is missing") : Unit.None;
        }

        var text = Runtime.ToStr(value);
        var unit = System.Array.FindIndex(s_unitNames, u => text.StartsWith(u, StringComparison.Ordinal) && (text.Length == u.Length || text.Length == u.Length + 1 && text[^1] == 's'));
        return text == "auto" ? Unit.Auto : unit >= 0 ? (Unit)unit : throw Runtime.RangeError($"{text} can't be the option {name}");
    }

    private static Unit Among(Unit unit, Unit first, Unit last, string name) => unit == Unit.None || unit >= first && unit <= last ? unit : throw Runtime.RangeError($"The option {name} can't be {NameOf(unit)} here");

    private static string NameOf(Unit unit) => unit == Unit.Auto ? "auto" : s_unitNames[(int)unit];

    private static void CheckStep(long step, long all, bool isInclusive = false)
    {
        if (step > (isInclusive ? all : all - 1) || all % step != 0)
        {
            throw Runtime.RangeError("roundingIncrement is out of range");
        }
    }

    /// <summary>How many of a unit there are in the next one, or null when that depends on the date.</summary>
    private static int? MostOf(Unit unit) => unit switch { <= Unit.Day => null, Unit.Hour => 24, Unit.Minute or Unit.Second => 60, _ => 1000 };

    private readonly record struct Difference(Unit Largest, Unit Smallest, long Step, string Mode);

    /// <summary>What until and since can be told.</summary>
    /// <param name="usual">The smallest that the largest unit is when nothing is said.</param>
    private static Difference DifferenceOptions(object? given, bool isSince, Unit first, Unit last, Unit smallestUsual, Unit usual)
    {
        var options = TemporalOptions(given);
        var largest = UnitOption(options, "largestUnit");
        var step = RoundingStep(options);
        var mode = RoundingMode(options, "trunc");
        var smallest = UnitOption(options, "smallestUnit");
        largest = largest is Unit.Auto or Unit.None ? Unit.Auto : Among(largest, first, last, "largestUnit");
        smallest = Among(smallest, first, last, "smallestUnit") is var found && found == Unit.None ? smallestUsual : found;
        largest = largest == Unit.Auto ? (Unit)Math.Min((int)usual, (int)smallest) : largest;
        if (largest > smallest)
        {
            throw Runtime.RangeError("smallestUnit is larger than largestUnit");
        }

        if (MostOf(smallest) is { } most)
        {
            CheckStep(step, most);
        }

        mode = !isSince ? mode : mode switch { "ceil" => "floor", "floor" => "ceil", "halfCeil" => "halfFloor", "halfFloor" => "halfCeil", _ => mode };
        return new(largest, smallest, step, mode);
    }

    /// <summary>What a time is rounded to when somebody asks for it.</summary>
    private (long Step, Unit Unit, string Mode) RoundOptions(object? given, Unit first)
    {
        var options = OptionsOr(given, "smallestUnit");
        var step = RoundingStep(options);
        var mode = RoundingMode(options, "halfExpand");
        var unit = Among(UnitOption(options, "smallestUnit", true), first, Unit.Nanosecond, "smallestUnit");
        if (MostOf(unit) is { } most)
        {
            CheckStep(step, most);
        }
        else
        {
            CheckStep(step, 1, true);
        }

        return (step, unit, mode);
    }

    /// <summary>How many digits of a second that are written. With -1 there are no seconds at all, and with null those that are needed.</summary>
    private readonly record struct Precision(int? Digits, long Step, string Mode);

    private static int? DigitsOption(JsObject? options)
    {
        if (options?.Get("fractionalSecondDigits") is not { } value)
        {
            return null;
        }

        if (value is not double number)
        {
            return Runtime.ToStr(value) == "auto" ? null : throw Runtime.RangeError("fractionalSecondDigits is out of range");
        }

        return Math.Floor(number) is >= 0 and <= 9 and var digits ? (int)digits : throw Runtime.RangeError("fractionalSecondDigits is out of range");
    }

    private static Precision PrecisionOf(int? digits, string mode, Unit smallest, Unit first = Unit.Minute)
    {
        Among(smallest, first, Unit.Nanosecond, "smallestUnit");
        digits = smallest switch { Unit.None => digits, Unit.Minute => -1, Unit.Second => 0, Unit.Millisecond => 3, Unit.Microsecond => 6, _ => 9 };
        return new(digits, digits switch { null => 1, -1 => Clock.Minute, { } count => (long)Math.Pow(10, 9 - count) }, mode);
    }

    private static Precision PrecisionOptions(JsObject? options)
    {
        var digits = DigitsOption(options);
        var mode = RoundingMode(options, "trunc");
        return PrecisionOf(digits, mode, UnitOption(options, "smallestUnit"));
    }

    // Fields, such as year and monthCode

    /// <summary>A number without what is after the point.</summary>
    private static double WholeOf(object? value) => Runtime.ToNumber(value) is var number && double.IsFinite(number) ? Math.Truncate(number) + 0 : throw Runtime.RangeError($"{Runtime.Describe(value)} is not a finite number");

    [Flags]
    private enum Field
    {
        None, Day = 1, Era = 2, EraYear = 4, Hour = 8, Microsecond = 16, Millisecond = 32, Minute = 64, Month = 128, MonthCode = 256, Nanosecond = 512, Offset = 1024, Second = 2048, TimeZone = 4096, Year = 8192,
        YearMonth = Year | Month | MonthCode, Date = YearMonth | Day, Time = Hour | Minute | Second | Millisecond | Microsecond | Nanosecond,
    }

    private static readonly (string Name, Field Field)[] s_dateFields =
    [
        ("day", Field.Day), ("era", Field.Era), ("eraYear", Field.EraYear), ("hour", Field.Hour), ("microsecond", Field.Microsecond), ("millisecond", Field.Millisecond), ("minute", Field.Minute), ("month", Field.Month),
        ("monthCode", Field.MonthCode), ("nanosecond", Field.Nanosecond), ("offset", Field.Offset), ("second", Field.Second), ("timeZone", Field.TimeZone), ("year", Field.Year),
    ];

    /// <summary>The fields that somebody has given.</summary>
    private sealed class Fields
    {
        private readonly Dictionary<Field, object> _values = [];

        public Field All { get; private set; }

        public object? this[Field field]
        {
            get => _values.GetValueOrDefault(field);
            set
            {
                _values.Remove(field);
                All &= ~field;
                if (value is not null)
                {
                    _values[field] = value;
                    All |= field;
                }
            }
        }

        public double? Number(Field field) => (double?)this[field];

        public MonthCode? Code => (MonthCode?)this[Field.MonthCode];

        public static Fields Of(Calendar calendar, int day, Field which)
        {
            var read = calendar.Read(day);
            var fields = new Fields { [Field.MonthCode] = read.Code };
            fields[Field.Year] = (which & Field.Year) != 0 ? (double)read.Year : null;
            fields[Field.Day] = (which & Field.Day) != 0 ? (double)read.Day : null;
            return fields;
        }

        public Fields With(long time)
        {
            var (hour, minute, second, rest) = Clock.Split(time);
            foreach (var (field, number) in (ReadOnlySpan<(Field, int)>)[(Field.Hour, hour), (Field.Minute, minute), (Field.Second, second), (Field.Millisecond, rest / 1_000_000), (Field.Microsecond, rest / 1000 % 1000), (Field.Nanosecond, rest % 1000)])
            {
                this[field] = (double)number;
            }

            return this;
        }

        /// <summary>Changes some fields. Others that say the same in another way are gone.</summary>
        public void Merge(Fields others, Calendar calendar)
        {
            var (gone, given) = (others.All, others.All);
            gone |= (given & (Field.Month | Field.MonthCode)) != 0 ? Field.Month | Field.MonthCode : 0;
            gone |= calendar.Eras.Count > 0 && (given & (Field.Era | Field.EraYear | Field.Year)) != 0 ? Field.Era | Field.EraYear | Field.Year : 0;
            gone |= calendar.HasShortEras && (given & (Field.Month | Field.MonthCode | Field.Day)) != 0 ? Field.Era | Field.EraYear : 0;
            foreach (var (_, field) in s_dateFields)
            {
                this[field] = (given & field) != 0 ? others[field] : (gone & field) != 0 ? null : this[field];
            }
        }
    }

    /// <summary>Reads fields from an object.</summary>
    /// <param name="needed">Those that have to be there, or null when it is enough that one of them is.</param>
    private static Fields ReadFields(Calendar calendar, JsObject from, Field which, Field? needed)
    {
        which |= (which & Field.Year) != 0 && calendar.Eras.Count > 0 ? Field.Era | Field.EraYear : 0;
        var fields = new Fields();
        foreach (var (name, field) in s_dateFields)
        {
            if ((which & field) == 0)
            {
                continue;
            }

            if (from.Get(name) is not { } value)
            {
                if ((needed & field) is not (null or 0))
                {
                    throw Runtime.TypeError($"The field {name} is missing");
                }

                continue;
            }

            fields[field] = field switch
            {
                Field.Era => Runtime.ToStr(value),
                Field.Day or Field.Month => WholeOf(value) is >= 1 and var number ? number : throw Runtime.RangeError($"The field {name} has to be larger than 0"),
                Field.MonthCode => MonthCode.Parse(NeedsText(value, name)) ?? throw Runtime.RangeError($"{Runtime.ToStr(value)} is not a month"),
                Field.Offset => NeedsText(value, name) is var offset ? IsoText.ParseOffset(offset) ?? throw Runtime.RangeError($"{offset} is not an offset") : null,
                Field.TimeZone => ToZone(value),
                _ => WholeOf(value),
            };
        }

        return needed is null && fields.All == 0 ? throw Runtime.TypeError("There are no fields that can be used") : fields;
    }

    private static string NeedsText(object? value, string name) => Runtime.ToPrimitive(value, "string") is var text && text is string or Rope ? Runtime.ToStr(text) : throw Runtime.TypeError($"The field {name} has to be a string");

    /// <summary>What with can be given: an object that isn't a date or a time by itself.</summary>
    private static JsObject PartOf(object? value) =>
        value is JsObject o and not (JsTemporal and not (JsDuration or JsInstant)) && o.Get("calendar") is null && o.Get("timeZone") is null ? o : throw Runtime.TypeError($"{Runtime.Describe(value)} can't be used here");

    private static long TimeOf(Fields fields, bool isStrict)
    {
        long time = 0;
        foreach (var (field, most, size) in (ReadOnlySpan<(Field, int, long)>)[(Field.Hour, 23, Clock.Hour), (Field.Minute, 59, Clock.Minute), (Field.Second, 59, Clock.Second), (Field.Millisecond, 999, 1_000_000), (Field.Microsecond, 999, 1000), (Field.Nanosecond, 999, 1)])
        {
            var number = fields.Number(field) ?? 0;
            time += (long)(number >= 0 && number <= most ? number : isStrict ? throw Runtime.RangeError("The time is out of range") : Math.Clamp(number, 0, most)) * size;
        }

        return time;
    }

    /// <summary>Checks that the fields are enough, and finds the year and the month when they are given in another way.</summary>
    private static void CheckFields(Calendar calendar, Fields fields, bool needsYear, bool needsDay)
    {
        if (calendar != Calendar.Iso)
        {
            needsYear |= fields.Code is null || fields[Field.Month] is not null;
            if ((fields[Field.Era] is null) != (fields[Field.EraYear] is null))
            {
                throw Runtime.TypeError("The fields era and eraYear have to be together");
            }
        }

        if (needsYear && fields[Field.Year] is null && fields[Field.EraYear] is null)
        {
            throw Runtime.TypeError("The field year is missing");
        }

        if (needsDay && fields[Field.Day] is null)
        {
            throw Runtime.TypeError("The field day is missing");
        }

        if (fields[Field.Month] is null && fields[Field.MonthCode] is null)
        {
            throw Runtime.TypeError("The field month is missing");
        }

        if (fields.Number(Field.EraYear) is { } eraYear)
        {
            var name = (string)fields[Field.Era]!;
            var era = calendar.Eras.FirstOrDefault(e => e.Name == name || e.OtherName == name) ?? throw Runtime.RangeError($"There is no era {name} in the calendar {calendar.Name}");
            var year = era.YearOf(eraYear);
            fields[Field.Year] = fields.Number(Field.Year) is { } given && given != year ? throw Runtime.RangeError("The fields year and eraYear aren't the same year") : year;
        }

        if (fields.Code is not { } code)
        {
            return;
        }

        if (!calendar.HasMonth(code))
        {
            throw Runtime.RangeError($"There is no {code} in the calendar {calendar.Name}");
        }

        if (fields.Number(Field.Year) is not null || calendar == Calendar.Iso)
        {
            double month = calendar == Calendar.Iso ? code.Number : calendar.MonthOf(Calendar.YearOf(fields.Number(Field.Year)!.Value), code, false);
            fields[Field.Month] = fields.Number(Field.Month) is { } given && given != month ? throw Runtime.RangeError("The fields month and monthCode aren't the same month") : month;
        }
    }

    /// <summary>Finds the day, when the month or the day can be larger than there are in the year.</summary>
    private static (int Year, int Month, int Day) Regulate(Calendar calendar, Fields fields, bool isStrict)
    {
        var year = Calendar.YearOf(fields.Number(Field.Year)!.Value);
        if (isStrict && fields.Code is { } code)
        {
            calendar.MonthOf(year, code, true);
        }

        int Most(double number, int most, string name) => number <= most ? (int)number : isStrict ? throw Runtime.RangeError($"The field {name} is out of range") : most;
        var month = Most(fields.Number(Field.Month)!.Value, calendar.MonthsIn(year), "month");
        return (year, month, Most(fields.Number(Field.Day) ?? 1, calendar.DaysIn(year, month), "day"));
    }

    private static int DateFrom(Calendar calendar, Fields fields, bool isStrict)
    {
        CheckFields(calendar, fields, true, true);
        var (year, month, day) = Regulate(calendar, fields, isStrict);
        return Calendar.Within(calendar.DayOf(year, month, day));
    }

    private static int YearMonthFrom(Calendar calendar, Fields fields, bool isStrict)
    {
        fields[Field.Day] = 1.0;
        CheckFields(calendar, fields, true, false);
        var (year, month, day) = Regulate(calendar, fields, isStrict);
        return WithinMonths(calendar.DayOf(year, month, day));
    }

    private static readonly int s_firstMonth = DayOf(-271821, 4, 1), s_afterLastMonth = DayOf(275760, 10, 1);

    private static int WithinMonths(int day) => day >= s_firstMonth && day < s_afterLastMonth ? day : throw Runtime.RangeError("The month is outside what Temporal can have");

    /// <summary>A day in a month without a year. It is in 1972 if it can be, or else in the last year before that, or the first one after it.</summary>
    private static int MonthDayFrom(Calendar calendar, Fields fields, bool isStrict)
    {
        CheckFields(calendar, fields, false, true);
        var (code, day) = (fields.Code ?? default, fields.Number(Field.Day)!.Value);
        if (calendar == Calendar.Iso)
        {
            // The year only tells if there is a 29 February, and can be any.
            var year = fields.Number(Field.Year) is { } given ? 2000 + (int)(given % 400) : 1972;
            fields[Field.Year] = (double)year;
            return Regulate(calendar, fields, isStrict) is var (_, month, date) ? DayOf(1972, month, date) : 0;
        }

        if (fields.Number(Field.Year) is not null)
        {
            var (year, month, _) = (fields[Field.Day] = 1.0) is var _ ? Regulate(calendar, fields, isStrict) : default;
            Calendar.Within(calendar.DayOf(year, calendar.MonthsIn(year), 1) is var last && last < Calendar.FirstDay ? last : calendar.DayOf(year, 1, 1));
            (code, day) = (calendar.CodeOf(year, month), Most(day, calendar.DaysIn(year, month)));
        }
        else
        {
            day = Most(day, LongestOf(calendar, code));
        }

        for (var isAgain = false; ; isAgain = true)
        {
            for (var i = 0; i < 136; i++)
            {
                if (Find(i <= 72 ? 1972 - i : 1900 + i, code, (int)day) is { } found)
                {
                    return found;
                }
            }

            // Some days have never been, and nobody knows when they will be.
            code = isStrict || isAgain || !code.IsLeap ? throw Runtime.RangeError($"There is no day {day} in {code} in the calendar {calendar.Name}") : code with { IsLeap = false };
        }

        double Most(double day, int most) => day <= most ? day : isStrict ? throw Runtime.RangeError("The field day is out of range") : most;

        int? Find(int isoYear, MonthCode code, int day)
        {
            var (first, last) = (DayOf(isoYear, 1, 1), DayOf(isoYear, 12, 31));
            for (var year = calendar.Read(last).Year; year >= calendar.Read(first).Year; year--)
            {
                if (calendar.MonthOf(year, code) is > 0 and var month && day <= calendar.DaysIn(year, month) && calendar.DayOf(year, month, day) is var found && found >= first && found <= last)
                {
                    return found;
                }
            }

            return null;
        }
    }

    // The most days that a month has in any year.
    private static int LongestOf(Calendar calendar, MonthCode code)
    {
        if (calendar.Name is "chinese" or "dangi")
        {
            return 30;
        }

        var (most, year) = (0, calendar.Read(0).Year);
        for (var i = year - 30; i < year + 30; i++)
        {
            most = calendar.MonthOf(i, code) is > 0 and var month ? Math.Max(most, calendar.DaysIn(i, month)) : most;
        }

        return most;
    }

    // What values can become

    private static Calendar CalendarNamed(string name) => Calendar.Find(name.ToLowerInvariant()) ?? throw Runtime.RangeError($"There is no calendar {name}");

    private static Calendar CalendarArgument(object? value) => value switch { null => Calendar.Iso, string name => CalendarNamed(name), _ => throw Runtime.TypeError($"{Runtime.Describe(value)} is not the name of a calendar") };

    private static Calendar ToCalendar(object? value) =>
        value is JsTemporal { Calendar: { } own } ? own : value is string or Rope ? CalendarNamed(IsoText.ParseCalendar(Runtime.ToStr(value))) : throw Runtime.TypeError($"{Runtime.Describe(value)} is not the name of a calendar");

    private static Calendar CalendarOf(JsObject value) => value is JsTemporal { Calendar: { } own } ? own : value.Get("calendar") is { } calendar ? ToCalendar(calendar) : Calendar.Iso;

    private static TimeZone ZoneNamed(string name) => (IsoText.IsZone(name) ? TimeZone.Find(name) : null) ?? throw Runtime.RangeError($"There is no time zone {name}");

    private static TimeZone ToZone(object? value)
    {
        if (value is JsZonedDateTime zoned)
        {
            return zoned.Zone;
        }

        var text = value is string or Rope ? Runtime.ToStr(value) : throw Runtime.TypeError($"{Runtime.Describe(value)} is not the name of a time zone");
        if (IsoText.IsZone(text))
        {
            return ZoneNamed(text);
        }

        var read = IsoText.Parse(text, IsoText.Goal.Zoned, IsoText.Goal.DateTime, IsoText.Goal.Instant, IsoText.Goal.Time, IsoText.Goal.MonthDay, IsoText.Goal.YearMonth);
        return ZoneNamed(read.Zone ?? (read.IsUtc ? "UTC" : read.Offset is { } offset && !read.HasSeconds ? IsoText.WriteOffset(offset, false) : throw Runtime.RangeError($"There is no time zone in {text}")));
    }

    private static string NeedsText(object? value) => value is string or Rope ? Runtime.ToStr(value) : throw Runtime.TypeError($"{Runtime.Describe(value)} can't be a date or a time");

    private JsPlainDate ToPlainDate(object? value, object? given = null)
    {
        if (value is not JsObject o)
        {
            var text = IsoText.Parse(NeedsText(value), IsoText.Goal.DateTime);
            var named = CalendarNamed(text.Calendar ?? "iso8601");
            IsStrict(TemporalOptions(given));
            return NewPlainDate(text.Day!.Value, named);
        }

        if (value is JsPlainDate or JsZonedDateTime or JsPlainDateTime)
        {
            IsStrict(TemporalOptions(given));
            return NewPlainDate(value switch { JsPlainDate date => date.Day, JsZonedDateTime zoned => Clock.DayOf(zoned.Local), _ => Clock.DayOf(((JsPlainDateTime)value).Local) }, ((JsTemporal)value).Calendar!);
        }

        var calendar = CalendarOf(o);
        var fields = ReadFields(calendar, o, Field.Date, 0);
        return NewPlainDate(DateFrom(calendar, fields, IsStrict(TemporalOptions(given))), calendar);
    }

    private JsPlainDateTime ToPlainDateTime(object? value, object? given = null)
    {
        if (value is not JsObject o)
        {
            var text = IsoText.Parse(NeedsText(value), IsoText.Goal.DateTime);
            var named = CalendarNamed(text.Calendar ?? "iso8601");
            IsStrict(TemporalOptions(given));
            return NewPlainDateTime(Clock.Join(text.Day!.Value, text.Time ?? 0), named);
        }

        if (value is JsPlainDate or JsZonedDateTime or JsPlainDateTime)
        {
            IsStrict(TemporalOptions(given));
            return NewPlainDateTime(value switch { JsPlainDate date => Clock.Join(date.Day, 0), JsZonedDateTime zoned => zoned.Local, _ => ((JsPlainDateTime)value).Local }, ((JsTemporal)value).Calendar!);
        }

        var calendar = CalendarOf(o);
        var fields = ReadFields(calendar, o, Field.Date | Field.Time, 0);
        var isStrict = IsStrict(TemporalOptions(given));
        return NewPlainDateTime(Clock.Join(DateFrom(calendar, fields, isStrict), TimeOf(fields, isStrict)), calendar);
    }

    private JsPlainTime ToPlainTime(object? value, object? given = null)
    {
        if (value is not JsObject o)
        {
            var text = IsoText.Parse(NeedsText(value), IsoText.Goal.Time);
            IsStrict(TemporalOptions(given));
            return NewPlainTime(text.Time!.Value);
        }

        if (value is JsPlainTime or JsZonedDateTime or JsPlainDateTime)
        {
            IsStrict(TemporalOptions(given));
            return NewPlainTime(value switch { JsPlainTime time => time.Time, JsZonedDateTime zoned => Clock.TimeOf(zoned.Local), _ => Clock.TimeOf(((JsPlainDateTime)value).Local) });
        }

        var fields = ReadFields(Calendar.Iso, o, Field.Time, null);
        return NewPlainTime(TimeOf(fields, IsStrict(TemporalOptions(given))));
    }

    private JsPlainYearMonth ToPlainYearMonth(object? value, object? given = null)
    {
        if (value is not JsObject o)
        {
            var text = IsoText.Parse(NeedsText(value), IsoText.Goal.YearMonth);
            var named = CalendarNamed(text.Calendar ?? "iso8601");
            IsStrict(TemporalOptions(given));
            return NewPlainYearMonth(YearMonthFrom(named, Fields.Of(named, WithinMonths(text.Day!.Value), Field.YearMonth), false), named);
        }

        if (value is JsPlainYearMonth month)
        {
            IsStrict(TemporalOptions(given));
            return NewPlainYearMonth(month.Day, month.Calendar);
        }

        var calendar = CalendarOf(o);
        var fields = ReadFields(calendar, o, Field.YearMonth, 0);
        return NewPlainYearMonth(YearMonthFrom(calendar, fields, IsStrict(TemporalOptions(given))), calendar);
    }

    private JsPlainMonthDay ToPlainMonthDay(object? value, object? given = null)
    {
        if (value is not JsObject o)
        {
            var text = IsoText.Parse(NeedsText(value), IsoText.Goal.MonthDay);
            var named = CalendarNamed(text.Calendar ?? "iso8601");
            IsStrict(TemporalOptions(given));
            var day = text.Day!.Value;
            return NewPlainMonthDay(named == Calendar.Iso ? DateOf(day) is var (_, month, date) ? DayOf(1972, month, date) : 0 : MonthDayFrom(named, Fields.Of(named, Calendar.Within(day), Field.Day), false), named);
        }

        if (value is JsPlainMonthDay monthDay)
        {
            IsStrict(TemporalOptions(given));
            return NewPlainMonthDay(monthDay.Day, monthDay.Calendar);
        }

        var calendar = CalendarOf(o);
        var fields = ReadFields(calendar, o, Field.Date, 0);
        return NewPlainMonthDay(MonthDayFrom(calendar, fields, IsStrict(TemporalOptions(given))), calendar);
    }

    private JsInstant ToInstant(object? value)
    {
        if (value is JsInstant or JsZonedDateTime)
        {
            return NewInstant(value is JsInstant instant ? instant.Time : ((JsZonedDateTime)value).Time);
        }

        var text = IsoText.Parse(NeedsText(Runtime.ToPrimitive(value, "string")), IsoText.Goal.Instant);
        return NewInstant(Clock.Join(text.Day!.Value, text.Time!.Value) - (text.Offset ?? 0));
    }

    private JsZonedDateTime ToZonedDateTime(object? value, object? given = null)
    {
        (string, string, bool) Options() => TemporalOptions(given) is var options ? (Disambiguation(options), Option(options, "offset", "reject", "use", "ignore", "prefer"), IsStrict(options)) : default;
        if (value is not JsObject o)
        {
            var text = IsoText.Parse(NeedsText(value), IsoText.Goal.Zoned);
            var (place, named) = (ZoneNamed(text.Zone!), CalendarNamed(text.Calendar ?? "iso8601"));
            var (disambiguate, use, _) = Options();
            return NewZonedDateTime(ZonedFrom(text, place, disambiguate, use), place, named);
        }

        if (value is JsZonedDateTime zoned)
        {
            Options();
            return NewZonedDateTime(zoned.Time, zoned.Zone, zoned.Calendar);
        }

        var calendar = CalendarOf(o);
        var fields = ReadFields(calendar, o, Field.Date | Field.Time | Field.Offset | Field.TimeZone, Field.TimeZone);
        var (disambiguation, offset, isStrict) = Options();
        var zone = (TimeZone)fields[Field.TimeZone]!;
        var local = Clock.Join(DateFrom(calendar, fields, isStrict), TimeOf(fields, isStrict));
        return NewZonedDateTime(Zones.Resolve(zone, local, (long?)fields[Field.Offset], disambiguation, offset, false), zone, calendar);
    }

    private static Int128 ZonedFrom(IsoText text, TimeZone zone, string disambiguation, string use) => text.Time is not { } time ? Zones.StartOf(zone, text.Day!.Value)
        : Zones.Resolve(zone, Clock.Join(text.Day!.Value, time), text.IsUtc ? 0 : text.Offset, disambiguation, text.IsUtc ? "use" : use, !text.HasSeconds);

    /// <summary>What a duration is relative to, when it is asked for.</summary>
    private object? RelativeTo(JsObject? options)
    {
        var value = options?.Get("relativeTo");
        switch (value)
        {
            case null or JsZonedDateTime or JsPlainDate:
                return value;
            case JsPlainDateTime dateTime:
                return NewPlainDate(Clock.DayOf(dateTime.Local), dateTime.Calendar);
            case JsObject o:
                var calendar = CalendarOf(o);
                var fields = ReadFields(calendar, o, Field.Date | Field.Time | Field.Offset | Field.TimeZone, 0);
                var (day, time) = (DateFrom(calendar, fields, false), TimeOf(fields, false));
                return fields[Field.TimeZone] is not TimeZone zone ? NewPlainDate(day, calendar)
                    : NewZonedDateTime(Zones.Resolve(zone, Clock.Join(day, time), (long?)fields[Field.Offset], "compatible", "reject", false), zone, calendar);
            default:
                var text = IsoText.Parse(NeedsText(value), IsoText.Goal.Zoned, IsoText.Goal.DateTime);
                var place = text.Zone is null ? null : ZoneNamed(text.Zone);
                var named = CalendarNamed(text.Calendar ?? "iso8601");
                return place is null ? NewPlainDate(text.Day!.Value, named) : NewZonedDateTime(ZonedFrom(text, place, "compatible", "reject"), place, named);
        }
    }

    private JsInstant NewInstant(Int128 time) => new(_instantPrototype, Clock.Within(time));

    private JsPlainTime NewPlainTime(long time) => new(_plainTimePrototype, time);

    private JsPlainDate NewPlainDate(int day, Calendar calendar) => new(_plainDatePrototype, Calendar.Within(day), calendar);

    private JsPlainDateTime NewPlainDateTime(Int128 local, Calendar calendar) => new(_plainDateTimePrototype, Clock.WithinLocal(local), calendar);

    private JsPlainYearMonth NewPlainYearMonth(int day, Calendar calendar) => new(_plainYearMonthPrototype, WithinMonths(day), calendar);

    private JsPlainMonthDay NewPlainMonthDay(int day, Calendar calendar) => new(_plainMonthDayPrototype, Calendar.Within(day), calendar);

    private JsZonedDateTime NewZonedDateTime(Int128 time, TimeZone zone, Calendar calendar) => new(_zonedDateTimePrototype, Clock.Within(time), zone, calendar);

    /// <summary>A day in the calendar of ISO 8601, which has to be a real one.</summary>
    private static int DayFrom(double year, double month, double day) =>
        Math.Abs(year) < 1e6 && month is >= 1 and <= 12 && day >= 1 && day <= Calendar.Iso.DaysIn((int)year, (int)month) ? DayOf((int)year, (int)month, (int)day) : throw Runtime.RangeError("There is no such day");

    private static long TimeFrom(Args a, int first)
    {
        long time = 0;
        for (var i = 0; i < 6; i++)
        {
            var number = a[first + i] is { } value ? WholeOf(value) : 0;
            time = number >= 0 && number <= (i == 0 ? 23 : i < 3 ? 59 : 999) ? time * (i < 3 ? 60 : 1000) + (long)number : -1;
            if (time < 0)
            {
                // The others are read too before there is an error.
                for (i++; i < 6; i++)
                {
                    _ = a[first + i] is { } other ? WholeOf(other) : 0;
                }

                throw Runtime.RangeError("The time is out of range");
            }
        }

        return time;
    }
}
