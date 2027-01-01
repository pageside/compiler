using System.Globalization;
using System.Numerics;
using System.Text;

namespace Pageside.Engine;

// Number, BigInt, Boolean and Math
public sealed partial class Realm
{
    private const string Digits = "0123456789abcdefghijklmnopqrstuvwxyz";

    private static object? Unwrap(object? value) => value is JsWrapper wrapper ? wrapper.Value : value;

    private void AddNumbers()
    {
        static double Convert(Args a) => a.Count == 0 ? 0 : Runtime.ToNumeric(a[0]) is var number && number is BigInteger big ? Runtime.ToDouble(big) : (double)number;
        var type = Constructor("Number", 1, NumberPrototype, (_, a) => Runtime.Box(Convert(a)), (_, a) => new JsWrapper(NumberPrototype, Runtime.Box(Convert(a))));
        foreach (var (name, value) in (ReadOnlySpan<(string, double)>)[("MAX_SAFE_INTEGER", 9007199254740991), ("MIN_SAFE_INTEGER", -9007199254740991), ("MAX_VALUE", double.MaxValue),
            ("MIN_VALUE", double.Epsilon), ("EPSILON", Math.Pow(2, -52)), ("POSITIVE_INFINITY", double.PositiveInfinity), ("NEGATIVE_INFINITY", double.NegativeInfinity), ("NaN", double.NaN)])
        {
            type.Define(name, Runtime.Box(value), P.None);
        }

        Method(type, "isFinite", 1, (_, a) => Runtime.Box(a[0] is double d && double.IsFinite(d)));
        Method(type, "isNaN", 1, (_, a) => Runtime.Box(a[0] is double d && double.IsNaN(d)));
        Method(type, "isInteger", 1, (_, a) => Runtime.Box(a[0] is double d && double.IsInteger(d)));
        Method(type, "isSafeInteger", 1, (_, a) => Runtime.Box(a[0] is double d && double.IsInteger(d) && Math.Abs(d) <= 9007199254740991));

        void Add(string name, int length, Func<double, Args, object?> code) => Method(NumberPrototype, name, length, (self, a) =>
            code(Unwrap(self) is double d ? d : throw Runtime.TypeError($"Number.prototype.{name} requires that 'this' be a Number"), a));
        Add("valueOf", 0, (value, _) => Runtime.Box(value));
        Add("toString", 1, (value, a) => ToRadix(value, a[0] is null ? 10 : RadixOf(a[0])));
        Add("toLocaleString", 0, (value, a) => WriteNumber(Amount.Of(value), a[0], a[1]));
        Add("toFixed", 1, (value, a) =>
        {
            var digits = Runtime.ToInteger(a[0]);
            return digits is < 0 or > 100 ? throw Runtime.RangeError("toFixed() digits argument must be between 0 and 100")
                : !double.IsFinite(value) || Math.Abs(value) >= 1e21 ? Runtime.ToStr(value)
                : ToFixed(value, (int)digits);
        });
        Add("toExponential", 1, (value, a) =>
        {
            var count = Runtime.ToInteger(a[0]);
            if (!double.IsFinite(value))
            {
                return Runtime.ToStr(value);
            }

            if (count is < 0 or > 100)
            {
                throw Runtime.RangeError("toExponential() argument must be between 0 and 100");
            }

            var (digits, point) = value == 0 ? (new string('0', a[0] is null ? 1 : (int)count + 1), 1)
                : a[0] is null ? Runtime.DigitsOf(Math.Abs(value).ToString("R", CultureInfo.InvariantCulture)) : Round(Math.Abs(value), (int)count + 1);
            return (value < 0 ? "-" : "") + WithExponent(digits, point - 1);
        });
        Add("toPrecision", 1, (value, a) =>
        {
            if (a[0] is null)
            {
                return Runtime.ToStr(value);
            }

            var count = Runtime.ToInteger(a[0]);
            if (!double.IsFinite(value))
            {
                return Runtime.ToStr(value);
            }

            if (count is < 1 or > 100)
            {
                throw Runtime.RangeError("toPrecision() argument must be between 1 and 100");
            }

            var (digits, point) = value == 0 ? (new string('0', (int)count), 1) : Round(Math.Abs(value), (int)count);
            return (value < 0 ? "-" : "") + (point - 1 < -6 || point - 1 >= count ? WithExponent(digits, point - 1)
                : point == digits.Length ? digits
                : point > 0 ? $"{digits[..point]}.{digits[point..]}"
                : $"0.{new string('0', -point)}{digits}");
        });

        var boolean = Constructor("Boolean", 1, BooleanPrototype, (_, a) => Runtime.Box(Runtime.Truthy(a[0])), (_, a) => new JsWrapper(BooleanPrototype, Runtime.Box(Runtime.Truthy(a[0]))));
        static bool Truth(object? self) => Unwrap(self) is bool truth ? truth : throw Runtime.TypeError("This method requires that 'this' be a Boolean");
        Method(BooleanPrototype, "valueOf", 0, (self, _) => Runtime.Box(Truth(self)));
        Method(BooleanPrototype, "toString", 0, (self, _) => Runtime.ToStr(Truth(self)));

        Method(Global, "isNaN", 1, (_, a) => Runtime.Box(double.IsNaN(Runtime.ToNumber(a[0]))));
        Method(Global, "isFinite", 1, (_, a) => Runtime.Box(double.IsFinite(Runtime.ToNumber(a[0]))));
        Method(Global, "parseFloat", 1, (_, a) => Runtime.Box(ParseFloat(Runtime.ToStr(a[0]))));
        Method(Global, "parseInt", 2, (_, a) => Runtime.Box(ParseInt(Runtime.ToStr(a[0]), Runtime.ToInt32(a[1]))));
        type.Define("parseFloat", Global.Get("parseFloat"), P.Hidden);
        type.Define("parseInt", Global.Get("parseInt"), P.Hidden);
        foreach (var (name, value) in (ReadOnlySpan<(string, object?)>)[("undefined", null), ("NaN", double.NaN), ("Infinity", double.PositiveInfinity)])
        {
            Global.Define(name, value, P.None);
        }

        AddBigInt();
        AddMath();
    }

    private static int RadixOf(object? value) => Runtime.ToInteger(value) is >= 2 and <= 36 and var radix ? (int)radix : throw Runtime.RangeError("toString() radix must be between 2 and 36");

    private static string WithExponent(string digits, int exponent) => $"{digits[..1]}{(digits.Length > 1 ? "." : "")}{digits[1..]}e{(exponent < 0 ? "-" : "+")}{Math.Abs(exponent)}";

    private void AddBigInt()
    {
        static BigInteger Whole(double number) => double.IsInteger(number) ? new(number) : throw Runtime.RangeError($"The number {Runtime.ToStr(number)} cannot be converted to a BigInt because it is not an integer");
        var type = Constructor("BigInt", 1, BigIntPrototype, (_, a) => Runtime.ToPrimitive(a[0], "number") is var value && value is double number ? Whole(number) : Runtime.ToBigInt(value),
            (_, _) => throw Runtime.TypeError("BigInt is not a constructor"));
        foreach (var isSigned in (ReadOnlySpan<bool>)[true, false])
        {
            Method(type, isSigned ? "asIntN" : "asUintN", 2, (_, a) =>
            {
                var bits = Runtime.ToIndex(a[0], "Invalid value: not (convertible to) a safe integer");
                var big = Runtime.ToBigInt(a[1]);
                if (bits == 0)
                {
                    return BigInteger.Zero;
                }

                // One that already has room is as it was, and there is no number for the size of the others.
                if (big.GetBitLength() < bits && (isSigned || big.Sign >= 0))
                {
                    return big;
                }

                if (bits > Runtime.MaxBits)
                {
                    throw Runtime.TooManyBits();
                }

                var size = BigInteger.One << (int)bits;
                var rest = big & (size - 1);
                return isSigned && rest >= size >> 1 ? rest - size : rest;
            });
        }

        static BigInteger Self(object? self) => Unwrap(self) is BigInteger big ? big : throw Runtime.TypeError("This method requires that 'this' be a BigInt");
        Method(BigIntPrototype, "toString", 0, (self, a) =>
        {
            var big = Self(self);
            var radix = a[0] is null ? 10 : RadixOf(a[0]);
            return Runtime.TextOf(big, radix);
        });
        Method(BigIntPrototype, "valueOf", 0, (self, _) => Self(self));
        Method(BigIntPrototype, "toLocaleString", 0, (self, a) => WriteNumber(Amount.Of(Self(self)), a[0], a[1]));
        Tag(BigIntPrototype, "BigInt");
    }

    private void AddMath()
    {
        var math = new JsObject(ObjectPrototype);
        Global.Define("Math", math, P.Hidden);
        Tag(math, "Math");
        foreach (var (name, value) in (ReadOnlySpan<(string, double)>)[("PI", Math.PI), ("E", Math.E), ("LN2", 0.6931471805599453), ("LN10", 2.302585092994046), ("LOG2E", 1.4426950408889634), ("LOG10E", 0.4342944819032518),
            ("SQRT2", 1.4142135623730951), ("SQRT1_2", 0.7071067811865476)])
        {
            math.Define(name, value, P.None);
        }

        foreach (var (name, code) in (ReadOnlySpan<(string, Func<double, double>)>)[("abs", Math.Abs), ("ceil", Math.Ceiling), ("floor", Math.Floor), ("trunc", Math.Truncate), ("sqrt", Math.Sqrt), ("cbrt", CubeRoot),
            ("exp", Math.Exp), ("expm1", Expm1), ("log", Math.Log), ("log2", Math.Log2), ("log10", Math.Log10), ("log1p", Log1p),
            ("sin", Math.Sin), ("cos", Math.Cos), ("tan", Math.Tan), ("asin", Math.Asin), ("acos", Math.Acos), ("atan", Math.Atan), ("sinh", Math.Sinh), ("cosh", Math.Cosh), ("tanh", Math.Tanh),
            ("asinh", Math.Asinh), ("acosh", Math.Acosh), ("atanh", Math.Atanh),
            ("sign", x => double.IsNaN(x) || x == 0 ? x : Math.Sign(x)), ("fround", x => (float)x), ("f16round", x => (double)(Half)x),
            ("clz32", x => BitOperations.LeadingZeroCount((uint)Runtime.ToInt32(x))),
            ("round", x => Math.Floor(x) is var r && x - r >= 0.5 ? r + 1 is var up && up == 0 ? -0.0 : r + 1 : r == 0 ? x * 0 : r)])
        {
            Method(math, name, 1, (_, a) => Runtime.Box(code(Runtime.ToNumber(a[0]))));
        }

        Method(math, "atan2", 2, (_, a) => Runtime.Box(Math.Atan2(Runtime.ToNumber(a[0]), Runtime.ToNumber(a[1]))));
        Method(math, "pow", 2, (_, a) => Runtime.Box(Runtime.Power(Runtime.ToNumber(a[0]), Runtime.ToNumber(a[1]))));
        Method(math, "imul", 2, (_, a) => Runtime.Box(Runtime.ToInt32(a[0]) * Runtime.ToInt32(a[1])));
        Method(math, "random", 0, (_, _) => Random.Shared.NextDouble());
        static double[] All(Args a)
        {
            var numbers = new double[a.Count];
            for (var i = 0; i < numbers.Length; i++)
            {
                numbers[i] = Runtime.ToNumber(a[i]);
            }

            return numbers;
        }

        Method(math, "hypot", 2, (_, a) => Runtime.Box(Length(All(a))));
        Method(math, "max", 2, (_, a) => Best(a, double.NegativeInfinity, Math.Max));
        Method(math, "min", 2, (_, a) => Best(a, double.PositiveInfinity, Math.Min));
        Method(math, "sumPrecise", 1, (_, a) =>
        {
            var sum = new ExactSum();
            var steps = Runtime.Iterate(Runtime.IsNullish(a[0]) ? throw Runtime.TypeError($"{Runtime.Describe(a[0])} is not iterable") : a[0]);
            while (steps.MoveNext())
            {
                if (steps.Current is not double number)
                {
                    steps.CloseQuietly();
                    throw Runtime.TypeError($"{Runtime.Describe(steps.Current)} is not a number");
                }

                sum.Add(number);
            }

            return Runtime.Box(sum.Total);
        });
        static object? Best(Args a, double best, Func<double, double, double> choose)
        {
            for (var i = 0; i < a.Count; i++)
            {
                best = choose(best, Runtime.ToNumber(a[i]));
            }

            return Runtime.Box(best);
        }

        // Adds what each sum loses to the next one, as V8 does, so that the last digit is the same.
        static double Length(double[] numbers)
        {
            if (System.Array.Exists(numbers, double.IsInfinity))
            {
                return double.PositiveInfinity;
            }

            var (greatest, sum, lost) = (numbers.Aggregate(0.0, (most, x) => Math.Max(most, Math.Abs(x))), 0.0, 0.0);
            foreach (var number in numbers)
            {
                var square = number / greatest * (number / greatest) - lost;
                var next = sum + square;
                (lost, sum) = (next - sum - square, next);
            }

            return greatest == 0 ? 0 : Math.Sqrt(sum) * greatest;
        }

        // Some systems' cube root of 27 isn't 3. How far its cube is from x, without rounding, says how to correct it.
        static double CubeRoot(double x)
        {
            var root = Math.Cbrt(x);
            if (root == 0 || !double.IsNormal(x))
            {
                return root;
            }

            var square = root * root;
            var cube = square * root;
            var off = cube - x + Math.FusedMultiplyAdd(square, root, -cube) + Math.FusedMultiplyAdd(root, root, -square) * root;
            return root - off / (3 * square);
        }

        // Close to 0, 1 + x would lose most of x.
        static double Expm1(double x) => x == 0 ? x : Math.Abs(x) < 1e-5 ? x + x * x / 2 + x * x * x / 6 : Math.Exp(x) is var y && Math.Abs(x) < 0.5 ? (y - 1) * x / Math.Log(y) : y - 1;
        static double Log1p(double x) => x == 0 ? x : 1 + x is var y && y != 1 && Math.Abs(x) < 0.5 ? Math.Log(y) * x / (y - 1) : y == 1 ? x : Math.Log(y);
    }

    // Numbers as text

    // Halves go up, but most numbers that look like halves are a little more or less, so it has to be exact.
    private static string ToFixed(double value, int digits)
    {
        var text = Scaled(Math.Abs(value), digits).ToString(CultureInfo.InvariantCulture).PadLeft(digits + 1, '0');
        return (value < 0 ? "-" : "") + (digits == 0 ? text : $"{text[..^digits]}.{text[^digits..]}");
    }

    /// <summary>The whole number that is closest to a number, which isn't negative, times a power of ten.</summary>
    private static BigInteger Scaled(double value, int power)
    {
        var bits = BitConverter.DoubleToInt64Bits(value);
        var exponent = (int)(bits >> 52);
        var whole = new BigInteger((bits & 0xfffffffffffff) | (exponent == 0 ? 0 : 1L << 52));
        exponent = Math.Max(1, exponent) - 1075;
        var over = BigInteger.One;
        if (power >= 0)
        {
            whole *= BigInteger.Pow(10, power);
        }
        else
        {
            over = BigInteger.Pow(10, -power);
        }

        if (exponent >= 0)
        {
            whole <<= exponent;
        }
        else
        {
            over <<= -exponent;
        }

        return (whole * 2 + over) / (over * 2);
    }

    /// <summary>The first digits of a number that is more than 0, and how many that come before the point.</summary>
    private static (string Digits, int Point) Round(double value, int count)
    {
        // One less than it seems to be, because 1e-21 really is a little less, and more exact as 9.999e-22.
        var point = (int)Math.Floor(Math.Log10(value));
        while (true)
        {
            var digits = Scaled(value, count - point).ToString(CultureInfo.InvariantCulture);
            if (digits.Length == count)
            {
                return (digits, point);
            }

            // The logarithm was a little wrong, or 9.99 became 10.0.
            point += digits.Length > count ? 1 : -1;
        }
    }

    private static string ToRadix(double value, int radix)
    {
        if (radix == 10 || !double.IsFinite(value))
        {
            return Runtime.ToStr(value);
        }

        var (whole, part) = (Math.Truncate(Math.Abs(value)), Math.Abs(value) % 1);
        var text = new StringBuilder();
        do
        {
            text.Insert(0, Digits[(int)(whole % radix)]);
            whole = Math.Floor(whole / radix);
        }
        while (whole > 0);

        if (part > 0)
        {
            text.Append('.');
            var delta = Math.Max(0.5 * (Math.BitIncrement(Math.Abs(value)) - Math.Abs(value)), double.Epsilon);
            do
            {
                part *= radix;
                delta *= radix;
                var digit = (int)part;
                part -= digit;
                if (part > 0.5 && part + delta > 1)
                {
                    digit++;
                    part = 0;
                }

                text.Append(Digits[Math.Min(digit, radix - 1)]);
            }
            while (part >= delta);
        }

        return (value < 0 ? "-" : "") + text;
    }

    private static double ParseFloat(string text)
    {
        text = text.AsSpan().TrimStart(Runtime.Whitespace) is var rest && rest.Length == text.Length ? text : rest.ToString();
        var end = 0;
        if (end < text.Length && text[end] is '+' or '-')
        {
            end++;
        }

        if (text.AsSpan(end).StartsWith("Infinity"))
        {
            return text[0] == '-' ? double.NegativeInfinity : double.PositiveInfinity;
        }

        bool Digits()
        {
            var from = end;
            while (end < text.Length && char.IsAsciiDigit(text[end]))
            {
                end++;
            }

            return end > from;
        }

        var hasDigits = Digits();
        if (end < text.Length && text[end] == '.')
        {
            end++;
            hasDigits |= Digits();
        }

        if (!hasDigits)
        {
            return double.NaN;
        }

        var last = end;
        if (end < text.Length && text[end] is 'e' or 'E')
        {
            end++;
            if (end < text.Length && text[end] is '+' or '-')
            {
                end++;
            }

            last = Digits() ? end : last;
        }

        return Runtime.ParseNumber(text[..last]);
    }

    private static double ParseInt(string text, int radix)
    {
        var rest = text.AsSpan().TrimStart(Runtime.Whitespace);
        var isNegative = rest.StartsWith("-");
        if (isNegative || rest.StartsWith("+"))
        {
            rest = rest[1..];
        }

        if (radix is 0 or 16 && rest.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            rest = rest[2..];
            radix = 16;
        }

        radix = radix == 0 ? 10 : radix;
        double value = 0;
        var count = 0;
        while (count < rest.Length && Runtime.DigitOf(rest[count]) is var digit && digit < radix)
        {
            value = value * radix + digit;
            count++;
        }

        if (value > 9007199254740991)
        {
            // Too large to be exact on the way there.
            var big = BigInteger.Zero;
            foreach (var c in rest[..count])
            {
                big = big * radix + Runtime.DigitOf(c);
                if (big.GetBitLength() > 1024)
                {
                    // It is infinite, whatever comes after. To go on would take four times as long for twice as many digits.
                    break;
                }
            }

            value = Runtime.ToDouble(big);
        }

        return count == 0 || radix is < 2 or > 36 ? double.NaN : isNegative ? -value : value;
    }
}
