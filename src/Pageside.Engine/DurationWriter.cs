namespace Pageside.Engine;

/// <summary>How one unit of a duration is written.</summary>
/// <param name="Style">long, short, narrow, numeric, 2-digit, or fraction when it is digits after the unit before it.</param>
/// <param name="IsAlways">Whether it is written also when there is nothing of it.</param>
internal readonly record struct UnitForm(string Style, bool IsAlways)
{
    public bool IsNumeric => Style is "numeric" or "2-digit";
}

/// <summary>Writes durations in the way that is usual in a language, such as "1 hr, 30 min" or "1:30:00".</summary>
internal sealed class DurationWriter(LocaleTexts locale, string digits, UnitForm[] forms, int? fractionDigits, Func<List<string>, List<Part>> join)
{
    private readonly Dictionary<(Unit Unit, bool IsSigned), NumberWriter> _writers = [];

    /// <summary>The parts of a duration. Where one is from is the unit that it says.</summary>
    public List<Part> Write(JsDuration duration)
    {
        var (all, isSigned) = (new List<List<Part>>(), true);
        for (var unit = Unit.Year; unit <= Unit.Nanosecond; unit++)
        {
            if (forms[(int)unit].IsNumeric)
            {
                if (WriteClock(duration, unit, isSigned) is { Count: > 0 } clock)
                {
                    all.Add(clock);
                }

                break;
            }

            var (amount, isLast) = (AmountOf(duration, unit), IsLast(unit));
            if (forms[(int)unit].IsAlways || !amount.IsZero)
            {
                all.Add(WriteUnit(duration, unit, amount, isSigned));
                isSigned = false;
            }

            if (isLast)
            {
                break;
            }
        }

        var next = 0;
        return [.. join([.. all.Select(NumberWriter.TextOf)]).SelectMany(p => p.Type == "element" ? all[next++] : [p])];
    }

    // Hours, minutes and seconds with colons between them.
    private List<Part> WriteClock(JsDuration duration, Unit first, bool isSigned)
    {
        bool Has(Unit unit) => first <= unit && (forms[(int)unit].IsAlways || !AmountOf(duration, unit).IsZero);
        var (hasHours, hasSeconds) = (Has(Unit.Hour), Has(Unit.Second));
        var hasMinutes = Has(Unit.Minute) || hasHours && hasSeconds;
        var parts = new List<Part>();
        foreach (var (unit, isShown, separator) in (ReadOnlySpan<(Unit, bool, string?)>)[(Unit.Hour, hasHours, null), (Unit.Minute, hasMinutes, hasHours ? "hm" : null), (Unit.Second, hasSeconds, hasMinutes ? "ms" : null)])
        {
            if (!isShown)
            {
                continue;
            }

            if (separator is not null)
            {
                parts.Add(new("literal", locale.Get('u', $"time/{separator}")?.Trim('h', 'm', 's') ?? ":"));
            }

            parts.AddRange(WriteUnit(duration, unit, AmountOf(duration, unit), isSigned));
            isSigned = false;
        }

        return parts;
    }

    // The first one has the sign of them all, also when it is zero.
    private List<Part> WriteUnit(JsDuration duration, Unit unit, Amount amount, bool isSigned)
    {
        if (!_writers.TryGetValue((unit, isSigned), out var writer))
        {
            _writers[(unit, isSigned)] = writer = new(locale, digits, OptionsFor(unit, isSigned));
        }

        amount = amount.IsZero ? new(duration.Sign < 0, "", 0) : amount;
        return [.. writer.Write(amount).Select(p => p with { Source = Realm.s_unitNames[(int)unit] })];
    }

    private NumberOptions OptionsFor(Unit unit, bool isSigned)
    {
        var form = forms[(int)unit];
        var hasFraction = unit == Unit.Second && form.IsNumeric || IsLast(unit);
        var options = new NumberOptions
        {
            SignDisplay = isSigned ? "auto" : "never",
            Rounding = new()
            {
                MinimumWhole = form.Style == "2-digit" ? 2 : 1,
                MinimumPart = hasFraction ? fractionDigits ?? 0 : 0,
                MaximumPart = hasFraction ? fractionDigits ?? 9 : form.IsNumeric ? 3 : 0,
                Mode = hasFraction ? "trunc" : "halfExpand",
            },
        };
        return form.IsNumeric ? options with { Grouping = "false" } : options with { Style = "unit", Unit = Realm.s_unitNames[(int)unit], UnitDisplay = form.Style };
    }

    // Whether the units after this one are its fraction.
    private bool IsLast(Unit unit) => unit is >= Unit.Second and < Unit.Nanosecond && forms[(int)unit + 1].Style == "fraction";

    private Amount AmountOf(JsDuration duration, Unit unit)
    {
        if (!IsLast(unit))
        {
            return Amount.Of(duration[unit]);
        }

        // Milliseconds are three steps of the point from nanoseconds, and so on.
        return Amount.Of((System.Numerics.BigInteger)JsDuration.TimeOf(duration.Parts, unit)).Times(-3 * (Unit.Nanosecond - unit));
    }
}
