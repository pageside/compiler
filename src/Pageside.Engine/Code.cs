using System.Reflection;
using System.Reflection.Emit;

namespace Pageside.Engine;

/// <summary>
/// Writes IL, and can keep track of what is on the stack. A function that waits in the middle of an expression has to put away what is there,
/// because in .NET the stack is gone when the method returns.
/// </summary>
internal sealed class Code(ILGenerator il, bool isTracking)
{
    /// <summary>What there is on the stack, as far as it matters for putting it in a variable.</summary>
    public enum Slot { Object, Double, Int, Long, Address }

    private readonly Dictionary<Label, Slot[]> _atLabels = [];
    private bool _isReachable = true;

    public List<Slot> Stack { get; } = [];

    /// <summary>Where the function tells where in the source it has come, if it does.</summary>
    public LocalBuilder? Spot { get; set; }

    /// <summary>Where in the source the code comes from that is written now.</summary>
    public int Position { get; set; }

    /// <summary>What the function has told for sure when it comes here.</summary>
    private int _told = -1;

    private static readonly HashSet<string> s_quiet =
    [
        nameof(Runtime.Box), nameof(Runtime.Truthy), nameof(Runtime.IsNullish), nameof(Runtime.StrictEquals), nameof(Runtime.NewObject), nameof(Runtime.NewArray),
        nameof(Runtime.Closure), nameof(Runtime.NamedClosure), nameof(Runtime.TypeOf), nameof(Runtime.TypeIs), nameof(Runtime.CaseOf), nameof(Runtime.Append),
        nameof(Runtime.AppendHole), nameof(Runtime.ToValue), nameof(Runtime.FromValue), nameof(Runtime.Kept), nameof(Runtime.Caught), nameof(Runtime.EnsureStackFor),
        nameof(Runtime.Enter), nameof(Runtime.Leave), nameof(Runtime.Return), nameof(Runtime.CopyScope), nameof(Runtime.Regex), nameof(Runtime.Argument),
        nameof(string.Concat),
    ];

    /// <summary>Tells where the function is, before a call that can end in an error.</summary>
    private void Tell()
    {
        if (Spot is not null && _told != Position)
        {
            il.Emit(OpCodes.Ldloc, Spot);
            il.Emit(OpCodes.Ldc_I4, Position);
            il.Emit(OpCodes.Stind_I4);
            _told = Position;
        }
    }

    /// <summary>All variables so far, except those that were made with isLasting.</summary>
    public List<LocalBuilder> Locals { get; } = [];

    /// <param name="type">What is in it.</param>
    /// <param name="isKept">Whether it keeps its value while the function waits.</param>
    public LocalBuilder DeclareLocal(Type type, bool isKept = true)
    {
        var local = il.DeclareLocal(type);
        if (isKept)
        {
            Locals.Add(local);
        }

        return local;
    }

    public Label DefineLabel() => il.DefineLabel();

    public void MarkLabel(Label label)
    {
        il.MarkLabel(label);
        _told = -1;
        if (isTracking && !_isReachable)
        {
            Stack.Clear();
            Stack.AddRange(_atLabels.GetValueOrDefault(label, []));
            _isReachable = true;
        }
    }

    private static Slot SlotOf(Type type) =>
        type == typeof(double) ? Slot.Double : type == typeof(long) ? Slot.Long : type.IsByRef || type.IsPointer ? Slot.Address : type.IsValueType ? Slot.Int : Slot.Object;

    private void Track(OpCode code, Slot? pushed = null)
    {
        if (!isTracking)
        {
            return;
        }

        Pop(code.StackBehaviourPop switch
        {
            StackBehaviour.Pop0 => 0,
            StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
            StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
            StackBehaviour.Popref_popi_popref or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_pop1 => 3,
            _ => throw new NotSupportedException($"{code}: {code.StackBehaviourPop}"),
        });
        switch (code.StackBehaviourPush)
        {
            case StackBehaviour.Push0: break;
            case StackBehaviour.Pushi: Stack.Add(pushed ?? Slot.Int); break;
            case StackBehaviour.Pushi8: Stack.Add(Slot.Long); break;
            case StackBehaviour.Pushr8: Stack.Add(Slot.Double); break;
            case StackBehaviour.Pushref: Stack.Add(Slot.Object); break;
            case StackBehaviour.Push1: Stack.Add(pushed!.Value); break;
            default: throw new NotSupportedException($"{code}: {code.StackBehaviourPush}");
        }

        _isReachable &= code.FlowControl is not (FlowControl.Branch or FlowControl.Return or FlowControl.Throw);
    }

    private void Pop(int count)
    {
        // Code that is never reached may pop what isn't there.
        Stack.RemoveRange(Math.Max(0, Stack.Count - count), Math.Min(count, Stack.Count));
    }

    public void Emit(OpCode code)
    {
        il.Emit(code);
        if (!isTracking)
        {
            return;
        }

        if (code == OpCodes.Dup)
        {
            Stack.Add(Stack[^1]);
        }
        else if (code == OpCodes.Ret)
        {
            Stack.Clear();
            _isReachable = false;
        }
        else
        {
            // Arithmetic gives what it is given.
            Track(code, code.StackBehaviourPush == StackBehaviour.Push1 && Stack.Count > 0 && code != OpCodes.Ldarg_0 && code != OpCodes.Ldarg_1 ? Stack[^1] : Slot.Object);
        }
    }

    public void Emit(OpCode code, int value)
    {
        il.Emit(code, value);
        Track(code);
    }

    public void Emit(OpCode code, long value)
    {
        il.Emit(code, value);
        Track(code);
    }

    public void Emit(OpCode code, byte value)
    {
        il.Emit(code, value);
        Track(code, value == 2 ? Slot.Int : Slot.Object);
    }

    public void Emit(OpCode code, double value)
    {
        il.Emit(code, value);
        Track(code);
    }

    public void Emit(OpCode code, string value)
    {
        il.Emit(code, value);
        Track(code);
    }

    public void Emit(OpCode code, Type type)
    {
        il.Emit(code, type);
        Track(code);
    }

    public void Emit(OpCode code, FieldInfo field)
    {
        il.Emit(code, field);
        Track(code, code == OpCodes.Ldsflda || code == OpCodes.Ldflda ? Slot.Address : SlotOf(field.FieldType));
    }

    public void Emit(OpCode code, LocalBuilder local)
    {
        il.Emit(code, local);
        Track(code, SlotOf(local.LocalType));
    }

    public void Emit(OpCode code, MethodInfo method)
    {
        if (code != OpCodes.Ldftn && !s_quiet.Contains(method.Name))
        {
            Tell();
        }

        il.Emit(code, method);
        if (!isTracking)
        {
            return;
        }

        if (code == OpCodes.Ldftn)
        {
            Stack.Add(Slot.Address);
            return;
        }

        Pop(method.GetParameters().Length + (method.IsStatic ? 0 : 1));
        if (method.ReturnType != typeof(void))
        {
            Stack.Add(SlotOf(method.ReturnType));
        }
    }

    /// <summary>Calls a method in the script, which can't tell about itself until all of it is written.</summary>
    public void EmitCall(MethodInfo method, int parameters)
    {
        Tell();
        il.Emit(OpCodes.Call, method);
        if (isTracking)
        {
            Pop(parameters);
            Stack.Add(Slot.Object);
        }
    }

    public void Emit(OpCode code, Label label)
    {
        il.Emit(code, label);
        if (code == OpCodes.Leave)
        {
            Stack.Clear();
        }

        Track(code);
        Remember(label);
    }

    public void Emit(OpCode code, Label[] labels)
    {
        il.Emit(code, labels);
        Track(code);
        Array.ForEach(labels, Remember);
    }

    private void Remember(Label label)
    {
        if (isTracking && Stack.Count > 0)
        {
            _atLabels.TryAdd(label, [.. Stack]);
        }
    }

    public void BeginExceptionBlock() => il.BeginExceptionBlock();

    public void BeginCatchBlock(Type type)
    {
        il.BeginCatchBlock(type);
        _told = -1;
        if (isTracking)
        {
            Stack.Clear();
            Stack.Add(Slot.Object);
            _isReachable = true;
        }
    }

    public void EndExceptionBlock()
    {
        il.EndExceptionBlock();
        _told = -1;
        Stack.Clear();
        _isReachable = true;
    }
}
