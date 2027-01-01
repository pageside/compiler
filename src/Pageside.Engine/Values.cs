using System.Globalization;
using System.Numerics;

namespace Pageside.Engine;

/// <summary>What null is in scripts. In .NET, null is undefined.</summary>
public sealed class Null
{
    public static readonly Null Value = new();

    private Null()
    {
    }

    public override string ToString() => "null";
}

/// <summary>An object, a function or a symbol in an engine.</summary>
public class JsObject
{
    internal JsObject(JsEngine engine, nint reference) => (Engine, Reference) = (engine, reference);

    ~JsObject() => Engine.Node.Release(Reference);

    internal JsEngine Engine { get; }

    /// <summary>What keeps it alive in the engine.</summary>
    internal nint Reference { get; }

    public object? Get(string name) => Engine.Call("get", this, name);
}

public sealed class JsArray : JsObject
{
    internal JsArray(JsEngine engine, nint reference) : base(engine, reference)
    {
    }

    public IReadOnlyList<object?> Values
    {
        get
        {
            var values = Engine.Node.ReadArray(Reference);
            GC.KeepAlive(this);
            return values;
        }
    }
}

public sealed class JsPromise : JsObject
{
    private IReadOnlyList<object?>? _answer;

    internal JsPromise(JsEngine engine, nint reference) : base(engine, reference)
    {
    }

    public bool IsSettled => Answer.Count > 0;

    public bool IsRejected => Answer is [true, ..];

    /// <summary>What it gave, or why it failed.</summary>
    public object? Value => Answer is [_, var value] ? value : null;

    private IReadOnlyList<object?> Answer => _answer is { Count: > 0 } ? _answer : _answer = ((JsArray)Engine.Call("watch", this)!).Values;
}

/// <summary>What a function in C# is called with. What isn't there is undefined, as in scripts.</summary>
public readonly struct Args(object?[] values)
{
    public int Count => values.Length;

    public object? this[int index] => index < values.Length ? values[index] : null;

    public object?[] ToArray() => [.. values];
}

/// <summary>A script threw something.</summary>
public sealed class JsException : Exception
{
    internal JsException(string message, string details, object? value) : base(message) => (Details, Value) = (details, value);

    public JsException(object? value) : this((value as JsObject)?.Engine.Call("describe", value) is JsArray { Values: [string message, string details] } ? (message, details) : (Runtime.ToStr(value), Runtime.ToStr(value)), value)
    {
    }

    private JsException((string Message, string Details) text, object? value) : this(text.Message, text.Details, value)
    {
    }

    /// <summary>What it threw.</summary>
    public object? Value { get; }

    /// <summary>The message, and after it where in the scripts it happened, with a line for each function.</summary>
    public string Details { get; }
}

/// <summary>Does what String() and Number() do in scripts.</summary>
public static class Runtime
{
    public static bool IsNullish(object? value) => value is null or Null;

    public static string ToStr(object? value) => value switch
    {
        null => "undefined",
        string text => text,
        bool truth => truth ? "true" : "false",
        double number => ToStr(number),
        BigInteger number => number.ToString(CultureInfo.InvariantCulture),
        JsObject known => (string)known.Engine.Call("text", known)!,
        _ => value.ToString()!,
    };

    /// <summary>A text has to be a decimal number. Scripts can read others too, such as 0x10.</summary>
    public static double ToNumber(object? value) => value switch
    {
        null => double.NaN,
        Null => 0,
        double number => number,
        bool truth => truth ? 1 : 0,
        string text when text.Trim() == "" => 0,
        string text => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : double.NaN,
        JsObject known => (double)known.Engine.Call("number", known)!,
        _ => throw new NotSupportedException($"A {value.GetType().Name} can't be made a number."),
    };

    private static string ToStr(double number)
    {
        if (!double.IsFinite(number) || number == 0)
        {
            return double.IsNaN(number) ? "NaN" : number == 0 ? "0" : number > 0 ? "Infinity" : "-Infinity";
        }

        // .NET finds the same digits as scripts do, but writes them with an exponent for other numbers.
        var parts = Math.Abs(number).ToString("E16", CultureInfo.InvariantCulture);
        var shortest = Math.Abs(number).ToString("R", CultureInfo.InvariantCulture);
        var exponent = int.Parse(parts[(parts.IndexOf('E') + 1)..], CultureInfo.InvariantCulture);
        var digits = shortest.Split('E')[0].Replace(".", "").Trim('0');
        var text = exponent switch
        {
            >= 21 or < -6 => $"{digits[0]}{(digits.Length > 1 ? $".{digits[1..]}" : "")}e{(exponent < 0 ? '-' : '+')}{Math.Abs(exponent)}",
            < 0 => $"0.{new string('0', -exponent - 1)}{digits}",
            _ when digits.Length <= exponent + 1 => digits.PadRight(exponent + 1, '0'),
            _ => $"{digits[..(exponent + 1)]}.{digits[(exponent + 1)..]}",
        };
        return number < 0 ? $"-{text}" : text;
    }
}
