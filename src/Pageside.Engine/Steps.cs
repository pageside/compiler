namespace Pageside.Engine;

/// <summary>Goes through values, one at a time.</summary>
public abstract class Steps
{
    public object? Current { get; protected set; }

    public abstract bool MoveNext();

    /// <summary>Tells it that nobody will ask for more.</summary>
    public virtual void Close()
    {
    }

    /// <summary>The same, when something else already has gone wrong.</summary>
    public void CloseQuietly()
    {
        try
        {
            Close();
        }
        catch (Exception e)
        {
            Runtime.Kept(e);
        }
    }
}

internal sealed class ArraySteps(JsArray array) : Steps
{
    private int _next;

    public override bool MoveNext()
    {
        if (_next >= array.Count)
        {
            // It doesn't start again if the array grows.
            _next = int.MaxValue;
            return false;
        }

        Current = array.Items[_next++];
        return true;
    }
}

internal sealed class TextSteps(string text) : Steps
{
    private int _next;

    public override bool MoveNext()
    {
        if (_next >= text.Length)
        {
            return false;
        }

        var length = char.IsHighSurrogate(text[_next]) && _next + 1 < text.Length && char.IsLowSurrogate(text[_next + 1]) ? 2 : 1;
        Current = length == 1 ? Runtime.CharText(text[_next]) : text.Substring(_next, 2);
        _next += length;
        return true;
    }
}

internal sealed class ObjectSteps(JsObject iterator) : Steps
{
    private readonly object? _next = iterator.Get("next");
    private bool _isOver;

    public override bool MoveNext()
    {
        // If this goes wrong, it isn't told that it is over.
        _isOver = true;
        if (Runtime.Call(_next, iterator) is not JsObject result)
        {
            throw Runtime.TypeError("Iterator result is not an object");
        }

        if (Runtime.Truthy(result.Get("done")))
        {
            return false;
        }

        Current = result.Get("value");
        _isOver = false;
        return true;
    }

    public override void Close()
    {
        if (_isOver)
        {
            return;
        }

        _isOver = true;
        Runtime.CloseIterator(iterator);
    }
}

internal sealed class ListSteps(IEnumerator<object?> values) : Steps
{
    public override bool MoveNext()
    {
        if (!values.MoveNext())
        {
            return false;
        }

        Current = values.Current;
        return true;
    }
}

/// <summary>Goes through what a generator gives, without an object for each value.</summary>
internal sealed class GeneratorSteps(JsGenerator generator) : Steps
{
    private bool _isOver;

    public override bool MoveNext()
    {
        _isOver = true;
        _isOver = generator.Send(SendMode.Next, null, out var value);
        Current = _isOver ? null : value;
        return !_isOver;
    }

    public override void Close()
    {
        if (!_isOver)
        {
            _isOver = true;
            generator.Send(SendMode.Return, null, out _);
        }
    }
}

/// <summary>An iterator over something in C#, seen from JavaScript.</summary>
public sealed class JsSteps(JsObject proto, Steps steps) : JsObject(proto)
{
    public Steps Steps { get; } = steps;

    /// <summary>Whether nobody has given it a next of its own.</summary>
    public bool IsUntouched => Shape.Count == 0;
}

/// <summary>What for await goes through.</summary>
public sealed class AsyncSteps(JsObject iterator) : Steps
{
    private readonly object? _next = iterator.Get("next");
    private bool _isOver;

    public override bool MoveNext() => throw new NotSupportedException();

    /// <summary>Gives a promise of the next value.</summary>
    public object? Ask()
    {
        _isOver = true;
        return Runtime.Call(_next, iterator);
    }

    /// <summary>Is given what the promise became. It is false when there are no more values.</summary>
    public bool Receive(object? answer)
    {
        if (answer is not JsObject result)
        {
            throw Runtime.TypeError($"Iterator result {Runtime.Describe(answer)} is not an object");
        }

        if (Runtime.Truthy(result.Get("done")))
        {
            return false;
        }

        Current = result.Get("value");
        _isOver = false;
        return true;
    }

    /// <summary>Tells it that nobody will ask for more. It gives something to wait for, or null.</summary>
    public object? AskToClose()
    {
        if (_isOver)
        {
            return null;
        }

        _isOver = true;
        // What isn't an object is an error, but nothing would look like there is nothing to wait for.
        return iterator.Get("return") is var end && Runtime.IsNullish(end) ? null : Runtime.Call(end, iterator) ?? Null.Value;
    }
}
