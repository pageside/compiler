using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;

namespace Pageside.Engine;

/// <summary>Operators that can be given a BigInt.</summary>
public enum Operator { Add, Subtract, Multiply, Divide, Remainder, Power, Or, And, Xor, ShiftLeft, ShiftRight }

public static unsafe partial class Runtime
{
    private static readonly ConcurrentDictionary<string, object> s_bigInts = new();

    /// <summary>How many bits a BigInt can have. .NET can't be stopped while it calculates, and with more it takes too long.</summary>
    internal const int MaxBits = 1 << 20;

    internal static JsException TooManyBits() => RangeError("Maximum BigInt size exceeded");

    /// <summary>A number that is written in the code, without its n.</summary>
    public static object BigInt(string text) => s_bigInts.GetOrAdd(text, static text => ParseBigInt(text)!);

    /// <summary>What a text says, or null if it isn't a whole number.</summary>
    internal static object? ParseBigInt(string text)
    {
        var span = text.AsSpan().Trim(Whitespace);
        if (span.IsEmpty)
        {
            return BigInteger.Zero;
        }

        if (span.Length > 2 && span[0] == '0' && (span[1] | 32) is 'x' or 'o' or 'b')
        {
            var radix = (span[1] | 32) switch { 'x' => 16, 'o' => 8, _ => 2 };
            var whole = BigInteger.Zero;
            foreach (var c in span[2..])
            {
                CheckStopped();
                var digit = DigitOf(c);
                if (digit >= radix)
                {
                    return null;
                }

                whole = whole * radix + digit;
                if (whole.GetBitLength() > MaxBits)
                {
                    throw TooManyBits();
                }
            }

            return whole;
        }

        // Each digit is more than three bits.
        return span.Length > MaxBits / 3 ? throw TooManyBits()
            : BigInteger.TryParse(span, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var big) ? big : null;
    }

    /// <summary>A number as text. .NET takes four times as long for twice as many digits, so a long one is made of shorter ones.</summary>
    internal static string TextOf(BigInteger value, int radix = 10)
    {
        return value.Sign < 0 ? $"-{Digits(-value, 0)}" : Digits(value, 0);

        string Digits(BigInteger rest, int count)
        {
            CheckStopped();
            var bits = rest.GetBitLength();
            if (bits > 4096)
            {
                var half = (int)(bits / Math.Log2(radix) / 2);
                var high = BigInteger.DivRem(rest, BigInteger.Pow(radix, half), out var low);
                return Digits(high, Math.Max(0, count - half)) + Digits(low, half);
            }

            if (radix == 10)
            {
                return rest.ToString(CultureInfo.InvariantCulture).PadLeft(count, '0');
            }

            var text = new Stack<char>();
            do
            {
                rest = BigInteger.DivRem(rest, radix, out var digit);
                text.Push("0123456789abcdefghijklmnopqrstuvwxyz"[(int)digit]);
            }
            while (!rest.IsZero);

            return string.Concat(text).PadLeft(count, '0');
        }
    }

    /// <summary>The closest number. The one that .NET gives can be the next one.</summary>
    internal static double ToDouble(BigInteger big) => big.GetBitLength() <= 53 ? (double)big
        : big.GetBitLength() > 1024 ? big.Sign * double.PositiveInfinity : double.Parse(big.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>What a value is as a BigInt. Numbers have to be converted by the script itself.</summary>
    internal static BigInteger ToBigInt(object? value)
    {
        value = ToPrimitive(value, "number");
        return value switch
        {
            BigInteger big => big,
            bool truth => truth ? BigInteger.One : BigInteger.Zero,
            string or Rope => ParseBigInt(ToStr(value)) is BigInteger big ? big : throw Error(Realm.Current.SyntaxErrorPrototype, $"Cannot convert {ToStr(value)} to a BigInt"),
            _ => throw TypeError($"Cannot convert {Describe(value)} to a BigInt"),
        };
    }

    /// <summary>A number or a BigInt.</summary>
    public static object ToNumeric(object? value)
    {
        if (value is double)
        {
            return value;
        }

        value = ToPrimitive(value, "number");
        return value is BigInteger ? value : Box(ToNumber(value));
    }

    public static object Calculate(object? a, object? b, Operator name)
    {
        a = ToNumeric(a);
        b = ToNumeric(b);
        if (a is double x && b is double y)
        {
            return name switch
            {
                Operator.Add => Box(x + y),
                Operator.Subtract => Box(x - y),
                Operator.Multiply => Box(x * y),
                Operator.Divide => Box(x / y),
                Operator.Remainder => Box(x % y),
                Operator.Power => Box(Power(x, y)),
                Operator.Or => Box(ToInt32(x) | ToInt32(y)),
                Operator.And => Box(ToInt32(x) & ToInt32(y)),
                Operator.Xor => Box(ToInt32(x) ^ ToInt32(y)),
                Operator.ShiftLeft => Box(ToInt32(x) << (ToInt32(y) & 31)),
                _ => Box(ToInt32(x) >> (ToInt32(y) & 31)),
            };
        }

        if (a is not BigInteger big || b is not BigInteger other)
        {
            throw TypeError("Cannot mix BigInt and other types, use explicit conversions");
        }

        return name switch
        {
            Operator.Add => big + other,
            Operator.Subtract => big - other,
            Operator.Multiply => big.GetBitLength() + other.GetBitLength() > MaxBits ? throw TooManyBits() : big * other,
            Operator.Divide => other.IsZero ? throw RangeError("Division by zero") : BigInteger.Divide(big, other),
            Operator.Remainder => other.IsZero ? throw RangeError("Division by zero") : BigInteger.Remainder(big, other),
            Operator.Power => other.Sign < 0 ? throw RangeError("Exponent must be non-negative") : Raise(big, other),
            Operator.Or => big | other,
            Operator.And => big & other,
            Operator.Xor => big ^ other,
            Operator.ShiftLeft => Shift(big, other),
            _ => Shift(big, -other),
        };

        // The bits of the result are at least those after the first one, as many times.
        static BigInteger Raise(BigInteger big, BigInteger by) =>
            BigInteger.Abs(big) <= 1 ? by.IsZero || !big.IsZero && by.IsEven ? BigInteger.One : big
            : (BigInteger.Abs(big).GetBitLength() - 1) * by >= MaxBits ? throw TooManyBits() : BigInteger.Pow(big, (int)by);

        static BigInteger Shift(BigInteger big, BigInteger by) =>
            by.Sign >= 0 ? big.IsZero ? big : big.GetBitLength() + by > MaxBits ? throw TooManyBits() : big << (int)by
            : by < -MaxBits ? big.Sign < 0 ? BigInteger.MinusOne : BigInteger.Zero : big >> (int)-by;
    }

    public static double ShiftUnsigned(object? a, object? b)
    {
        a = ToNumeric(a);
        b = ToNumeric(b);
        return a is double x && b is double y ? (uint)ToInt32(x) >> (ToInt32(y) & 31) : throw TypeError("BigInts have no unsigned right shift, use >> instead");
    }

    public static object Negate(object? value)
    {
        var number = ToNumeric(value);
        return number is BigInteger big ? -big : Box(-(double)number);
    }

    public static object Invert(object? value)
    {
        var number = ToNumeric(value);
        return number is BigInteger big ? -big - 1 : Box(~ToInt32((double)number));
    }

    /// <summary>One more, or one less.</summary>
    public static object Step(object? numeric, int by) => numeric is BigInteger big ? big + by : Box((double)numeric! + by);

    /// <summary>Compares when at least one is a BigInt. Nothing if one isn't a number.</summary>
    private static int? CompareBig(object? a, object? b)
    {
        if (a is not BigInteger big)
        {
            return -CompareBig(b, a);
        }

        if (b is string or Rope)
        {
            return ParseBigInt(ToStr(b)) is BigInteger parsed ? big.CompareTo(parsed) : null;
        }

        if (b is BigInteger other)
        {
            return big.CompareTo(other);
        }

        var number = ToNumber(b);
        if (!double.IsFinite(number))
        {
            return double.IsNaN(number) ? null : number > 0 ? -1 : 1;
        }

        var whole = Math.Floor(number);
        return big.CompareTo(new BigInteger(whole)) is var order && order == 0 && whole != number ? -1 : order;
    }
}
