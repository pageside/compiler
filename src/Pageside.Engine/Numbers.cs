using System.Runtime.CompilerServices;

namespace Pageside.Engine;

/// <summary>
/// Any value, but a number that has just been worked out isn't an object. It is for variables that nearly always are numbers, when that isn't certain.
/// </summary>
public readonly struct Value
{
    private static readonly object s_isNumber = new();

    private readonly object? _other;
    private readonly double _number;

    public Value(object? value) => _other = value;

    public Value(double number) => (_other, _number) = (s_isNumber, number);

    internal bool IsNumber
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ReferenceEquals(_other, s_isNumber);
    }

    /// <summary>The number, if that is known to be what it is.</summary>
    internal double Number => _number;

    /// <summary>The value when it isn't a number without an object.</summary>
    internal object? Other => _other;

    internal object? ToObject() => IsNumber ? Runtime.Box(_number) : _other;

    internal bool TryGetNumber(out double number)
    {
        number = _number;
        if (IsNumber)
        {
            return true;
        }

        if (_other is double known)
        {
            number = known;
            return true;
        }

        return false;
    }
}

// What can be done with values that may be numbers without an object. Two numbers are taken care of where the script is, and the rest here.
public static unsafe partial class Runtime
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Value ToValue(object? value) => new(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Value ToValue(double value) => new(value);

    public static object? FromValue(Value value) => value.ToObject();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double ToNumber(Value value) => value.IsNumber ? value.Number : ToNumber(value.Other);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int ToInt32(Value value) => ToInt32(ToNumber(value));

    public static bool Truthy(Value value) => value.IsNumber ? Truthy(value.Number) : Truthy(value.Other);

    public static string ToStr(Value value) => value.IsNumber ? ToStr(value.Number) : ToStr(value.Other);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Value Add(Value a, Value b) => a.IsNumber && b.IsNumber ? new(a.Number + b.Number) : AddSlow(a, b);

    private static Value AddSlow(Value a, Value b) => a.TryGetNumber(out var x) && b.TryGetNumber(out var y) ? new(x + y) : new(Add(a.ToObject(), b.ToObject()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Less(Value a, Value b) => a.IsNumber && b.IsNumber ? a.Number < b.Number : LessSlow(a, b);

    private static bool LessSlow(Value a, Value b) => a.TryGetNumber(out var x) && b.TryGetNumber(out var y) ? x < y : Less(a.ToObject(), b.ToObject());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool LessOrEqual(Value a, Value b) => a.IsNumber && b.IsNumber ? a.Number <= b.Number : LessOrEqualSlow(a, b);

    private static bool LessOrEqualSlow(Value a, Value b) => a.TryGetNumber(out var x) && b.TryGetNumber(out var y) ? x <= y : LessOrEqual(a.ToObject(), b.ToObject());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Greater(Value a, Value b) => a.IsNumber && b.IsNumber ? a.Number > b.Number : GreaterSlow(a, b);

    private static bool GreaterSlow(Value a, Value b) => a.TryGetNumber(out var x) && b.TryGetNumber(out var y) ? x > y : Greater(a.ToObject(), b.ToObject());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool GreaterOrEqual(Value a, Value b) => a.IsNumber && b.IsNumber ? a.Number >= b.Number : GreaterOrEqualSlow(a, b);

    private static bool GreaterOrEqualSlow(Value a, Value b) => a.TryGetNumber(out var x) && b.TryGetNumber(out var y) ? x >= y : GreaterOrEqual(a.ToObject(), b.ToObject());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool StrictEquals(Value a, Value b) => a.IsNumber && b.IsNumber ? a.Number == b.Number : StrictEqualsSlow(a, b);

    private static bool StrictEqualsSlow(Value a, Value b)
    {
        if (a.TryGetNumber(out var x))
        {
            return b.TryGetNumber(out var y) && x == y;
        }

        return !b.TryGetNumber(out _) && StrictEquals(a.Other, b.Other);
    }

    public static object? GetIndex(object? target, Value key) => key.IsNumber ? GetIndex(target, key.Number) : GetIndex(target, key.Other);

    public static void SetIndex(object? target, Value key, object? value, bool isStrict)
    {
        if (key.IsNumber)
        {
            SetIndex(target, key.Number, value, isStrict);
        }
        else
        {
            SetIndex(target, key.Other, value, isStrict);
        }
    }

    public static Value GetLengthAsValue(object? target, ref Site? site) => target switch
    {
        JsArray { IsArguments: false } array => new(array.Length),
        string text => new(text.Length),
        _ => new(Get(target, "length", ref site)),
    };

    public static int CaseOf(Value value) => value.TryGetNumber(out var number) ? CaseOf(number) : int.MinValue;

    /// <summary>The value if it is a text, and charCodeAt does what it always does. Otherwise nothing.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string? TextWithCodes(object? value, JsFunction caller) =>
        !caller.Realm.HasUsualCharCodeAt ? null : value is string text ? text : value is Rope rope ? rope.ToString() : null;

    /// <summary>A character as a whole number, or 0 if there is none at the place.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CodeAt(string text, double index) => (int)index is var at && (uint)at < (uint)text.Length && at == index ? text[at] : ToInt32(CodeSlow(text, index));

    /// <summary>A character as a whole number, or 0 if there is none at the place.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CodeAt(string text, long index) => (ulong)index < (ulong)text.Length ? text[(int)index] : 0;

    /// <summary>A character as a number, or NaN if there is none at the place.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double CodeOrNaN(string text, double index) => (int)index is var at && (uint)at < (uint)text.Length && at == index ? text[at] : CodeSlow(text, index);

    /// <summary>A character as a number, or NaN if there is none at the place.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double CodeOrNaN(string text, long index) => (ulong)index < (ulong)text.Length ? text[(int)index] : double.NaN;

    // What comes after the point in a number doesn't count, and what isn't a number is 0.
    private static double CodeSlow(string text, double index) =>
        (double.IsNaN(index) ? 0 : Math.Truncate(index)) is var at && at >= 0 && at < text.Length ? text[(int)at] : double.NaN;

    /// <summary>a.charCodeAt(b), without objects for the numbers.</summary>
    public static Value CallCharCodeAt(object? function, object? self, Value index)
    {
        if (self is Rope rope)
        {
            self = rope.ToString();
        }

        if (self is string text && function is NativeFunction { IsCharCodeAt: true } && index.TryGetNumber(out var place) && (int)place is var i && i == place && (uint)i < (uint)text.Length)
        {
            return new((double)text[i]);
        }

        return new(Call(function, self, 1, index.ToObject(), null, null, null));
    }
}
