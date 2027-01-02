namespace Pageside.Engine;

/// <summary>Where the parameters of a function are, when a script can change them through arguments.</summary>
/// <param name="Variables">The variables of the function.</param>
/// <param name="Slots">The place of each parameter there. It is 0 for one that doesn't follow arguments, which nobody can make it do again.</param>
/// <param name="Count">How many arguments the function was given. Parameters after them don't follow anything.</param>
internal sealed record Parameters(object?[] Variables, int[] Slots, int Count)
{
    public int[] Slots { get; private set; } = Slots;

    public int SlotOf(uint index) => index < Count && index < Slots.Length ? Slots[index] : 0;

    public void LetGo(uint index)
    {
        if (SlotOf(index) > 0)
        {
            // All calls of the function have the same array from the start.
            Slots = [.. Slots];
            Slots[index] = 0;
        }
    }
}

// arguments in code that isn't strict, where arguments[0] and the first parameter always are the same. Both have the value, and a change of one of them is done to the other too.
public sealed partial class JsArray
{
    private static readonly JsSymbol s_parameters = new("parameters", isPrivate: true);

    private bool IsMapped => (ItemFlags & P.Mapped) != 0;

    private Parameters Parameters => (Parameters)Slots[Shape.Find(s_parameters)]!;

    /// <summary>Makes arguments follow the parameters, when nobody has done anything with it yet.</summary>
    internal JsArray Follow(Parameters parameters)
    {
        ItemFlags |= P.Mapped;
        Add(s_parameters, parameters, P.None);
        return this;
    }

    /// <summary>What lets others do with the values.</summary>
    private P FlagsOfItems => ItemFlags & ~P.Mapped;

    // After something in arguments has changed.
    private void TellParameter(uint index, object? value)
    {
        var parameters = Parameters;
        if (parameters.SlotOf(index) is > 0 and var slot)
        {
            parameters.Variables[slot] = Runtime.Shared(value);
        }
    }

    /// <summary>After a parameter has changed.</summary>
    internal void TellArguments(int index, object? value)
    {
        // Without parameters, a script can only read it, but eval didn't know that.
        var place = Shape.Find(s_parameters);
        if (place < 0 ? index >= Count : !IsMapped || Parameters.SlotOf((uint)index) == 0)
        {
            return;
        }

        if (IsSlow)
        {
            Slots[Shape.Find(Runtime.ToStr(index))] = value;
        }
        else
        {
            Items[index] = value;
        }
    }

    private bool TryDefineMapped(uint index, object key, in Descriptor wanted)
    {
        if (!base.TryDefine(key, wanted))
        {
            return false;
        }

        if (wanted.IsAccessor)
        {
            Parameters.LetGo(index);
            return true;
        }

        if (wanted.HasValue)
        {
            TellParameter(index, wanted.Value);
        }

        if ((wanted.Given & P.Writable) != 0 && (wanted.Flags & P.Writable) == 0)
        {
            Parameters.LetGo(index);
        }

        return true;
    }
}

public static unsafe partial class Runtime
{
    /// <summary>arguments in code that isn't strict, when a script can do more with it than to read it.</summary>
    /// <param name="arguments">What it has been given.</param>
    /// <param name="variables">The variables of the function.</param>
    /// <param name="slots">Where the parameters are in them, when that has been read before.</param>
    /// <param name="places">The same as a text.</param>
    public static JsObject Mapped(JsObject arguments, object?[] variables, ref int[]? slots, string places) =>
        ((JsArray)arguments).Follow(new(variables, slots ??= [.. places.Split(',').Select(int.Parse)], ((JsArray)arguments).Count));

    /// <summary>A parameter has got another value, and arguments can only be read.</summary>
    public static void SetArgument(object? arguments, int index, object? value)
    {
        var array = (JsArray)arguments!;
        if (index < array.Count)
        {
            array.Items[index] = Shared(value);
        }
    }

    /// <summary>A parameter has got another value, and a script can have done anything with arguments.</summary>
    public static void SetMappedArgument(object? arguments, int index, object? value) => ((JsArray)arguments!).TellArguments(index, Shared(value));
}
