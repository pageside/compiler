using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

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
    internal JsObject(JsEngine engine, nint value)
    {
        (Engine, Pointer) = (engine, value);
        engine.Protect(value);
    }

    ~JsObject() => Engine.Forget(Pointer);

    internal JsEngine Engine { get; }

    internal nint Pointer { get; }

    public object? Get(string name) => Engine.Get(this, name);
}

public sealed class JsArray : JsObject
{
    internal JsArray(JsEngine engine, nint value) : base(engine, value)
    {
    }

    public IReadOnlyList<object?> Values => Engine.Items(this);
}

public sealed class JsPromise : JsObject
{
    private JsArray? _answer;

    internal JsPromise(JsEngine engine, nint value) : base(engine, value)
    {
    }

    public bool IsSettled => Answer.Count > 0;

    public bool IsRejected => Answer is [true, _];

    /// <summary>What it gave, or why it failed.</summary>
    public object? Value => Answer is [_, var value] ? value : null;

    private IReadOnlyList<object?> Answer => (_answer ??= Engine.Settled(this)).Values;
}

/// <summary>What a function in C# is called with. What isn't there is undefined, as in scripts.</summary>
public readonly struct Args(object?[] values)
{
    public int Count => values.Length;

    public object? this[int index] => index < values.Length ? values[index] : null;

    public object?[] ToArray() => [.. values];
}

/// <summary>A script threw something.</summary>
public sealed partial class JsException : Exception
{
    public JsException(object? value) : this(value, null)
    {
    }

    /// <param name="value">What it threw.</param>
    /// <param name="inner">What a function in C# threw, if it comes from there.</param>
    internal JsException(object? value, Exception? inner) : base(Describe(value), inner)
    {
        Value = value;
        Details = $"{Message}{Places(value)}";
    }

    /// <summary>The same, when the engine is gone that it comes from.</summary>
    internal JsException(JsException error) : base(error.Message, error) => Details = error.Details;

    /// <summary>What it threw.</summary>
    public object? Value { get; }

    /// <summary>The message, and after it where in the scripts it happened, with a line for each function.</summary>
    public string Details { get; }

    /// <summary>JavaScriptCore writes name@file:line:column. We write it as Node does, which other programs understand, without our own functions and those built in.</summary>
    private static string Places(object? value)
    {
        if (value is not JsObject error)
        {
            return "";
        }

        var stack = error.Get("stack") as string ?? "";
        var places = Place().Matches(stack).Where(m => m.Groups["file"].Value != JsEngine.HostName)
            .Select(m => (Name: m.Groups["name"].Value, At: $"{m.Groups["file"].Value}:{m.Groups["place"].Value}"))
            .Select(p => p.Name is "" || p.Name.EndsWith(" code", StringComparison.Ordinal) ? p.At : $"{p.Name} ({p.At})").ToList();
        // A script that can't be read has no functions that were running, but the error knows its line.
        if (stack == "" && error.Get("sourceURL") is string { Length: > 0 } file && error.Get("line") is double line)
        {
            places.Add($"{file}:{Runtime.ToStr(line)}:1");
        }

        return string.Concat(places.Select(p => $"\n    at {p}"));
    }

    private static string Describe(object? value) =>
        value is JsObject error && error.Get("message") is { } message ? $"{Runtime.ToStr(error.Get("name"))}: {Runtime.ToStr(message)}" : Runtime.ToStr(value);

    [GeneratedRegex(@"^(?:(?<name>[^\n]*)@)?(?<file>[^\n]+?):(?<place>\d+:\d+)$", RegexOptions.Multiline)]
    private static partial Regex Place();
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
        JsObject known => known.Engine.ToText(known),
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
        JsObject known => known.Engine.ToNumber(known),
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
