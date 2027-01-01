using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Pageside.Engine;

public sealed partial class Realm
{
    private void AddDuration(JsObject temporal)
    {
        (var type, _durationPrototype) = TemporalType(temporal, "Duration", 0, a =>
        {
            var parts = new double[10];
            for (var i = 0; i < 10; i++)
            {
                parts[i] = a[i] is { } value ? Integral(value) : 0;
            }

            return NewDuration(parts);
        }, (value, _) => ToDuration(value), d => Write(d, null));
        var p = _durationPrototype;
        for (var unit = Unit.Year; unit <= Unit.Nanosecond; unit++)
        {
            var part = unit;
            Getter(p, s_unitNames[(int)unit] + "s", (self, _) => Runtime.Box(This<JsDuration>(self)[part]));
        }

        Getter(p, "sign", (self, _) => Runtime.Box(This<JsDuration>(self).Sign));
        Getter(p, "blank", (self, _) => Runtime.Box(This<JsDuration>(self).Sign == 0));
        Method(type, "compare", 2, (_, a) =>
        {
            var (one, two) = (ToDuration(a[0]), ToDuration(a[1]));
            return Order(Compare(one, two, RelativeTo(TemporalOptions(a[2]))));
        });
        Method(p, "with", 1, (self, a) =>
        {
            var parts = (double[])This<JsDuration>(self).Parts.Clone();
            ReadParts(a[0], parts);
            return NewDuration(parts);
        });
        Method(p, "negated", 0, (self, _) => Negated(This<JsDuration>(self)));
        Method(p, "abs", 0, (self, _) => This<JsDuration>(self) is { Sign: < 0 } duration ? Negated(duration) : NewDuration(((JsDuration)self!).Parts));
        Method(p, "add", 1, (self, a) => Add(This<JsDuration>(self), ToDuration(a[0])));
        Method(p, "subtract", 1, (self, a) => Add(This<JsDuration>(self), Negated(ToDuration(a[0]))));
        Method(p, "round", 1, (self, a) => Round(This<JsDuration>(self), OptionsOr(a[0], "smallestUnit")));
        Method(p, "total", 1, (self, a) =>
        {
            var (duration, options) = (This<JsDuration>(self), OptionsOr(a[0], "unit"));
            var relative = RelativeTo(options);
            return Runtime.Box(Total(duration, relative, Among(UnitOption(options, "unit", true), Unit.Year, Unit.Nanosecond, "unit")));
        });
        Method(p, "toLocaleString", 0, (self, a) =>
        {
            var duration = This<JsDuration>(self);
            return NumberWriter.TextOf(((DurationWriter)MakeDurationFormat(_durationFormatPrototype, a[0], a[1]).Writer).Write(duration));
        });
        Method(p, "toString", 0, (self, a) =>
        {
            var (duration, options) = (This<JsDuration>(self), TemporalOptions(a[0]));
            var digits = DigitsOption(options);
            var mode = RoundingMode(options, "trunc");
            var precision = PrecisionOf(digits, mode, UnitOption(options, "smallestUnit"), Unit.Second);
            var largest = (Unit)Math.Min((int)duration.Largest, (int)Unit.Second);
            return Write(precision.Step == 1 ? duration : ToDuration(duration.Length with { Time = Clock.Round(duration.Length.Time, precision.Step, mode) }, largest), precision.Digits);
        });
    }

    private static double Integral(object? value) => Runtime.ToNumber(value) is var number && double.IsInteger(number) ? number + 0.0 : throw Runtime.RangeError($"{Runtime.Describe(value)} is not a whole number");

    private JsDuration NewDuration(double[] parts)
    {
        var (hasMore, hasLess, time) = (false, false, 0.0);
        for (var unit = Unit.Year; unit <= Unit.Nanosecond; unit++)
        {
            var part = parts[(int)unit];
            (hasMore, hasLess) = (hasMore || part > 0, hasLess || part < 0);
            time += unit < Unit.Day ? 0 : Math.Abs(part) * Clock.LengthOf(unit);
            if (unit < Unit.Day && Math.Abs(part) >= 1L << 32)
            {
                time = double.PositiveInfinity;
            }
        }

        return hasMore && hasLess ? throw Runtime.RangeError("The parts of a duration have to have the same sign")
            : time > 2 * (double)Clock.TooLong || Int128.Abs(JsDuration.TimeOf(parts, Unit.Day)) >= Clock.TooLong ? throw Runtime.RangeError("The duration is too long")
            : new(_durationPrototype, parts);
    }

    /// <summary>A duration from a length, where the largest unit has what doesn't fit in the others.</summary>
    private JsDuration ToDuration(in Length length, Unit largest)
    {
        var parts = new double[10];
        (parts[0], parts[1], parts[2], parts[3]) = (length.Years, length.Months, length.Weeks, length.Days);
        var rest = length.Time;
        for (var unit = (Unit)Math.Max((int)largest, (int)Unit.Day); unit <= Unit.Nanosecond; unit++)
        {
            var size = Clock.LengthOf(unit);
            parts[(int)unit] += (double)(rest / size);
            rest %= size;
        }

        return NewDuration(parts);
    }

    private JsDuration ToDuration(object? value)
    {
        if (value is JsDuration own)
        {
            return NewDuration(own.Parts);
        }

        var parts = new double[10];
        if (value is JsObject)
        {
            ReadParts(value, parts);
        }
        else
        {
            var text = value is string or Rope ? Runtime.ToStr(value) : throw Runtime.TypeError($"{Runtime.Describe(value)} can't be a duration");
            parts = ParseDuration(text) ?? throw Runtime.RangeError($"{text} is not a duration");
        }

        return NewDuration(parts);
    }

    private static readonly Unit[] s_partsInOrder = [Unit.Day, Unit.Hour, Unit.Microsecond, Unit.Millisecond, Unit.Minute, Unit.Month, Unit.Nanosecond, Unit.Second, Unit.Week, Unit.Year];

    private static void ReadParts(object? value, double[] parts)
    {
        var from = value as JsObject ?? throw Runtime.TypeError($"{Runtime.Describe(value)} can't be a duration");
        var isAny = false;
        foreach (var unit in s_partsInOrder)
        {
            if (from.Get(s_unitNames[(int)unit] + "s") is { } part)
            {
                (isAny, parts[(int)unit]) = (true, Integral(part));
            }
        }

        if (!isAny)
        {
            throw Runtime.TypeError("There is nothing in the object that a duration has");
        }
    }

    [GeneratedRegex(@"^([+-]?)[Pp](?=[0-9Tt])(?:([0-9]+)[Yy])?(?:([0-9]+)[Mm])?(?:([0-9]+)[Ww])?(?:([0-9]+)[Dd])?(?:[Tt](?=[0-9])(?:([0-9]+)(?:[.,]([0-9]{1,9}))?[Hh])?(?:([0-9]+)(?:[.,]([0-9]{1,9}))?[Mm])?(?:([0-9]+)(?:[.,]([0-9]{1,9}))?[Ss])?)?\z")]
    private static partial Regex DurationText();

    private static double[]? ParseDuration(string text)
    {
        var match = DurationText().Match(text);
        if (!match.Success)
        {
            return null;
        }

        var (parts, sign, rest) = (new double[10], match.Groups[1].Value == "-" ? -1 : 1, 0L);
        for (var unit = Unit.Year; unit <= Unit.Second; unit++)
        {
            var group = unit <= Unit.Day ? 2 + (int)unit : 6 + 2 * (unit - Unit.Hour);
            if (match.Groups[group] is not { Success: true, Value: var number })
            {
                continue;
            }

            // Only the last one can have a fraction.
            if (rest != 0 || unit > Unit.Hour && Enumerable.Range(0, unit - Unit.Hour).Any(i => match.Groups[7 + 2 * i].Success))
            {
                return null;
            }

            parts[(int)unit] = sign * double.Parse(number, CultureInfo.InvariantCulture) + 0.0;
            rest = unit > Unit.Day && match.Groups[group + 1] is { Success: true, Value: var fraction } ? long.Parse(fraction.PadRight(9, '0'), CultureInfo.InvariantCulture) * (Clock.LengthOf(unit) / Clock.Second) : 0;
            for (var (i, left) = (unit + 1, rest); i <= Unit.Nanosecond; i++)
            {
                if (unit > Unit.Day)
                {
                    parts[(int)i] = sign * (left / Clock.LengthOf(i)) + 0.0;
                    left %= Clock.LengthOf(i);
                }
            }
        }

        return parts;
    }

    private static string Write(JsDuration duration, int? digits)
    {
        var text = new StringBuilder(duration.Sign < 0 ? "-P" : "P");
        void Add(Unit unit, char letter) => text.Append(duration[unit] == 0 ? "" : string.Create(CultureInfo.InvariantCulture, $"{(Int128)Math.Abs(duration[unit])}{letter}"));
        Add(Unit.Year, 'Y');
        Add(Unit.Month, 'M');
        Add(Unit.Week, 'W');
        Add(Unit.Day, 'D');
        var date = text.Length;
        Add(Unit.Hour, 'H');
        Add(Unit.Minute, 'M');
        var seconds = Int128.Abs(JsDuration.TimeOf(duration.Parts, Unit.Second));
        if (seconds != 0 || duration.Largest >= Unit.Second || digits is not null)
        {
            text.Append(CultureInfo.InvariantCulture, $"{seconds / Clock.Second}{IsoText.WriteFraction((int)(seconds % Clock.Second), digits)}S");
        }

        return text.Length > date ? text.Insert(date, 'T').ToString() : text.ToString();
    }

    private JsDuration Negated(JsDuration duration) => NewDuration([.. duration.Parts.Select(p => 0.0 - p)]);

    private static Int128 WithinDuration(Int128 time) => Int128.Abs(time) < Clock.TooLong ? time : throw Runtime.RangeError("The duration is too long");

    private JsDuration Add(JsDuration one, JsDuration two)
    {
        var largest = (Unit)Math.Min((int)one.Largest, (int)two.Largest);
        return largest < Unit.Day ? throw Runtime.RangeError("Durations with years, months or weeks can't be added, since it depends on the date how long they are")
            : ToDuration(new Length(0, 0, 0, 0, WithinDuration(JsDuration.TimeOf(one.Parts, Unit.Day) + JsDuration.TimeOf(two.Parts, Unit.Day))), largest);
    }

    private static int Compare(JsDuration one, JsDuration two, object? relative)
    {
        if (one.Parts.AsSpan().SequenceEqual(two.Parts))
        {
            return 0;
        }

        var largest = (Unit)Math.Min((int)one.Largest, (int)two.Largest);
        if (relative is JsZonedDateTime zoned && largest <= Unit.Day)
        {
            return Add(zoned, one.Length, false).CompareTo(Add(zoned, two.Length, false));
        }

        Int128 TimeOf(JsDuration duration) => largest >= Unit.Day || duration.Largest >= Unit.Day ? JsDuration.TimeOf(duration.Parts, Unit.Day)
            : relative is JsPlainDate date ? WithinDuration(JsDuration.TimeOf(duration.Parts, Unit.Day) + (date.Calendar.Add(date.Day, duration.Length with { Days = 0 }, false) - date.Day) * (Int128)Clock.Day)
            : throw Runtime.RangeError("Durations with years, months or weeks need relativeTo");
        if (largest < Unit.Day && relative is not JsPlainDate)
        {
            throw Runtime.RangeError("Durations with years, months or weeks need relativeTo");
        }

        return TimeOf(one).CompareTo(TimeOf(two));
    }

    /// <summary>The moment that is some time after another.</summary>
    private static Int128 Add(JsZonedDateTime from, in Length length, bool isStrict) => Add(from.Time, from.Zone, from.Calendar, length, isStrict);

    private static Int128 Add(Int128 from, TimeZone zone, Calendar calendar, in Length length, bool isStrict)
    {
        if (!length.HasDates)
        {
            return Clock.Within(from + length.Time);
        }

        var local = Zones.LocalOf(zone, from);
        var day = calendar.Add(Clock.DayOf(local), length, isStrict);
        return Clock.Within(Zones.MomentOf(zone, Clock.WithinLocal(Clock.Join(day, Clock.TimeOf(local))), "compatible") + length.Time);
    }

    /// <summary>The start and the end of a duration, without a zone.</summary>
    private static (Int128 From, Int128 To) SpanOf(JsDuration duration, JsPlainDate date)
    {
        var time = JsDuration.TimeOf(duration.Parts, Unit.Day);
        var day = date.Calendar.Add(date.Day, duration.Length with { Days = (long)Clock.Floor(time, Clock.Day), Time = 0 }, false);
        return (Clock.Join(date.Day, 0), Clock.Join(day, (long)(time - Clock.Floor(time, Clock.Day) * Clock.Day)));
    }

    private JsDuration Round(JsDuration duration, JsObject options)
    {
        var largest = UnitOption(options, "largestUnit");
        var relative = RelativeTo(options);
        var step = RoundingStep(options);
        var mode = RoundingMode(options, "halfExpand");
        var smallest = Among(UnitOption(options, "smallestUnit"), Unit.Year, Unit.Nanosecond, "smallestUnit");
        if (largest == Unit.None && smallest == Unit.None)
        {
            throw Runtime.RangeError("largestUnit or smallestUnit is needed");
        }

        smallest = smallest == Unit.None ? Unit.Nanosecond : smallest;
        largest = largest < Unit.Year ? (Unit)Math.Min((int)duration.Largest, (int)smallest) : largest;
        if (largest > smallest)
        {
            throw Runtime.RangeError("smallestUnit is larger than largestUnit");
        }

        if (MostOf(smallest) is { } most)
        {
            CheckStep(step, most);
        }

        if (step > 1 && largest != smallest && smallest <= Unit.Day)
        {
            throw Runtime.RangeError("roundingIncrement needs largestUnit and smallestUnit to be the same here");
        }

        switch (relative)
        {
            case JsZonedDateTime zoned:
                var end = Add(zoned, duration.Length, false);
                var length = Length.Between(zoned.Time, end, zoned.Calendar, zoned.Zone, largest, step, smallest, mode);
                return ToDuration(length, (Unit)Math.Max((int)largest, (int)Unit.Hour));
            case JsPlainDate date:
                var (from, to) = SpanOf(duration, date);
                return ToDuration(Length.Between(from, to, date.Calendar, largest, step, smallest, mode), largest);
        }

        return duration.Largest < Unit.Day || largest < Unit.Day ? throw Runtime.RangeError("Years, months and weeks need relativeTo")
            : ToDuration(new Length(0, 0, 0, 0, WithinDuration(Clock.Round(JsDuration.TimeOf(duration.Parts, Unit.Day), step * (Int128)Clock.LengthOf(smallest), mode))), largest);
    }

    private static double Total(JsDuration duration, object? relative, Unit unit)
    {
        switch (relative)
        {
            case JsZonedDateTime zoned:
                var end = Add(zoned, duration.Length, false);
                return unit > Unit.Day ? ExactSum.Divide(end - zoned.Time, Clock.LengthOf(unit))
                    : Length.Between(zoned.Time, end, zoned.Calendar, zoned.Zone, unit).Total(zoned.Time, end, new(zoned.Local, zoned.Calendar, zoned.Zone), unit);
            case JsPlainDate date:
                var (from, to) = SpanOf(duration, date);
                return from == to ? 0 : Length.Between(Clock.WithinLocal(from), Clock.WithinLocal(to), date.Calendar, unit).Total(from, to, new(from, date.Calendar), unit);
        }

        return duration.Largest < Unit.Day || unit < Unit.Day ? throw Runtime.RangeError("Years, months and weeks need relativeTo") : ExactSum.Divide(JsDuration.TimeOf(duration.Parts, Unit.Day), Clock.LengthOf(unit));
    }
}
