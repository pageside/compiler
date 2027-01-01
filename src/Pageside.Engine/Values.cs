using System.Globalization;
using System.Numerics;
using Microsoft.ClearScript;
using Microsoft.ClearScript.JavaScript;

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
    internal JsObject(JsEngine engine, ScriptObject script) => (Engine, Script) = (engine, script);

    internal JsEngine Engine { get; }

    internal ScriptObject Script { get; }

    public object? Get(string name) => Engine.ToDotNet(Script.GetProperty(name));
}

public sealed class JsArray : JsObject
{
    internal JsArray(JsEngine engine, ScriptObject script) : base(engine, script)
    {
    }

    public IReadOnlyList<object?> Values => [.. ((IEnumerable<object?>)Script).Select(Engine.ToDotNet)];
}

public sealed class JsPromise : JsObject
{
    private readonly JavaScriptObjectFlags _flags;

    internal JsPromise(JsEngine engine, ScriptObject script) : base(engine, script) => _flags = ((IJavaScriptObject)script).Flags;

    public bool IsSettled => !_flags.HasFlag(JavaScriptObjectFlags.Pending);

    public bool IsRejected => _flags.HasFlag(JavaScriptObjectFlags.Rejected);

    /// <summary>What it gave, or why it failed.</summary>
    public object? Value => Engine.Call("settled", Script) is JsArray { Values: [var value] } ? value : null;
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
    private JsException(string message, string details, object? value, Exception? inner) : base(message, inner) => (Details, Value) = (details, value);

    public JsException(object? value) : this(Describe(value), Stack(value) ?? Describe(value), value, null)
    {
    }

    /// <summary>What it threw.</summary>
    public object? Value { get; }

    /// <summary>The message, and after it where in the scripts it happened, with a line for each function.</summary>
    public string Details { get; }

    internal static Exception From(ScriptEngineException error, JsEngine? engine = null)
    {
        if (error.Message == "RangeError: Maximum call stack size exceeded")
        {
            return new InsufficientExecutionStackException(error.Message, error);
        }

        var value = error.ScriptExceptionAsObject is { } thrown ? engine?.ToDotNet(thrown) : null;
        var details = value is null ? error.Message : new JsException(value).Details;
        // A script that can't be read has no functions that were running, but ClearScript knows where the error is.
        if (error.Message.StartsWith("SyntaxError", StringComparison.Ordinal) && !details.Contains("\n    at ", StringComparison.Ordinal) && error.ErrorDetails?.Split("\n    at ") is [_, var place, ..])
        {
            details += $"\n    at {place.Split(" -> ")[0]}";
        }

        return new JsException(error.Message, details, value, error);
    }

    /// <summary>What V8 says about where it happened, without our own functions.</summary>
    private static string? Stack(object? value) => (value as JsObject)?.Get("stack") is string { Length: > 0 } stack
        ? string.Join('\n', stack.Split('\n').Where(l => !l.StartsWith("    at ", StringComparison.Ordinal) || !l.Contains("(Pageside.Engine:", StringComparison.Ordinal) && !l.Contains("FastHostFunction.", StringComparison.Ordinal)))
        : null;

    private static string Describe(object? value) =>
        value is JsObject error && error.Get("message") is { } message ? $"{Runtime.ToStr(error.Get("name"))}: {Runtime.ToStr(message)}" : Runtime.ToStr(value);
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
        JsObject known => (string)known.Engine.Call("text", known.Script)!,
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
        JsObject known => (double)known.Engine.Call("number", known.Script)!,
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
