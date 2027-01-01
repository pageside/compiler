using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;

namespace Pageside.Engine;

/// <summary>What the operators of JavaScript do. The code that is made from scripts calls these.</summary>
public static unsafe partial class Runtime
{
    public static readonly object True = true, False = false;
    private static readonly object[] s_numbers = [.. Enumerable.Range(-1, 8194).Select(i => (object)(double)i)];
    private static readonly string[] s_numberTexts = [.. Enumerable.Range(0, 1024).Select(i => string.Intern(i.ToString(CultureInfo.InvariantCulture)))];
    private static readonly string[] s_charTexts = [.. Enumerable.Range(0, 256).Select(i => string.Intern(((char)i).ToString()))];

    // Boxes

    public static object Box(bool value) => value ? True : False;

    public static object Box(int value) => (uint)(value + 1) < (uint)s_numbers.Length ? s_numbers[value + 1] : (double)value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static object Box(double value)
    {
        var whole = (int)value;
        return whole == value && (uint)(whole + 1) < (uint)s_numbers.Length && (whole != 0 || !double.IsNegative(value)) ? s_numbers[whole + 1] : value;
    }

    public static string CharText(char c) => c < 256 ? s_charTexts[c] : c.ToString();

    // Errors

    public static JsException Error(JsObject prototype, string message)
    {
        var error = new JsError(prototype);
        error.Add("message", message, P.Hidden);
        error.Add("stack", $"{ToStr(prototype.Get("name"))}: {message}{Traces.Trace(Realm.Current)}", P.Hidden);
        return new(error);
    }

    public static JsException TypeError(string message) => Error(Realm.Current.TypeErrorPrototype, message);

    public static JsException RangeError(string message) => Error(Realm.Current.RangeErrorPrototype, message);

    /// <summary>What catch is given.</summary>
    public static object? Caught(Exception exception) => exception switch
    {
        JsException thrown => thrown.Value,
        TimeoutException => throw exception,
        InsufficientExecutionStackException => RangeError("Maximum call stack size exceeded").Value,
        _ => TypeError($"{exception.GetType().Name}: {exception.Message}").Value,
    };

    /// <summary>An error that waits for finally, or for something to be closed.</summary>
    public static object Kept(Exception exception) => exception is TimeoutException ? throw exception : exception;

    public static void Rethrow(object? exception) => ExceptionDispatchInfo.Throw((Exception)exception!);

    public static void Throw(object? value) => throw new JsException(value is Rope ? value.ToString() : value);

    /// <summary>import() of something that isn't known until the program runs. There are no files here to find it in.</summary>
    public static object? Import(object? name)
    {
        var promise = new JsPromise(Realm.Current);
        promise.Reject(TypeError($"Cannot find module '{(name is JsSymbol ? "" : ToStr(name))}'").Value);
        return promise;
    }

    public static void Interrupt() => throw new TimeoutException("The script was stopped.");

    /// <summary>For what can take long without calling a function in a script. Loops and functions in scripts check it themselves.</summary>
    public static void CheckStopped()
    {
        if (Realm.CurrentOrNone is { IsStopping: true })
        {
            Interrupt();
        }
    }

    // Conversions

    public static bool Truthy(object? value)
    {
        if (value is null || ReferenceEquals(value, False) || ReferenceEquals(value, Null.Value))
        {
            return false;
        }

        return value switch
        {
            string text => text.Length > 0,
            double number => number != 0 && !double.IsNaN(number),
            BigInteger big => !big.IsZero,
            _ => true,
        };
    }

    public static bool Truthy(double value) => value != 0 && !double.IsNaN(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsNullish(object? value) => value is null || ReferenceEquals(value, Null.Value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double ToNumber(object? value) => value is double number ? number : ToNumberSlow(value);

    private static double ToNumberSlow(object? value) => value switch
    {
        null => double.NaN,
        Null => 0,
        bool truth => truth ? 1 : 0,
        string text => ParseNumber(text),
        Rope rope => ParseNumber(rope.ToString()),
        JsSymbol => throw TypeError("Cannot convert a Symbol value to a number"),
        BigInteger => throw TypeError("Cannot convert a BigInt value to a number"),
        JsDate date when Realm.Current.IsUsual(date) => date.Time,
        JsObject => ToNumber(ToPrimitive(value, "number")),
        _ => throw NotAValue(value),
    };

    public static double ParseNumber(string text)
    {
        var span = text.AsSpan().Trim(Whitespace);
        if (span.IsEmpty)
        {
            return 0;
        }

        if (span.Length > 2 && span[0] == '0' && (span[1] | 32) is 'x' or 'o' or 'b')
        {
            var radix = (span[1] | 32) switch { 'x' => 16, 'o' => 8, _ => 2 };
            double whole = 0;
            foreach (var c in span[2..])
            {
                var digit = DigitOf(c);
                if (digit >= radix)
                {
                    return double.NaN;
                }

                whole = whole * radix + digit;
            }

            return whole;
        }

        var last = span[^1];
        if (last == 'y')
        {
            return span is "Infinity" or "+Infinity" ? double.PositiveInfinity : span is "-Infinity" ? double.NegativeInfinity : double.NaN;
        }

        return last is >= '0' and <= '9' or '.' && double.TryParse(span, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var number)
            ? number : double.NaN;
    }

    public const string Whitespace = "\t\n\v\f\r \u00a0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000\ufeff";

    private static ReadOnlySpan<char> Trim(this ReadOnlySpan<char> text, string characters) => MemoryExtensions.Trim(text, characters.AsSpan());

    public static int DigitOf(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'z' => c - 'a' + 10,
        >= 'A' and <= 'Z' => c - 'A' + 10,
        _ => 99,
    };

    public static int ToInt32(object? value) => ToInt32(ToNumber(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ToInt32(double value)
    {
        // What doesn't fit becomes the least or the most there is, and on some processors what isn't a number becomes 0.
        var whole = double.ConvertToIntegerNative<long>(value);
        return whole is > long.MinValue / 2 and < long.MaxValue / 2 ? (int)whole : ToInt32Slow(value);
    }

    private static int ToInt32Slow(double value)
    {
        if (!double.IsFinite(value))
        {
            return 0;
        }

        return Math.Abs(value) < 9e18 ? (int)(long)value : (int)(uint)(BigInteger.Remainder(new(Math.Truncate(value)), 4294967296) is var rest && rest.Sign < 0 ? rest + 4294967296 : rest);
    }

    /// <summary>A whole number, where what isn't a number is 0.</summary>
    public static double ToInteger(object? value)
    {
        var number = ToNumber(value);
        return double.IsNaN(number) ? 0 : Math.Truncate(number);
    }

    /// <summary>The length of something that looks like an array.</summary>
    public static double LengthOf(JsObject o) => o is JsArray { IsArguments: false } array ? array.Length : Math.Clamp(ToInteger(o.Get("length")), 0, 9007199254740991);

    /// <summary>A length, where what is less than nothing is 0.</summary>
    public static double ToLength(object? value) => Math.Clamp(ToInteger(value), 0, 9007199254740991);

    /// <summary>What the length of an array is set to.</summary>
    public static uint ToArrayLength(object? value)
    {
        var length = (uint)ToInt32(value);
        return length == ToNumber(value) ? length : throw RangeError("Invalid array length");
    }

    /// <summary>A place in a list, or a size. Nothing is 0.</summary>
    public static double ToIndex(object? value, string error = "Invalid index")
    {
        var index = ToInteger(value);
        return index is >= 0 and <= 9007199254740991 ? index : throw RangeError(error);
    }

    public static int ToLength(object? value, string error)
    {
        var number = ToNumber(value);
        return number is >= 0 and < 100_000_000 && number == Math.Floor(number) ? (int)number : throw RangeError(error);
    }

    public static string ToStr(object? value) => value as string ?? ToStrSlow(value);

    private static string ToStrSlow(object? value) => value switch
    {
        null => "undefined",
        string text => text,
        double number => ToStr(number),
        Rope or Null => value.ToString()!,
        bool truth => truth ? "true" : "false",
        BigInteger big => TextOf(big),
        JsSymbol => throw TypeError("Cannot convert a Symbol value to a string"),
        JsObject => ToStr(ToPrimitive(value, "string")),
        _ => throw NotAValue(value),
    };

    // A mistake in the engine, or a function in C# that gives something else than it should.
    private static InvalidOperationException NotAValue(object value) => new($"{value.GetType()} isn't a value in JavaScript.");

    public static string ToStr(bool value) => value ? "true" : "false";

    public static string ToStr(int value) => (uint)value < (uint)s_numberTexts.Length ? s_numberTexts[value] : value.ToString(CultureInfo.InvariantCulture);

    public static string ToStr(double value)
    {
        var whole = (int)value;
        if (whole == value)
        {
            return ToStr(whole);
        }

        if (!double.IsFinite(value))
        {
            return double.IsNaN(value) ? "NaN" : value > 0 ? "Infinity" : "-Infinity";
        }

        // The digits are the same as in JavaScript, but not when there is an exponent.
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        if (Math.Abs(value) >= 1e-4 && !text.Contains('E'))
        {
            return text;
        }

        var sign = value < 0 ? "-" : "";
        var (digits, n) = DigitsOf(text);
        return sign + n switch
        {
            > 0 and <= 21 when digits.Length <= n => digits.PadRight(n, '0'),
            > 0 and <= 21 => $"{digits[..n]}.{digits[n..]}",
            > -6 and <= 0 => "0." + new string('0', -n) + digits,
            _ => $"{digits[..1]}{(digits.Length > 1 ? "." + digits[1..] : "")}e{(n > 0 ? "+" : "-")}{Math.Abs(n - 1)}",
        };
    }

    /// <summary>The digits of a number that .NET has written, and how many of them that come before the point.</summary>
    internal static (string Digits, int Point) DigitsOf(string text)
    {
        var e = text.IndexOf('E');
        var number = (e < 0 ? text : text[..e]).TrimStart('-');
        var exponent = e < 0 ? 0 : int.Parse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var point = number.IndexOf('.');
        var digits = number.Replace(".", "");
        var n = (point < 0 ? number.Length : point) + exponent;
        var zeros = digits.Length - digits.TrimStart('0').Length;
        digits = digits[zeros..].TrimEnd('0');
        return (digits, n - zeros);
    }

    public static object? ToPrimitive(object? value, string hint = "default")
    {
        if (value is not JsObject o)
        {
            return value;
        }

        EnsureStack();
        var convert = o.Get(JsSymbol.ToPrimitive);
        if (!IsNullish(convert))
        {
            if (!IsCallable(convert))
            {
                throw TypeError($"{Describe(convert)} is not a function");
            }

            return Call(convert, o, hint) is var primitive and not JsObject ? primitive : throw TypeError("Cannot convert object to primitive value");
        }

        return OrdinaryToPrimitive(o, hint);
    }

    internal static object? OrdinaryToPrimitive(JsObject o, string hint)
    {
        foreach (var name in (ReadOnlySpan<string>)(hint == "string" ? ["toString", "valueOf"] : ["valueOf", "toString"]))
        {
            if (o.Get(name) is var method && IsCallable(method) && Call(method, o) is var primitive and not JsObject)
            {
                return primitive;
            }
        }

        throw TypeError("Cannot convert object to primitive value");
    }

    /// <summary>The name of a property: text or a symbol.</summary>
    public static object ToKey(object? value) => value switch
    {
        string or JsSymbol => value,
        double number => ToStr(number),
        JsObject => ToKey(ToPrimitive(value, "string")),
        _ => ToStr(value),
    };

    /// <summary>A key that is used twice is only made into text once. Numbers stay numbers, which is faster.</summary>
    public static object? KeepKey(object? key, object? target) => key is not JsObject ? key
        : target is null or Null ? throw TypeError($"Cannot read properties of {ToStr(target)} (reading '{Describe(key)}')") : ToKey(key);

    public static string KeyText(object key) => key as string ?? key.ToString()!;

    public static JsObject ToObject(object? value) => value switch
    {
        JsObject o => o,
        null or Null => throw TypeError("Cannot convert undefined or null to object"),
        _ => new JsWrapper(PrototypeOf(value)!, value is Rope ? value.ToString()! : value),
    };

    /// <summary>Where the methods of a value are, when it isn't an object.</summary>
    private static JsObject? PrototypeOf(object? value) => value switch
    {
        string or Rope => Realm.Current.StringPrototype,
        double => Realm.Current.NumberPrototype,
        bool => Realm.Current.BooleanPrototype,
        JsSymbol => Realm.Current.SymbolPrototype,
        BigInteger => Realm.Current.BigIntPrototype,
        _ => null,
    };

    // Operators

    public static string TypeOf(object? value) => value switch
    {
        null => "undefined",
        string or Rope => "string",
        double => "number",
        JsFunction or JsProxy { IsCallable: true } => "function",
        bool => "boolean",
        JsSymbol => "symbol",
        BigInteger => "bigint",
        _ => "object",
    };

    public static bool IsCallable(object? value) => value is JsFunction or JsProxy { IsCallable: true };

    public static bool TypeIs(object? value, string type) => type switch
    {
        "string" => value is string or Rope,
        "function" => IsCallable(value),
        "object" => value is Null || value is JsObject && !IsCallable(value),
        _ => TypeOf(value) == type,
    };

    public static bool StrictEquals(object? a, object? b)
    {
        if (ReferenceEquals(a, b))
        {
            return a is not double number || !double.IsNaN(number);
        }

        return a switch
        {
            string text => b is string other ? text == other : b is Rope rope && text.Length == rope.Length && text == rope.ToString(),
            double number => b is double other && number == other,
            Rope rope => b is Rope or string && rope.ToString() == b.ToString(),
            BigInteger big => b is BigInteger other && big == other,
            _ => false,
        };
    }

    public static bool StrictEquals(object? a, string b) =>
        ReferenceEquals(a, b) || (a is string text ? text.Length == b.Length && text == b : a is Rope rope && rope.Length == b.Length && rope.ToString() == b);

    public static bool StrictEquals(object? a, double b) => a is double number && number == b;

    public static bool LooseEquals(object? a, object? b)
    {
        while (true)
        {
            if (a is null or Null || b is null or Null)
            {
                return a is null or Null && b is null or Null;
            }

            if (a is JsObject == b is JsObject && (a is JsObject || KindOf(a) == KindOf(b)))
            {
                return StrictEquals(a, b);
            }

            if (a is JsObject)
            {
                a = ToPrimitive(a);
            }
            else if (b is JsObject)
            {
                b = ToPrimitive(b);
            }
            else
            {
                return a is not JsSymbol && b is not JsSymbol && (a is BigInteger || b is BigInteger ? CompareBig(a, b) == 0 : ToNumber(a) == ToNumber(b));
            }
        }

        static int KindOf(object value) => value switch { string or Rope => 0, double => 1, bool => 2, BigInteger => 3, _ => 4 };
    }

    /// <summary>As Object.is, which tells 0 and -0 apart.</summary>
    public static bool SameValue(object? a, object? b) => a is double x && b is double y ? x.Equals(y) && double.IsNegative(x) == double.IsNegative(y) : StrictEquals(a, b);

    /// <summary>The same as ===, but not a number is the same as itself. Maps compare in this way.</summary>
    public static bool SameValueZero(object? a, object? b) => StrictEquals(a, b) || a is double x && b is double y && double.IsNaN(x) && double.IsNaN(y);

    public static object? Add(double a, object? b) => b is double y ? Box(a + y) : Add(Box(a), b);

    public static object? Add(object? a, double b) => a is double x ? Box(x + b) : Add(a, Box(b));

    public static object? Add(double a, string b) => Add((object)ToStr(a), b);

    public static object? Add(object? a, object? b)
    {
        if (a is double x && b is double y)
        {
            return Box(x + y);
        }

        if (a is string or Rope && b is string or Rope)
        {
            return Rope.Join(a, b);
        }

        a = ToPrimitive(a);
        b = ToPrimitive(b);
        return a is string or Rope || b is string or Rope ? Rope.Join(AsText(a), AsText(b))
            : a is BigInteger || b is BigInteger ? Calculate(a, b, Operator.Add)
            : Box(ToNumber(a) + ToNumber(b));
    }

    public static object Add(object? a, string b) => Rope.Join(AsText(a is JsObject ? ToPrimitive(a) : a), b);

    public static object Add(string a, object? b) => Rope.Join(a, AsText(b is JsObject ? ToPrimitive(b) : b));

    /// <summary>The longest text there can be, which is the same as in Node.</summary>
    internal const int MaxText = 0x1fffffe8;

    private static object AsText(object? value) => value as Rope ?? (object)ToStr(value);

    // Texts with many parts are put together at once, so that there are no texts in between. Each part is made into a text before the next is worked out.

    /// <summary>What something is when it is added to a text.</summary>
    public static object PartOf(object? value) => value is string ? value : AsText(value is JsObject ? ToPrimitive(value) : value);

    /// <summary>What something is in ${}.</summary>
    public static object PartOfTemplate(object? value) => value is string ? value : AsText(value);

    public static object PartOf(Value value) => value.IsNumber ? ToStr(value.Number) : PartOf(FromValue(value));

    public static object JoinTexts(object a, object b) => Rope.Join(a, b);

    public static object JoinTexts(object a, object b, object c) =>
        a is string x && b is string y && c is string z && Rope.AreShort(x, y.Length + z.Length) ? string.Concat(x, y, z) : Rope.Join(a, [b, c]);

    public static object JoinTexts(object a, object b, object c, object d) =>
        a is string x && b is string y && c is string z && d is string w && Rope.AreShort(x, y.Length + z.Length + w.Length) ? string.Concat(x, y, z, w) : Rope.Join(a, [b, c, d]);

    public static object JoinTexts(object a, object b, object c, object d, object e) => Rope.Join(a, [b, c, d, e]);

    /// <summary>Adds texts to something else, which is made into a text last.</summary>
    public static object AddTexts(object? value, object a) => Rope.Join(PartOf(value), a);

    public static object AddTexts(object? value, object a, object b) => Rope.Join(PartOf(value), [a, b]);

    public static object AddTexts(object? value, object a, object b, object c) => Rope.Join(PartOf(value), [a, b, c]);

    public static object AddTexts(object? value, object a, object b, object c, object d) => Rope.Join(PartOf(value), [a, b, c, d]);

    // The same for a variable with a text that grows. Only what reads the variable can give the text to somebody else, and it has to tell.

    /// <summary>Reads a variable with a text that grows. From now on it may not change.</summary>
    public static object? Shared(object? value)
    {
        if (value is Rope rope)
        {
            rope.IsOwn = false;
        }

        return value;
    }

    /// <summary>How long a text is before something that is added to it is worked out.</summary>
    public static int LengthBefore(object? value) => value is Rope rope ? rope.Length : 0;

    public static object GrowBy(object? value, int length, object a) => GrowBy(value, length, [a]);

    public static object GrowBy(object? value, int length, object a, object b) => GrowBy(value, length, [a, b]);

    public static object GrowBy(object? value, int length, object a, object b, object c) => GrowBy(value, length, [a, b, c]);

    public static object GrowBy(object? value, int length, object a, object b, object c, object d) => GrowBy(value, length, [a, b, c, d]);

    private static object GrowBy(object? value, int length, ReadOnlySpan<object> parts) =>
        value is string or Rope ? Rope.Grow(value, length, parts) : Rope.Join(PartOf(value), parts);

    /// <summary>Adds something that may not be a text.</summary>
    public static object? Grow(object? value, int length, object? added) =>
        value is string or Rope ? Rope.Grow(value, length, [PartOf(added)]) : Add(value, added);

    public static bool Less(object? a, object? b) => a is double x && b is double y ? x < y : Compare(a, b, true) == true;

    public static bool LessOrEqual(object? a, object? b) => a is double x && b is double y ? x <= y : Compare(b, a, false) == false;

    public static bool Greater(object? a, object? b) => a is double x && b is double y ? x > y : Compare(b, a, false) == true;

    public static bool GreaterOrEqual(object? a, object? b) => a is double x && b is double y ? x >= y : Compare(a, b, true) == false;

    // The same when one is known to be a number, so that it doesn't have to be an object.
    public static bool Less(double a, object? b) => b is double y ? a < y : Less((object)a, b);

    public static bool Less(object? a, double b) => a is double x ? x < b : Less(a, (object)b);

    public static bool LessOrEqual(double a, object? b) => b is double y ? a <= y : LessOrEqual((object)a, b);

    public static bool LessOrEqual(object? a, double b) => a is double x ? x <= b : LessOrEqual(a, (object)b);

    public static bool Greater(double a, object? b) => b is double y ? a > y : Greater((object)a, b);

    public static bool Greater(object? a, double b) => a is double x ? x > b : Greater(a, (object)b);

    public static bool GreaterOrEqual(double a, object? b) => b is double y ? a >= y : GreaterOrEqual((object)a, b);

    public static bool GreaterOrEqual(object? a, double b) => a is double x ? x >= b : GreaterOrEqual(a, (object)b);

    // Whether a is less than b, or nothing if one isn't a number. What is written first is converted first.
    private static bool? Compare(object? a, object? b, bool aFirst)
    {
        if (aFirst)
        {
            a = ToPrimitive(a, "number");
            b = ToPrimitive(b, "number");
        }
        else
        {
            b = ToPrimitive(b, "number");
            a = ToPrimitive(a, "number");
        }

        if (a is string or Rope && b is string or Rope)
        {
            return string.CompareOrdinal(a.ToString(), b.ToString()) < 0;
        }

        if (a is BigInteger || b is BigInteger)
        {
            return CompareBig(a, b) is { } order ? order < 0 : null;
        }

        var (x, y) = (ToNumber(a), ToNumber(b));
        return double.IsNaN(x) || double.IsNaN(y) ? null : x < y;
    }

    public static double Power(double a, double b) => double.IsNaN(b) || Math.Abs(a) == 1 && double.IsInfinity(b) ? double.NaN : Math.Pow(a, b);

    public static bool In(object? key, object? target) =>
        target is JsObject o ? o.Has(ToKey(key)) : throw TypeError($"Cannot use 'in' operator to search for '{Describe(key)}' in {Describe(target)}");

    public static bool InstanceOf(object? value, object? type)
    {
        if (type is not JsObject function)
        {
            throw TypeError("Right-hand side of 'instanceof' is not an object");
        }

        if (Realm.Current.HasOwnInstanceCheck(function, out var check))
        {
            return Truthy(Call(check, type, value));
        }

        return IsCallable(function) ? IsInstance(value, function) : throw TypeError("Right-hand side of 'instanceof' is not callable");
    }

    /// <summary>Whether the prototype of a function is one of the prototypes of the value.</summary>
    internal static bool IsInstance(object? value, object? type)
    {
        if (type is BoundFunction bound)
        {
            return InstanceOf(value, bound.Target);
        }

        if (!IsCallable(type) || value is not JsObject o)
        {
            return false;
        }

        var prototype = ((JsObject)type!).Get("prototype") as JsObject ?? throw TypeError("Function has non-object prototype in instanceof check");
        for (var above = o.GetProto(); above is not null; above = above.GetProto())
        {
            if (ReferenceEquals(above, prototype))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>delete with a name that isn't a variable.</summary>
    public static bool DeleteGlobal(Realm realm, string name) => realm.Global.Delete(name);

    public static bool Delete(object? target, object? key, bool isStrict)
    {
        var o = ToObject(target);
        var name = ToKey(key);
        return o.Delete(name) || (isStrict ? throw TypeError($"Cannot delete property '{KeyText(name)}' of {Describe(o)}") : false);
    }

    /// <summary>Whether it is an array, or a proxy of one.</summary>
    internal static bool IsArray(object? value) => value is JsArray { IsArguments: false } || value is JsProxy proxy && IsArray(proxy.Target);

    internal static string Describe(object? value) => value switch
    {
        JsFunction function => $"function {function.Info.Name}",
        JsArray => "[object Array]",
        JsObject => "#<Object>",
        string text => $"\"{text}\"",
        JsSymbol symbol => symbol.ToString(),
        _ => ToStr(value),
    };

    // Properties

    /// <summary>What a place in the code that reads or writes a property has learned about the objects that come there.</summary>
    public sealed class Site
    {
        public required Shape Shape;
        public required int Place;
        /// <summary>How many prototypes up it is.</summary>
        public int Depth;
        public Shape? Shape1, Shape2, Shape3;
        public bool IsMissing, IsAccessor;
        /// <summary>What the object becomes when the property is added.</summary>
        public Shape? After;

        /// <summary>What it learned before, about objects of other shapes.</summary>
        public Site? Next;
        private int _count = 1;

        // Where all kinds of objects come, what is learned about the rest is here. A shape has one place, where it can be replaced by another.
        // When the same shapes come back to a place that others have taken, there is room for more.
        private Site?[]? _others;
        private uint _newest;
        private int _again;

        private const int Most = 6, Others = 64, MostOthers = 512;

        /// <summary>What it knows about objects of a shape, when that isn't what it learned last.</summary>
        public static Site? Find(Site? site, Shape shape)
        {
            if (site is null)
            {
                return null;
            }

            for (var known = site.Next; known is not null; known = known.Next)
            {
                if (ReferenceEquals(known.Shape, shape))
                {
                    return known;
                }
            }

            return site._others is { } others && others[shape.Number % (uint)others.Length] is { } other && ReferenceEquals(other.Shape, shape) ? other : null;
        }

        /// <summary>Puts new knowledge first.</summary>
        public static void Learn(ref Site? site, Site known)
        {
            if (site is not { } before)
            {
                site = known;
            }
            else if (before._count < Most)
            {
                known._count = before._count + 1;
                known.Next = before;
                site = known;
            }
            else
            {
                before.LearnMore(known);
            }
        }

        private void LearnMore(Site known)
        {
            var (others, number) = (_others ??= new Site?[Others], known.Shape.Number);
            ref var place = ref others[number % (uint)others.Length];
            if (number > _newest)
            {
                // Objects that are used as dictionaries can have new shapes all the time, and those don't come back.
                _newest = number;
            }
            else if (place is not null && ++_again >= others.Length && others.Length < MostOthers)
            {
                var more = new Site?[others.Length * 2];
                foreach (var other in others)
                {
                    if (other is not null)
                    {
                        more[other.Shape.Number % (uint)more.Length] = other;
                    }
                }

                more[number % (uint)more.Length] = known;
                (_others, _again) = (more, 0);
                return;
            }

            place = known;
        }
    }

    public static object? Get(object? target, string name, ref Site? site)
    {
        if (target is JsObject o && site is { } known && ReferenceEquals(known.Shape, o.Shape))
        {
            if (known.Depth == 0)
            {
                var value = o.Slots[known.Place];
                return known.IsAccessor ? CallGetter(value, target) : value;
            }

            if (TryGetInherited(o, known, target, out var inherited))
            {
                return inherited;
            }
        }

        return GetSlow(target, name, ref site);
    }

    /// <summary>A method that is about to be called. It is most often one of an object or a text.</summary>
    public static object? GetMethod(object? target, string name, ref Site? site, JsFunction caller) =>
        target is string or Rope && site is { } known && caller.Realm.StringPrototype is var methods && ReferenceEquals(known.Shape, methods.Shape) && known.Depth == 0 && !known.IsAccessor
            ? methods.Slots[known.Place] : Get(target, name, ref site);

    /// <summary>a.length. What a list has isn't in a slot, so there it is faster to look for that first.</summary>
    public static object? GetLength(object? target, ref Site? site) => target switch
    {
        JsArray { IsArguments: false } array => Box(array.Length),
        string text => Box(text.Length),
        _ => Get(target, "length", ref site),
    };

    public static double GetLengthAsNumber(object? target, ref Site? site) => target switch
    {
        JsArray { IsArguments: false } array => array.Length,
        string text => text.Length,
        _ => ToNumber(Get(target, "length", ref site)),
    };

    internal static object? CallGetter(object? accessor, object? self)
    {
        switch (((Accessor)accessor!).Get)
        {
            case null:
                return null;
            case JsFunction function:
                EnsureStackFor(function);
                return function.Code(function, self, 0, null, null, null, null);
            case { } get:
                EnsureStack();
                return Call(get, self);
        }
    }

    /// <summary>Answers no if there is nothing to call.</summary>
    internal static bool CallSetter(object? accessor, object? self, object? value)
    {
        EnsureStack();
        if (((Accessor)accessor!).Set is not { } set)
        {
            return false;
        }

        Call(set, self, value);
        return true;
    }

    /// <summary>The error for a property that = can't change.</summary>
    internal static JsException CannotSet(JsObject o, object key)
    {
        var name = KeyText(key);
        for (var at = o; at is not null and not JsProxy; at = at.Proto)
        {
            if (at.TryGetOwn(key, out _, out var flags))
            {
                return TypeError((flags & P.Accessor) != 0
                    ? $"Cannot set property {name} of {Describe(o)} which has only a getter"
                    : $"Cannot assign to read only property '{name}' of object '{Describe(o)}'");
            }
        }

        return TypeError(o is JsProxy ? $"'set' on proxy: trap returned falsish for property '{name}'" : $"Cannot add property {name}, object is not extensible");
    }

    private static bool TryGetInherited(JsObject o, Site known, object? self, out object? value)
    {
        value = null;
        for (var i = 1; i <= known.Depth; i++)
        {
            var next = o.Proto;
            if (next is null)
            {
                return known.IsMissing && (i == 1 ? known.Shape1 : i == 2 ? known.Shape2 : known.Shape3) is null;
            }

            if (!ReferenceEquals(next.Shape, i == 1 ? known.Shape1 : i == 2 ? known.Shape2 : known.Shape3))
            {
                return false;
            }

            o = next;
        }

        if (known.IsMissing)
        {
            return o.Proto is null;
        }

        value = o.Slots[known.Place];
        if (known.IsAccessor)
        {
            value = CallGetter(value, self);
        }

        return true;
    }

    private static object? GetSlow(object? target, string name, ref Site? site)
    {
        if (target is JsObject o1)
        {
            if (Site.Find(site, o1.Shape) is { } known)
            {
                if (known.Depth == 0)
                {
                    return known.IsAccessor ? CallGetter(o1.Slots[known.Place], target) : o1.Slots[known.Place];
                }

                if (TryGetInherited(o1, known, target, out var inherited))
                {
                    return inherited;
                }
            }
        }

        if (target is string or Rope && name == "length")
        {
            return Box(target is string text ? text.Length : ((Rope)target).Length);
        }

        if (target is not JsObject start)
        {
            start = PrototypeOf(target) ?? throw TypeError($"Cannot read properties of {ToStr(target)} (reading '{name}')");
            if (site is { } first && (ReferenceEquals(first.Shape, start.Shape) ? first : Site.Find(first, start.Shape)) is { } known)
            {
                if (known.Depth == 0)
                {
                    return known.IsAccessor ? CallGetter(start.Slots[known.Place], target) : start.Slots[known.Place];
                }

                if (TryGetInherited(start, known, target, out var inherited))
                {
                    return inherited;
                }
            }
        }

        var depth = 0;
        Shape? shape1 = null, shape2 = null, shape3 = null;
        for (var o = start; o is not null; o = o.Proto, depth++)
        {
            if (o.IsSpecial)
            {
                return o.Get(name, target);
            }

            _ = depth switch { 1 => shape1 = o.Shape, 2 => shape2 = o.Shape, 3 => shape3 = o.Shape, _ => null };
            if (o.TryGetOwn(name, out var value, out var flags))
            {
                var isAccessor = (flags & P.Accessor) != 0;
                var place = o.Shape.Find(name);
                if (place >= 0 && depth <= 3)
                {
                    // Looking can have added a property, such as the prototype of a function.
                    _ = depth switch { 1 => shape1 = o.Shape, 2 => shape2 = o.Shape, 3 => shape3 = o.Shape, _ => null };
                    Site.Learn(ref site, new() { Shape = start.Shape, Place = place, Depth = depth, Shape1 = shape1, Shape2 = shape2, Shape3 = shape3, IsAccessor = isAccessor });
                }

                return isAccessor ? CallGetter(value, target) : value;
            }
        }

        if (depth <= 4)
        {
            Site.Learn(ref site, new() { Shape = start.Shape, Place = -1, Depth = Math.Max(1, depth - 1), Shape1 = shape1, Shape2 = shape2, Shape3 = shape3, IsMissing = true });
        }

        return null;
    }

    /// <summary>Without knowing which code asks.</summary>
    public static object? Get(object? target, object? key)
    {
        if (target is JsObject o)
        {
            return o.Get(ToKey(key));
        }

        if (target is null or Null)
        {
            throw TypeError($"Cannot read properties of {ToStr(target)} (reading '{(key is JsObject ? Describe(key) : KeyText(ToKey(key)))}')");
        }

        var name = ToKey(key);
        if (target is string or Rope && name is string text)
        {
            var from = target.ToString()!;
            if (text == "length")
            {
                return Box(from.Length);
            }

            if (JsObject.IsIndex(text, out var index))
            {
                return index < from.Length ? CharText(from[index]) : null;
            }
        }

        return PrototypeOf(target)!.Get(name, target);
    }

    public static object? GetIndex(object? target, object? key)
    {
        if (key is double index)
        {
            return GetIndex(target, index);
        }

        if (target is JsObject o && key is string name)
        {
            // Most often it is an ordinary object, used as a dictionary.
            return o.Get(name, o);
        }

        return Get(target, key);
    }

    public static object? GetIndex(object? target, double index)
    {
        var place = (int)index;
        if (target is JsArray array)
        {
            if ((uint)place < (uint)array.Count && place == index && array.Items[place] is var value && !ReferenceEquals(value, JsArray.Hole))
            {
                return value;
            }
        }
        else if (target is string text && (uint)place < (uint)text.Length && place == index)
        {
            return CharText(text[place]);
        }
        else if (target is JsTyped typed && place == index)
        {
            return typed.At(place);
        }

        // An array can be said to be much longer than what is in it.
        CheckStopped();
        return Get(target, ToStr(index));
    }

    public static void Set(object? target, object? value, string name, bool isStrict, ref Site? site)
    {
        if (target is JsObject o && site is { } known && ReferenceEquals(known.Shape, o.Shape))
        {
            if (known.After is null)
            {
                o.Slots[known.Place] = value;
                return;
            }

            if (HasSamePrototypes(o, known))
            {
                o.SetNew(known.Place, value);
                o.Shape = known.After;
                return;
            }
        }

        SetSlow(target, value, name, isStrict, ref site);
    }

    private static bool HasSamePrototypes(JsObject o, Site known)
    {
        var next = o.Proto;
        if (next?.Shape != known.Shape1)
        {
            return false;
        }

        next = next?.Proto;
        return next?.Shape == known.Shape2 && next?.Proto?.Shape == known.Shape3;
    }

    private static void SetSlow(object? target, object? value, string name, bool isStrict, ref Site? site)
    {
        if (target is not JsObject o)
        {
            if (target is null or Null)
            {
                throw TypeError($"Cannot set properties of {ToStr(target)} (setting '{name}')");
            }

            SetOnPrimitive(target, name, value, isStrict);
            return;
        }

        if (Site.Find(site, o.Shape) is { } known)
        {
            if (known.After is null)
            {
                o.Slots[known.Place] = value;
                return;
            }

            if (HasSamePrototypes(o, known))
            {
                o.SetNew(known.Place, value);
                o.Shape = known.After;
                return;
            }
        }

        var before = o.Shape;
        if (!o.TrySet(name, value))
        {
            if (isStrict)
            {
                throw CannotSet(o, name);
            }

            return;
        }

        var place = o.Shape.Find(name);
        if (place < 0 || o.IsSpecial || o is JsFunction && name is "prototype" or "name" or "length" || o is JsArray && JsObject.IsArrayIndex(name, out _))
        {
            return;
        }

        var flags = o.Shape.FlagsAt(place);
        if (ReferenceEquals(before, o.Shape))
        {
            if (flags == P.All || flags == P.Hidden)
            {
                Site.Learn(ref site, new() { Shape = before, Place = place });
            }
        }
        else if (!before.IsOwned && !o.Shape.IsOwned && o.Shape.Count == before.Count + 1 && o.Proto?.Proto?.Proto?.Proto is null)
        {
            Site.Learn(ref site, new() { Shape = before, After = o.Shape, Place = place, Shape1 = o.Proto?.Shape, Shape2 = o.Proto?.Proto?.Shape, Shape3 = o.Proto?.Proto?.Proto?.Shape });
        }
    }

    // A number or a text can't get properties, but its prototype can have a setter.
    private static void SetOnPrimitive(object target, object key, object? value, bool isStrict)
    {
        if (!PrototypeOf(target)!.TrySet(key, value, target) && isStrict)
        {
            throw TypeError($"Cannot create property '{KeyText(key)}' on {TypeOf(target)} '{ToStr(target is JsSymbol ? target.ToString() : target)}'");
        }
    }

    public static void SetIndex(object? target, object? key, object? value, bool isStrict)
    {
        if (key is double index)
        {
            SetIndex(target, index, value, isStrict);
            return;
        }

        if (target is null or Null)
        {
            throw TypeError($"Cannot set properties of {ToStr(target)} (setting '{Describe(key)}')");
        }

        var name = ToKey(key);
        if (target is not JsObject o)
        {
            SetOnPrimitive(target, name, value, isStrict);
        }
        else if (!o.TrySet(name, value) && isStrict)
        {
            throw CannotSet(o, name);
        }
    }

    public static void SetIndex(object? target, double index, object? value, bool isStrict)
    {
        var place = (int)index;
        if (target is JsArray array && (uint)place < (uint)array.Count && place == index && (array.ItemFlags & P.Writable) != 0 && !ReferenceEquals(array.Items[place], JsArray.Hole))
        {
            array.Items[place] = value;
        }
        else if (target is JsTyped typed && place == index)
        {
            typed.SetAt(place, value);
        }
        else
        {
            CheckStopped();
            SetIndex(target, ToStr(index), value, isStrict);
        }
    }

    /// <summary>super.a = value, which sets it on this.</summary>
    public static void SetSuper(object? self, JsObject? home, object? key, object? value, bool isStrict)
    {
        var above = home?.GetProto() ?? throw TypeError("Cannot set properties of null");
        var name = ToKey(key);
        if (!above.TrySet(name, value, self) && isStrict)
        {
            throw self is JsObject o ? CannotSet(o, name) : TypeError($"Cannot create property '{KeyText(name)}'");
        }
    }

    public static object? GetSuper(object? self, JsObject? home, object? key) => (home?.GetProto() ?? throw TypeError("Cannot read properties of null")).Get(ToKey(key), self);

    public static object? GetPrivate(object? target, object? key) =>
        target is JsObject o && o.TryGetOwn(key!, out var value, out var flags)
            ? (flags & P.Accessor) == 0 ? value
                : ((Accessor)value!).Get is null ? throw TypeError($"'{((JsSymbol)key!).Description}' was defined without a getter") : CallGetter(value, target)
            : throw TypeError($"Cannot read private member {((JsSymbol)key!).Description} from an object whose class did not declare it");

    public static void SetPrivate(object? target, object? key, object? value)
    {
        var name = (JsSymbol)key!;
        if (target is not JsObject o || !o.TryGetOwn(name, out var before, out var flags))
        {
            throw TypeError($"Cannot write private member {name.Description} to an object whose class did not declare it");
        }

        if ((flags & P.Accessor) != 0)
        {
            if (!CallSetter(before, target, value))
            {
                throw TypeError($"'{name.Description}' was defined without a setter");
            }
        }
        else if ((flags & P.Writable) == 0)
        {
            throw TypeError($"Private method '{name.Description}' is not writable");
        }
        else
        {
            o.Define(name, value, flags);
        }
    }

    public static bool HasPrivate(object? key, object? target) =>
        target is JsObject o ? o.TryGetOwn(key!, out _, out _) : throw TypeError($"Cannot use 'in' operator to search for '{((JsSymbol)key!).Description}' in {Describe(target)}");

    public static object? GetGlobal(Realm realm, string name, ref Site? site)
    {
        var global = realm.Global;
        if (site is { } known && ReferenceEquals(known.Shape, global.Shape))
        {
            return global.Slots[known.Place];
        }

        var place = global.Shape.Find(name);
        if (place < 0)
        {
            return global.Has(name) ? global.Get(name) : throw Error(realm.ReferenceErrorPrototype, $"{name} is not defined");
        }

        if ((global.Shape.FlagsAt(place) & P.Accessor) != 0)
        {
            return CallGetter(global.Slots[place], global);
        }

        site = new() { Shape = global.Shape, Place = place };
        return global.Slots[place];
    }

    public static object? GetGlobalOrNothing(Realm realm, string name) => realm.Global.Get(name);

    public static void SetGlobal(object? value, Realm realm, string name, bool isStrict)
    {
        if (isStrict && !realm.Global.Has(name))
        {
            throw Error(realm.ReferenceErrorPrototype, $"{name} is not defined");
        }

        if (!realm.Global.TrySet(name, value) && isStrict)
        {
            throw CannotSet(realm.Global, name);
        }
    }

    /// <summary>Makes what a script declares into properties of the global object. Those that already are there keep their value.</summary>
    public static void DeclareGlobals(Realm realm, string variables, string functions)
    {
        var global = realm.Global;
        var flags = realm.IsEvaluating ? P.All : P.Writable | P.Enumerable;
        foreach (var name in functions.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (global.TryGetOwn(name, out _, out var now)
                ? (now & P.Configurable) == 0 && (now & (P.Accessor | P.Writable | P.Enumerable)) != (P.Writable | P.Enumerable) : !global.IsExtensible)
            {
                throw TypeError($"Cannot declare global function '{name}'");
            }
        }

        foreach (var name in variables.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!global.TryGetOwn(name, out _, out _) && !global.TryDefine(name, Descriptor.Of(null, flags)))
            {
                throw TypeError($"Cannot declare global variable '{name}'");
            }
        }
    }

    public static void SetGlobalFunction(Realm realm, string name, object? function)
    {
        if (!realm.Global.TryGetOwn(name, out _, out var flags) || (flags & P.Configurable) != 0)
        {
            realm.Global.Define(name, function, realm.IsEvaluating ? P.All : P.Writable | P.Enumerable);
        }
        else
        {
            realm.Global.Set(name, function);
        }
    }

    /// <summary>What is in a variable that hasn't got a value yet, when some code may use it too early.</summary>
    public static readonly object NotReady = new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static object? CheckReady(object? value, string name) => ReferenceEquals(value, NotReady) ? throw IsNotReady(name) : value;

    private static JsException IsNotReady(string name) => Error(Realm.Current.ReferenceErrorPrototype, $"Cannot access '{name}' before initialization");

    public static void CannotChange() => throw TypeError("Assignment to constant variable.");

    // Calls

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static object? Call(object? function, object? self, int count, object? a, object? b, object? c, object?[]? more) =>
        function is JsFunction f ? f.Code(f, self, count, a, b, c, more) : CallSlow(function, self, count, a, b, c, more);

    private static object? CallSlow(object? function, object? self, int count, object? a, object? b, object? c, object?[]? more)
    {
        if (function is JsProxy { IsCallable: true } proxy)
        {
            return proxy.Call(self, new(count, a, b, c, more));
        }

        throw TypeError($"{Describe(function)} is not a function");
    }

    public static object? Call(object? function, object? self) => Call(function, self, 0, null, null, null, null);

    public static object? Call(object? function, object? self, object? a) => Call(function, self, 1, a, null, null, null);

    public static object? Call(object? function, object? self, object? a, object? b) => Call(function, self, 2, a, b, null, null);

    public static object? Call(object? function, object? self, object? a, object? b, object? c) => Call(function, self, 3, a, b, c, null);

    /// <summary>For a function that can be called before its variable has got it.</summary>
    public static void CheckFunction(JsFunction? self)
    {
        if (self is null)
        {
            throw TypeError($"{Describe(self)} is not a function");
        }
    }

    public static object? CallWith(object? function, object? self, ReadOnlySpan<object?> arguments) => Call(
        function, self, arguments.Length,
        arguments.Length > 0 ? arguments[0] : null, arguments.Length > 1 ? arguments[1] : null, arguments.Length > 2 ? arguments[2] : null,
        arguments.Length > 3 ? arguments[3..].ToArray() : null);

    public static object? CallList(object? function, object? self, JsArray arguments) => CallWith(function, self, arguments.Values);

    internal static bool IsConstructor(object? value) => value is JsFunction { IsConstructor: true } or JsProxy { IsConstructor: true };

    public static object? New(object? function, int count, object? a, object? b, object? c, object?[]? more) =>
        Construct(function, function as JsObject, count, a, b, c, more);

    public static object? NewList(object? function, JsArray arguments) => Construct(function, function as JsObject, arguments.Values);

    public static JsObject Construct(object? function, JsObject? target, ReadOnlySpan<object?> arguments) => Construct(
        function, target, arguments.Length,
        arguments.Length > 0 ? arguments[0] : null, arguments.Length > 1 ? arguments[1] : null, arguments.Length > 2 ? arguments[2] : null,
        arguments.Length > 3 ? arguments[3..].ToArray() : null);

    private static JsObject Construct(object? function, JsObject? target, int count, object? a, object? b, object? c, object?[]? more)
    {
        if (function is BoundFunction bound)
        {
            return Construct(bound.Target, ReferenceEquals(target, bound) ? bound.Target : target, [.. bound.First, .. new Args(count, a, b, c, more).ToArray()]);
        }

        if (function is JsProxy { IsConstructor: true } proxy)
        {
            EnsureStack();
            return proxy.Construct(target ?? proxy, new(count, a, b, c, more));
        }

        if (function is not JsFunction { IsConstructor: true } f)
        {
            throw TypeError($"{Describe(function)} is not a constructor");
        }

        target ??= f;
        if (f is NativeFunction native)
        {
            var made = native.Construct!(target, new(count, a, b, c, more));
            if (!native.FindsPrototype && !ReferenceEquals(target, f) && target.Get("prototype") is JsObject prototype)
            {
                made.Proto = prototype;
            }

            return made;
        }

        var flags = f.Info.Flags;
        if ((flags & FunctionFlags.UsesNewTarget) != 0)
        {
            f.Realm.NewTarget = target;
        }

        if ((flags & FunctionFlags.Derived) != 0)
        {
            return (JsObject)f.Code(f, null, count, a, b, c, more)!;
        }

        var self = new JsObject(target.Get("prototype") as JsObject ?? f.Realm.ObjectPrototype);
        return f.Code(f, self, count, a, b, c, more) as JsObject ?? self;
    }

    public static object? TakeNewTarget(Realm realm)
    {
        var target = realm.NewTarget;
        realm.NewTarget = null;
        return target;
    }

    /// <summary>Classes can only be called with new.</summary>
    public static object? CheckNew(object? target, string name) => target ?? throw TypeError($"Class constructor {name} cannot be invoked without 'new'");

    /// <summary>The class that a class extends.</summary>
    public static object? ParentOf(JsFunction type) => type.GetProto();

    public static object? CallSuper(object? parent, object? target, JsArray arguments) =>
        IsConstructor(parent) ? Construct(parent, (JsObject?)target, arguments.Values) : throw TypeError($"Super constructor {Describe(parent)} of anonymous class is not a constructor");

    public static object? CheckOnce(object? made, object? before) =>
        before is null ? made : throw Error(Realm.Current.ReferenceErrorPrototype, "Super constructor may only be called once");

    /// <summary>For f() = 1 in old scripts, where it isn't an error until it runs.</summary>
    public static void ThrowNotPlace() => throw Error(Realm.Current.ReferenceErrorPrototype, "Invalid left-hand side in assignment");

    public static bool DeleteSuper() => throw Error(Realm.Current.ReferenceErrorPrototype, "Unsupported reference to 'super'");

    public static void InitializeFields(JsFunction self, object? made)
    {
        DefinePrivateMethods(made, self);
        if (self.Fields is { } fields)
        {
            Call(fields, made);
        }
    }

    public static object? DerivedResult(object? result, object? self) =>
        result as JsObject ?? (result is not null ? throw TypeError("Derived constructors may only return object or undefined") : self) ?? throw Error(Realm.Current.ReferenceErrorPrototype, "Must call super constructor in derived class before accessing 'this' or returning from derived constructor");

    public static object? CheckThis(object? self) =>
        self ?? throw Error(Realm.Current.ReferenceErrorPrototype, "Must call super constructor in derived class before accessing 'this' or returning from derived constructor");

    /// <summary>What a class without a constructor does.</summary>
    public static object? DefaultConstructor(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more)
    {
        var target = CheckNew(TakeNewTarget(self.Realm), self.Info.Name);
        if ((self.Info.Flags & FunctionFlags.Derived) != 0)
        {
            @this = Construct(IsConstructor(self.GetProto()) ? self.GetProto() : throw TypeError($"Super constructor {Describe(self.GetProto())} of anonymous class is not a constructor"), (JsObject?)target, count, a, b, c, more);
        }

        InitializeFields(self, @this);
        return @this;
    }

    /// <summary>In old scripts, this is always an object.</summary>
    public static object? SloppyThis(object? self, Realm realm) => self is JsObject ? self : self is null or Null ? realm.Global : ToObject(self);

    public static void EnsureStack()
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        CheckStopped();
    }

    /// <summary>Tells when a function has called itself too many times. Asking .NET takes time, so it is only done when the stack has grown a lot.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void EnsureStackFor(JsFunction self)
    {
        Unsafe.SkipInit(out byte here);
        if ((nuint)(&here) < self.Realm.StackLimit)
        {
            LookAtStack(self.Realm, (nuint)(&here));
        }
    }

    /// <summary>Gives a function that starts somewhere to tell where it is.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Spot* Enter(JsFunction self, int script)
    {
        var realm = self.Realm;
        var spot = realm.Spot;
        if (spot == realm.EndOfSpots)
        {
            spot--;
        }

        spot->Script = script;
        realm.Spot = spot + 1;
        return spot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Leave(JsFunction self, Spot* spot) => self.Realm.Spot = spot;

    /// <summary>The function goes on after an error in one that it called.</summary>
    public static void Return(JsFunction self, Spot* spot) => self.Realm.Spot = spot + 1;

    private static void LookAtStack(Realm realm, nuint here)
    {
        // .NET makes sure that there are at least 128 kB left.
        const int Step = 32 * 1024;
        RuntimeHelpers.EnsureSufficientExecutionStack();
        realm.StackLimit = here - Step;
        // In this order, one that stops it at the same time is either seen here or sets the limit again.
        Interlocked.MemoryBarrier();
        if (realm.IsStopping)
        {
            Interrupt();
        }
    }

    // Making things

    public static JsFunction Closure(Realm realm, object?[]? env, nint code, ref FunctionInfo? info, string name, int length, int flags) =>
        new(realm, info ??= new(name, length, (FunctionFlags)flags), env, code);

    /// <summary>For functions that get their name when the program runs.</summary>
    public static JsFunction NamedClosure(Realm realm, object?[]? env, nint code, object? key, int length, int flags, int kind) =>
        new(realm, new((kind switch { 1 => "get ", 2 => "set ", _ => "" }) + NameOf(key), length, (FunctionFlags)flags), env, code);

    private static string NameOf(object? key) => key is JsSymbol symbol ? symbol.IsPrivate ? symbol.Description! : symbol.Description is { } text ? $"[{text}]" : "" : ToStr(key);

    public static JsObject NewObject(Realm realm) => new(realm.ObjectPrototype);

    /// <summary>An object with these names, which are the same each time.</summary>
    public static JsObject NewObject(Realm realm, object?[] values, ref Shape? shape, string names)
    {
        if (shape is null)
        {
            var made = Shape.Empty;
            foreach (var name in names.Split('\0'))
            {
                made = made.Add(string.Intern(name), P.All);
            }

            shape = made;
        }

        return new(realm.ObjectPrototype, shape, values);
    }

    public static JsArray NewArray(Realm realm) => new(realm.ArrayPrototype, []);

    public static JsArray NewArray(Realm realm, object?[] items) => new(realm.ArrayPrototype, items);

    public static JsArray NewArrayWithHoles(Realm realm, object?[] items) => new(realm.ArrayPrototype, items, items.Length, hasHoles: true);

    public static void AppendHole(JsArray array) => array.PushHole();

    public static void Append(JsArray array, object? value) => array.Push(value);

    /// <summary>a.push(b), when nobody asks for the length.</summary>
    public static void CallPush(object? function, object? self, object? value)
    {
        if (self is JsArray { IsPlain: true } array && function is NativeFunction { IsPush: true })
        {
            array.Push(value);
            return;
        }

        Call(function, self, 1, value, null, null, null);
    }

    public static void AppendAll(JsArray array, object? values)
    {
        if (values is JsArray { HasHoles: false } other && HasUsualIterator(other))
        {
            array.AppendAll(other.Values);
            return;
        }

        for (var steps = Iterate(values); steps.MoveNext();)
        {
            array.Push(steps.Current);
        }
    }

    public static void DefineValue(JsObject target, object? key, object? value) => target.Define(ToKey(key), value);

    public static void SetPrototypeInLiteral(JsObject target, object? value)
    {
        if (value is JsObject or Null)
        {
            target.Proto = value as JsObject;
        }
    }

    /// <summary>Makes a method, a getter (kind 1) or a setter (kind 2).</summary>
    public static void DefineMethod(JsObject target, object? key, JsFunction method, int kind, bool isEnumerable)
    {
        method.Home = target;
        var name = ToKey(key);
        var flags = isEnumerable ? P.Enumerable | P.Configurable : P.Configurable;
        if (target.TryGetOwn(name, out var before, out var now) && (now & P.Configurable) == 0)
        {
            throw TypeError($"Cannot redefine property: {KeyText(name)}");
        }

        if (kind == 0)
        {
            target.Define(name, method, flags | P.Writable);
            return;
        }

        var other = before as Accessor;
        target.Define(name, kind == 1 ? new Accessor(method, other?.Set) : new Accessor(other?.Get, method), flags | P.Accessor);
    }

    public static void DefineMember(JsFunction type, object? key, JsFunction method, int kind, bool isStatic)
    {
        if (key is JsSymbol { IsPrivate: true } name)
        {
            if (isStatic)
            {
                method.Home = type;
                DefinePrivateMethod(type, name, method, kind);
                return;
            }

            // It isn't on the prototype, but on each object.
            method.Home = (JsObject)type.Get("prototype")!;
            (type.PrivateMethods ??= []).Add((name, method, kind));
            return;
        }

        DefineMethod(isStatic ? type : (JsObject)type.Get("prototype")!, key, method, kind, isEnumerable: false);
    }

    public static void DefineField(object? target, object? key, object? value)
    {
        var (o, name) = ((JsObject)target!, ToKey(key));
        if (name is JsSymbol { IsPrivate: true } hidden)
        {
            if (o.TryGetOwn(name, out _, out _))
            {
                throw TypeError($"Cannot initialize {hidden.Description} twice on the same object");
            }

            o.Define(name, value);
        }
        else if (!o.TryDefine(name, Descriptor.Of(value, P.All)))
        {
            throw TypeError($"Cannot redefine property: {KeyText(name)}");
        }
    }

    public static void DefinePrivateMethods(object? target, JsFunction type)
    {
        foreach (var (key, method, kind) in type.PrivateMethods ?? [])
        {
            DefinePrivateMethod((JsObject)target!, key, method, kind);
        }
    }

    private static void DefinePrivateMethod(JsObject target, JsSymbol key, JsFunction method, int kind)
    {
        // A getter and a setter can have the same name.
        var other = target.TryGetOwn(key, out var before, out _) ? before as Accessor : null;
        if (before is not null && (kind == 0 || other is null || (kind == 1 ? other.Get : other.Set) is not null))
        {
            throw TypeError($"Cannot initialize private methods of class twice on the same object");
        }

        target.Define(key, kind switch { 0 => method, 1 => new Accessor(method, other?.Set), _ => new Accessor(other?.Get, method) }, kind == 0 ? P.None : P.Accessor);
    }

    /// <summary>What a place in the code that copies the properties of objects has learned, about the last ones that came there.</summary>
    public sealed class Copies
    {
        private const int Most = 4;

        private readonly Known?[] _known = new Known?[Most];
        private int _next;

        /// <param name="From">The object that is copied.</param>
        /// <param name="Into">What it is copied into, or nothing if that is a new object.</param>
        /// <param name="Without">The names that aren't copied.</param>
        /// <param name="Result">What the other object becomes.</param>
        /// <param name="Places">Where each value goes, or comes from if some are left out.</param>
        internal sealed record Known(Shape From, Shape? Into, object?[] Without, Shape Result, int[] Places);

        internal Known? Find(Shape from, Shape into)
        {
            foreach (var known in _known)
            {
                if (known is not null && ReferenceEquals(known.From, from) && ReferenceEquals(known.Into, into))
                {
                    return known;
                }
            }

            return null;
        }

        internal Known? Find(Shape from, object?[] without)
        {
            foreach (var known in _known)
            {
                if (known is not null && ReferenceEquals(known.From, from) && (ReferenceEquals(known.Without, without) || known.Without.AsSpan().SequenceEqual(without)))
                {
                    return known;
                }
            }

            return null;
        }

        // Other threads can be here at the same time. The worst that can happen is that something has to be learned again.
        internal void Learn(Known known) => _known[(uint)_next++ % Most] = known;
    }

    /// <param name="room">How many more that come after it in the code.</param>
    public static void Spread(JsObject target, object? source, int room, ref Copies? site)
    {
        if (source is null or Null || source is not JsObject from && source is not string)
        {
            return;
        }

        if (source is string text)
        {
            source = ToObject(text);
        }

        from = (JsObject)source;
        if (target.TryCopy(from, room))
        {
            return;
        }

        var shape = from.Shape;
        if (from.GetType() == typeof(JsObject) && !shape.HasIndexes)
        {
            if (!shape.IsOwned && target.GetType() == typeof(JsObject) && shape.IsPlain)
            {
                if (site?.Find(shape, target.Shape) is { } known)
                {
                    if (known.Result.Count > target.Slots.Length)
                    {
                        Array.Resize(ref target.Slots, known.Result.Count + room);
                    }

                    for (var i = 0; i < known.Places.Length; i++)
                    {
                        target.Slots[known.Places[i]] = from.Slots[i];
                    }

                    target.Shape = known.Result;
                    return;
                }

                if (!target.Shape.IsOwned && target.Shape.IsPlain)
                {
                    var (into, places) = (target.Shape, new int[shape.Count]);
                    for (var i = 0; i < places.Length; i++)
                    {
                        var key = shape.KeyAt(i)!;
                        target.Define(key, from.Slots[i]);
                        places[i] = target.Shape.Find(key);
                    }

                    if (!target.Shape.IsOwned)
                    {
                        (site ??= new()).Learn(new(shape, into, [], target.Shape, places));
                    }

                    return;
                }
            }

            // A getter can change the object, and then the rest goes the long way.
            var hasSymbols = false;
            var at = 0;
            for (; at < shape.Count && ReferenceEquals(from.Shape, shape); at++)
            {
                var key = shape.KeyAt(at);
                hasSymbols |= key is JsSymbol;
                if (key is string && (shape.FlagsAt(at) & P.Enumerable) != 0)
                {
                    var value = from.Slots[at];
                    target.Define(key, (shape.FlagsAt(at) & P.Accessor) != 0 ? CallGetter(value, from) : value);
                }
            }

            if (at == shape.Count && !hasSymbols)
            {
                return;
            }

            SpreadRest(target, from, shape, at);
            return;
        }

        foreach (var key in from.OwnKeys())
        {
            if (from.IsEnumerable(key))
            {
                target.Define(key, from.Get(key));
            }
        }
    }

    // This is apart from the rest of it because an object is made for the function each time.
    private static void SpreadRest(JsObject target, JsObject from, Shape shape, int at)
    {
        foreach (var key in JsObject.InOrder(shape).SkipWhile(k => k is string && shape.Find(k) < at))
        {
            if (from.IsEnumerable(key))
            {
                target.Define(key, from.Get(key));
            }
        }
    }

    /// <summary>What is left of an object in {a, ...rest}.</summary>
    public static JsObject Rest(Realm realm, object? source, object?[] without, ref Copies? site)
    {
        var from = ToObject(source);
        var shape = from.Shape;
        if (from.GetType() == typeof(JsObject) && !shape.IsOwned && shape.IsPlain && !shape.HasIndexes && Array.TrueForAll(without, name => name is string))
        {
            if (site?.Find(shape, without) is not { } known)
            {
                var (left, places) = (Shape.Empty, new List<int>(shape.Count));
                for (var i = 0; i < shape.Count; i++)
                {
                    var key = shape.KeyAt(i)!;
                    if (Array.IndexOf(without, key) < 0)
                    {
                        left = left.Add(key, P.All);
                        places.Add(i);
                    }
                }

                known = new(shape, null, without, left, [.. places]);
                (site ??= new()).Learn(known);
            }

            var values = new object?[known.Places.Length];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = from.Slots[known.Places[i]];
            }

            return new(realm.ObjectPrototype, known.Result, values);
        }

        var rest = new JsObject(realm.ObjectPrototype);
        foreach (var key in from.OwnKeys())
        {
            if (!Array.Exists(without, w => key.Equals(ToKey(w))) && from.IsEnumerable(key))
            {
                rest.Define(key, from.Get(key));
            }
        }

        return rest;
    }

    public static object? CheckObject(object? value) =>
        value is null or Null ? throw TypeError($"Cannot destructure '{ToStr(value)}' as it is {ToStr(value)}.") : value;

    public static JsArray RestArguments(Realm realm, int from, int count, object? a, object? b, object? c, object?[]? more) =>
        new(realm.ArrayPrototype, new Args(count, a, b, c, more).ToArray(from));

    private static readonly Shape s_ofArguments = Shape.NewRoot().Add("length", P.Hidden).Add(JsSymbol.Iterator, P.Hidden);
    private static readonly Shape s_ofSloppyArguments = s_ofArguments.Add("callee", P.Hidden), s_ofStrictArguments = s_ofArguments.Add("callee", P.Accessor);

    public static JsObject Arguments(JsFunction self, int count, object? a, object? b, object? c, object?[]? more, bool isStrict)
    {
        var realm = self.Realm;
        var items = new Args(count, a, b, c, more).ToArray();
        return new JsArray(realm.ObjectPrototype, items, items.Length, isArguments: true)
        {
            Shape = isStrict ? s_ofStrictArguments : s_ofSloppyArguments,
            Slots = [Box(count), realm.ArrayValues, isStrict ? realm.NoCallee : self],
        };
    }

    public static object?[] CopyScope(object?[] variables)
    {
        foreach (var value in variables)
        {
            Shared(value);
        }

        return (object?[])variables.Clone();
    }

    public static JsFunction DefineClass(JsFunction type, object? parent, bool hasParent)
    {
        var realm = type.Realm;
        var prototype = new JsObject(realm.ObjectPrototype);
        if (hasParent)
        {
            if (parent is Null)
            {
                prototype.Proto = null;
            }
            else if (IsConstructor(parent))
            {
                var above = ((JsObject)parent!).Get("prototype");
                type.Proto = (JsObject)parent;
                prototype.Proto = above is JsObject or Null ? above as JsObject : throw TypeError($"Class extends value does not have valid prototype property {Describe(above)}");
            }
            else
            {
                throw TypeError($"Class extends value {Describe(parent)} is not a constructor or null");
            }
        }

        prototype.Add("constructor", type, P.Hidden);
        type.SetPrototype(prototype, P.None);
        type.Home = prototype;
        return type;
    }

    /// <summary>Remembers how the fields get their values, or runs it at once for static ones.</summary>
    public static void SetFields(JsFunction type, JsFunction fields, bool isStatic)
    {
        fields.Home = isStatic ? type : (JsObject)type.Get("prototype")!;
        if (isStatic)
        {
            Call(fields, type);
        }
        else
        {
            type.Fields = fields;
        }
    }

    /// <summary>The texts in the cases of a switch.</summary>
    public sealed class Cases
    {
        private readonly (string? Name, int Place)[] _all;

        public Cases(string names)
        {
            var each = names.Split('\0');
            _all = new (string?, int)[(int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)each.Length * 4)];
            for (var i = 0; i < each.Length; i++)
            {
                if (Find(each[i], out var free) < 0)
                {
                    _all[free] = (each[i], i);
                }
            }
        }

        // Some of the characters are enough to tell most names apart, so there is no need to look at all of them more than once.
        private int Find(string text, out int at)
        {
            var length = text.Length;
            var hash = length == 0 ? 0 : length + text[0] * 5 + text[length >> 1] * 23 + text[length - 1] * 71;
            for (at = hash & (_all.Length - 1); _all[at].Name is { } name; at = at + 1 & (_all.Length - 1))
            {
                if (ReferenceEquals(name, text) || name.Length == length && name == text)
                {
                    return _all[at].Place;
                }
            }

            return -1;
        }

        public int Find(string text) => Find(text, out _);
    }

    /// <summary>Which case of a switch a text is, or -1.</summary>
    public static int CaseOf(object? value, ref Cases? cases, string names)
    {
        cases ??= new(names);
        return value is string text ? cases.Find(text) : value is Rope rope ? cases.Find(rope.ToString()) : -1;
    }

    /// <summary>What a number is as an integer. For what no case can be, it is the least there is.</summary>
    public static int CaseOf(double value) => (int)value is var whole && whole == value ? whole : int.MinValue;

    public static int CaseOf(object? value) => value is double number ? CaseOf(number) : int.MinValue;

    public static object? Argument(object?[]? more, int index) => more is not null && index < more.Length ? more[index] : null;

    public static object NewPrivateName(string name) => new JsSymbol(name, isPrivate: true);

    /// <summary>It is a new object each time, but what it says is only read the first.</summary>
    public static JsObject Regex(Realm realm, string pattern, string flags, ref RegexText? written) => new JsRegExp(realm.RegExpPrototype, written ??= new(pattern, flags));

    public static JsArray TemplateStrings(Realm realm, string id, string?[] cooked, string[] raw)
    {
        if (!realm.Templates.TryGetValue(id, out var strings))
        {
            strings = new(realm.ArrayPrototype, [.. cooked]);
            var asWritten = new JsArray(realm.ArrayPrototype, [.. raw]);
            asWritten.Lock(isFrozen: true);
            strings.Add("raw", asWritten, P.None);
            strings.Lock(isFrozen: true);
            realm.Templates[id] = strings;
        }

        return strings;
    }

    // Iteration

    private static bool HasUsualIterator(JsArray array)
    {
        var realm = Realm.Current;
        return ReferenceEquals(array.Proto, realm.ArrayPrototype) && array.Shape.Count == 0 && !array.IsSlow && ReferenceEquals(realm.ArrayPrototype.Get(JsSymbol.Iterator), realm.ArrayValues);
    }

    public static Steps Iterate(object? values)
    {
        if (values is JsArray array && HasUsualIterator(array))
        {
            return new ArraySteps(array);
        }

        EnsureStack();
        return Iterate(values, (IsNullish(values) ? null : GetMethod(values, JsSymbol.Iterator)) ?? throw TypeError($"{Describe(values)} is not iterable"));
    }

    internal static Steps Iterate(object? values, object method) => Call(method, values) switch
    {
        JsSteps { IsUntouched: true } own => own.Steps,
        JsGenerator { IsUntouched: true } generator when Realm.Current.HasUsualGenerators(generator) => new GeneratorSteps(generator),
        JsObject iterator => new ObjectSteps(iterator),
        _ => throw TypeError("Result of the Symbol.iterator method is not an object"),
    };

    /// <summary>A method that doesn't have to be there. If it is something else than a function, that is an error.</summary>
    internal static object? GetMethod(object? target, object key)
    {
        var method = Get(target, key);
        return IsNullish(method) ? null : IsCallable(method) ? method : throw TypeError($"{Describe(method)} is not a function");
    }

    /// <summary>The first values, for [a, b] = values. With a rest, it is the last one.</summary>
    public static object?[] Take(Realm realm, object? from, int count, bool hasRest)
    {
        var taken = new object?[count + (hasRest ? 1 : 0)];
        if (from is JsArray { HasHoles: false } array && HasUsualIterator(array))
        {
            var values = array.Values;
            values[..Math.Min(count, values.Length)].CopyTo(taken);
            if (hasRest)
            {
                taken[count] = new JsArray(realm.ArrayPrototype, values.Length > count ? values[count..].ToArray() : []);
            }

            return taken;
        }

        var steps = Iterate(from);
        var isDone = false;
        for (var i = 0; i < count && !isDone; i++)
        {
            if (steps.MoveNext())
            {
                taken[i] = steps.Current;
            }
            else
            {
                isDone = true;
            }
        }

        if (hasRest)
        {
            var rest = new JsArray(realm.ArrayPrototype, []);
            while (!isDone && steps.MoveNext())
            {
                rest.Push(steps.Current);
            }

            taken[count] = rest;
        }
        else if (!isDone)
        {
            steps.Close();
        }

        return taken;
    }

    /// <summary>The next value, or undefined if there are no more.</summary>
    public static object? TakeNext(Steps steps) => steps.MoveNext() ? steps.Current : null;

    /// <summary>All the values that are left.</summary>
    public static JsArray TakeRest(Realm realm, Steps steps)
    {
        var rest = new JsArray(realm.ArrayPrototype, []);
        while (steps.MoveNext())
        {
            rest.Push(steps.Current);
        }

        return rest;
    }

    public static object?[] KeysForIn(object? target)
    {
        if (target is null or Null)
        {
            return [];
        }

        if (target is JsObject first && first.GetType() == typeof(JsObject) && HasNothingToShow(first.Proto))
        {
            return first.Shape.Shown;
        }

        var keys = new List<object>();
        HashSet<object>? seen = null;
        for (var o = ToObject(target); o is not null; o = o.GetProto())
        {
            if (o != target && HasNothingToShow(o))
            {
                break;
            }

            foreach (var key in o.OwnKeys())
            {
                // One that isn't shown hides those with the same name further up.
                if (key is string && (seen ??= []).Add(key) && o.IsEnumerable(key))
                {
                    keys.Add(key);
                }
            }
        }

        return [.. keys];
    }

    // Most prototypes have only methods, and then there is nothing to compare.
    private static bool HasNothingToShow(JsObject? o)
    {
        for (; o is not null; o = o.Proto)
        {
            if (o.Shape.Shown.Length > 0 || o.GetType() != typeof(JsObject) && o is not (JsRoot or JsArray { Count: 0, IsSlow: false } or JsFunction))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether a key that for in is about to give still is there.</summary>
    public static bool IsStillIn(object? target, object? key) => target is not JsObject o || o.Has(key!);
}
