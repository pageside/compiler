using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;

namespace Pageside.Engine;

/// <summary>A number that is to be written: exactly its digits, and how many of them that are before the point. It can have fewer digits than that.</summary>
internal readonly record struct Amount(bool IsNegative, string Digits, int Point, bool IsNaN = false, bool IsInfinite = false)
{
    public bool IsZero => Digits == "" && !IsNaN && !IsInfinite;

    /// <summary>How many digits there are before the point, less one. For 0.01 it is -2.</summary>
    public int Magnitude => IsZero ? 0 : Point - 1;

    public Amount Times(int power) => IsZero || IsNaN || IsInfinite ? this : this with { Point = Point + power };

    private static Amount Of(bool isNegative, string digits, int point)
    {
        var first = digits.AsSpan().IndexOfAnyExcept('0');
        return first < 0 ? new(isNegative, "", 0) : new(isNegative, digits[first..].TrimEnd('0'), point - first);
    }

    public static Amount Of(double value)
    {
        if (!double.IsFinite(value))
        {
            return new(value < 0, "", 0, double.IsNaN(value), double.IsInfinity(value));
        }

        if (value == 0)
        {
            return new(double.IsNegative(value), "", 0);
        }

        var (digits, point) = Runtime.DigitsOf(Math.Abs(value).ToString("R", CultureInfo.InvariantCulture));
        return Of(value < 0, digits, point);
    }

    public static Amount Of(BigInteger value) => Runtime.TextOf(BigInteger.Abs(value)) is var digits ? Of(value.Sign < 0, digits, digits.Length) : default;

    /// <summary>What a value is as a number. All digits of a text count, also those that a number has no place for.</summary>
    public static Amount Of(object? value)
    {
        value = Runtime.ToPrimitive(value, "number");
        if (value is BigInteger big)
        {
            return Of(big);
        }

        if (value is not (string or Rope))
        {
            return Of(Runtime.ToNumber(value));
        }

        var text = Runtime.ToStr(value).Trim(Runtime.Whitespace.ToCharArray());
        var isNegative = text.StartsWith('-');
        var number = text.AsSpan(isNegative || text.StartsWith('+') ? 1 : 0);
        if (number.IsEmpty || !char.IsAsciiDigit(number[0]) && number[0] != '.' || number.ContainsAny("xXoObB") || double.IsNaN(Runtime.ToNumber(text)))
        {
            return Of(Runtime.ToNumber(text));
        }

        if (double.IsInfinity(Runtime.ToNumber(text)))
        {
            return new(isNegative, "", 0, IsInfinite: true);
        }

        var end = number.IndexOfAny('e', 'E');
        var power = end < 0 ? BigInteger.Zero : BigInteger.Parse(number[(end + 1)..], CultureInfo.InvariantCulture);
        number = end < 0 ? number : number[..end];
        var point = number.IndexOf('.');
        var digits = number.ToString().Replace(".", "");
        var amount = Of(isNegative, digits, point < 0 ? digits.Length : point);
        return amount.IsZero ? amount : power + amount.Point < -100000 ? new(isNegative, "", 0) : amount.Times((int)power);
    }

    /// <summary>Rounds it, so that the last digit is for a power of ten, or for a step that is a number of them.</summary>
    public Amount Round(int last, string mode, int step = 1)
    {
        var count = Point - last;
        if (IsNaN || IsInfinite || IsZero || count >= Digits.Length && step == 1)
        {
            return this;
        }

        var kept = count <= 0 ? BigInteger.Zero : BigInteger.Parse(Digits.AsSpan(0, Math.Min(count, Digits.Length)), CultureInfo.InvariantCulture) * BigInteger.Pow(10, Math.Max(0, count - Digits.Length));
        var rest = count >= Digits.Length || count < 0 ? "" : Digits[count..];
        kept = BigInteger.DivRem(kept, step, out var over);

        // How what is taken away compares with half a step: -1, 0 or 1.
        var isExact = over.IsZero && rest == "" && count >= 0;
        var half = (over * 2).CompareTo(step) is var order && over * 2 == step - 1 ? rest == "" ? -1 : Math.Sign(string.CompareOrdinal(rest, "5")) : order == 0 && rest != "" ? 1 : order;
        var isUp = !isExact && Rounding.IsUp(mode, IsNegative, half, kept.IsEven);
        var digits = ((isUp ? kept + 1 : kept) * step).ToString(CultureInfo.InvariantCulture);
        return Of(IsNegative, digits, digits.Length + last);
    }

    /// <summary>The digits before the point, and at least some after it.</summary>
    public (string Whole, string Part) Write(int minimum) => IsZero ? ("0", new('0', minimum))
        : (Point <= 0 ? "0" : Digits.Length >= Point ? Digits[..Point] : Digits.PadRight(Point, '0'), (Point >= Digits.Length ? "" : Point >= 0 ? Digits[Point..] : new string('0', -Point) + Digits).PadRight(minimum, '0'));
}

/// <summary>How many digits a number is written with.</summary>
internal sealed record Rounding
{
    public int MinimumWhole { get; init; } = 1;
    public int MinimumPart { get; init; }
    public int MaximumPart { get; init; }
    public int MinimumDigits { get; init; }

    /// <summary>The greatest number of digits, not counting zeros before them, or 0 when it only depends on the point.</summary>
    public int MaximumDigits { get; init; }

    /// <summary>Whether the digits after the point count too, when there is a greatest number of digits.</summary>
    public bool HasParts { get; init; } = true;

    /// <summary>Whether a number that isn't exact gets a larger distance from zero.</summary>
    /// <param name="half">How what is taken away compares with half a step: -1, 0 or 1.</param>
    /// <param name="isEven">Whether the number of steps is even when it isn't larger.</param>
    public static bool IsUp(string mode, bool isNegative, int half, bool isEven) => mode switch
    {
        "ceil" => !isNegative,
        "floor" => isNegative,
        "expand" => true,
        "trunc" => false,
        _ when half != 0 => half > 0,
        "halfCeil" => !isNegative,
        "halfFloor" => isNegative,
        "halfExpand" => true,
        "halfTrunc" => false,
        _ => !isEven,
    };

    public string Priority { get; init; } = "auto";
    public int Step { get; init; } = 1;
    public string Mode { get; init; } = "halfExpand";
    public bool HidesZeros { get; init; }

    /// <summary>Rounds a number, and tells how many digits there have to be after the point.</summary>
    public (Amount Amount, int MinimumPart) Round(Amount amount)
    {
        if (MaximumDigits == 0)
        {
            return (amount.Round(-MaximumPart, Mode, Step), MinimumPart);
        }

        var last = amount.Magnitude + 1 - MaximumDigits;
        var isByDigits = !HasParts || (Priority == "lessPrecision" ? last > -MaximumPart : last <= -MaximumPart);
        if (!isByDigits)
        {
            return (amount.Round(-MaximumPart, Mode, Step), MinimumPart);
        }

        var rounded = amount.Round(last, Mode);
        return (rounded, Math.Max(0, MinimumDigits - 1 - rounded.Magnitude));
    }

    public (Amount Amount, string Whole, string Part) Write(Amount amount)
    {
        var (rounded, minimum) = Round(amount);
        var (whole, part) = rounded.Write(minimum);
        return (rounded, whole.PadLeft(MinimumWhole, '0'), HidesZeros && part.AsSpan().TrimEnd('0').IsEmpty ? "" : part);
    }
}

/// <summary>Finds which form of a word that is right for a number, such as one for 1 day, and other for 2 days.</summary>
internal sealed class Plurals
{
    private static readonly ConcurrentDictionary<(string, bool), Plurals> s_all = new();
    private readonly List<(string Form, List<List<Condition>> Any)> _rules = [];
    private readonly Dictionary<string, string> _ranges = [];

    // Such as n % 10 = 2..4,7.
    private sealed record Condition(char Operand, int Modulo, bool IsEqual, List<(int From, int To)> Values);

    private Plurals(LocaleTexts locale, bool isOrder)
    {
        foreach (var rule in (locale.Shared(isOrder ? "order" : "count") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var end = rule.IndexOf(':');
            _rules.Add((rule[..end], [.. rule[(end + 1)..].Split(" or ").Select(all => all.Split(" and ").Select(Read).ToList())]));
        }

        foreach (var range in (isOrder ? null : locale.Shared("range"))?.Split(';') ?? [])
        {
            var parts = range.Split('=');
            _ranges[parts[0]] = parts[1];
        }

        static Condition Read(string text)
        {
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var hasModulo = parts[1] == "%";
            return new(parts[0][0], hasModulo ? int.Parse(parts[2], CultureInfo.InvariantCulture) : 0, parts[^2] == "=", [.. parts[^1].Split(',').Select(range =>
            {
                var ends = range.Split("..").Select(e => int.Parse(e, CultureInfo.InvariantCulture)).ToList();
                return (ends[0], ends[^1]);
            })]);
        }
    }

    public static Plurals Of(LocaleTexts locale, bool isOrder = false) => s_all.GetOrAdd((locale.Locale, isOrder), _ => new(locale, isOrder));

    /// <summary>All forms that there are.</summary>
    public IEnumerable<string> Forms => _rules.Select(r => r.Form).Append("other");

    /// <summary>The form for a number that is written with some digits, and maybe with a power of ten, such as 1.2 million.</summary>
    public string Find(string whole, string part, int power = 0)
    {
        if (power > 0)
        {
            (whole, part) = (whole + part.PadRight(power, '0')[..power], part.Length > power ? part[power..] : "");
        }

        foreach (var (form, any) in _rules)
        {
            if (any.Exists(all => all.TrueForAll(IsTrue)))
            {
                return form;
            }
        }

        return "other";

        bool IsTrue(Condition condition)
        {
            var isWhole = part.AsSpan().TrimEnd('0').IsEmpty;
            var digits = condition.Operand switch
            {
                'n' or 'i' => whole,
                'v' => part.Length.ToString(CultureInfo.InvariantCulture),
                'w' => part.TrimEnd('0').Length.ToString(CultureInfo.InvariantCulture),
                'f' => part,
                't' => part.TrimEnd('0'),
                _ => power.ToString(CultureInfo.InvariantCulture),
            };
            var number = digits == "" ? BigInteger.Zero : BigInteger.Parse(digits, CultureInfo.InvariantCulture);
            number = condition.Modulo == 0 ? number : number % condition.Modulo;
            return (condition.Operand != 'n' || isWhole) && condition.Values.Exists(v => number >= v.From && number <= v.To) == condition.IsEqual
                || condition.Operand == 'n' && !isWhole && !condition.IsEqual;
        }
    }

    public string FindRange(string from, string to) => _ranges.GetValueOrDefault($"{from}-{to}", to);
}
