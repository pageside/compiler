using System.Reflection;
using System.Reflection.Emit;
using Pageside.Compiler;

namespace Pageside.Engine;

// async functions and generators.
//
// Each await and yield puts away the variables in a Frame, and returns. Later the method is called again with the frame. It takes the variables back,
// and jumps to where it was. In .NET nothing can jump into a try, so there the code jumps to the start of it, and on from there.
internal sealed partial class Emitter
{
    private static readonly FieldInfo s_starting = typeof(Realm).GetField(nameof(Realm.Starting))!;
    private static readonly FieldInfo s_state = typeof(Frame).GetField(nameof(Frame.State))!;
    private static readonly FieldInfo s_kind = typeof(Frame).GetField(nameof(Frame.Kind))!;
    private static readonly FieldInfo s_mode = typeof(Frame).GetField(nameof(Frame.Mode))!;
    private static readonly FieldInfo s_sent = typeof(Frame).GetField(nameof(Frame.Sent))!;
    private static readonly FieldInfo s_this = typeof(Frame).GetField(nameof(Frame.This))!;
    private static readonly FieldInfo s_values = typeof(Frame).GetField(nameof(Frame.Values))!;
    private static readonly FieldInfo s_numbers = typeof(Frame).GetField(nameof(Frame.Numbers))!;
    private static readonly MethodInfo s_ask = typeof(AsyncSteps).GetMethod(nameof(AsyncSteps.Ask))!;
    private static readonly MethodInfo s_receive = typeof(AsyncSteps).GetMethod(nameof(AsyncSteps.Receive))!;
    private static readonly MethodInfo s_askToClose = typeof(AsyncSteps).GetMethod(nameof(AsyncSteps.AskToClose))!;
    private static readonly MethodInfo s_delegateAsk = typeof(Delegated).GetMethod(nameof(Delegated.Ask))!;
    private static readonly MethodInfo s_delegateReceive = typeof(Delegated).GetMethod(nameof(Delegated.Receive))!;
    private static readonly FieldInfo s_delegateValue = typeof(Delegated).GetField(nameof(Delegated.Value))!;

    /// <summary>The function, or a try in it, with the places in it where the code can go on.</summary>
    private sealed class Region
    {
        public Label Before, Start, Dispatch;
        public int First;
        public List<Label> Resumes { get; } = [];
    }

    private readonly Stack<Region> _regions = [];
    private LocalBuilder _frame = null!, _state = null!, _given = null!;
    private Label _suspend, _resume;
    private int _states;

    private bool IsAsyncGenerator => _function is { IsWaiting: true, Node.Flags: var flags } && (flags & (F.Async | F.Generator)) == (F.Async | F.Generator);

    private void BeginWaiting()
    {
        (_frame, _state, _given) = (_il.DeclareLocal(typeof(Frame), isKept: false), _il.DeclareLocal(I, isKept: false), _il.DeclareLocal(O, isKept: false));
        (_suspend, _resume, _states) = (_il.DefineLabel(), _il.DefineLabel(), 0);
        _regions.Clear();
        _regions.Push(new());
        var isStarted = _il.DefineLabel();
        _il.Emit(OpCodes.Ldarg_S, (byte)2);
        LoadInt(Frame.IsResumed);
        _il.Emit(OpCodes.Beq, _resume);
        _il.Emit(OpCodes.Ldarg_S, (byte)2);
        LoadInt(0);
        _il.Emit(OpCodes.Blt, isStarted);

        // The first call only makes a promise or an iterator, which then calls this again.
        EmitLeave();
        LoadSelf();
        _il.Emit(OpCodes.Ldarg_1);
        LoadArguments();
        Do(nameof(Runtime.Start));
        _il.Emit(OpCodes.Ret);
        _il.MarkLabel(isStarted);
        LoadInt(Frame.IsStarted);
        _il.Emit(OpCodes.Ldarg_S, (byte)2);
        _il.Emit(OpCodes.Sub);
        _il.Emit(OpCodes.Starg_S, (byte)2);
        LoadRealm();
        _il.Emit(OpCodes.Ldfld, s_starting);
        Store(_frame);
    }

    private void EndWaiting()
    {
        var objects = _il.Locals.FindAll(l => !l.LocalType.IsValueType);
        var numbers = _il.Locals.FindAll(l => l.LocalType.IsValueType);
        var (values, more) = (_il.DeclareLocal(typeof(object[]), isKept: false), _il.DeclareLocal(typeof(double[]), isKept: false));
        _il.MarkLabel(_suspend);
        Load(_frame);
        _il.Emit(OpCodes.Ldarg_1);
        _il.Emit(OpCodes.Stfld, s_this);
        Load(_frame);
        LoadInt(objects.Count);
        LoadInt(numbers.Count);
        Do(nameof(Runtime.Reserve));
        LoadStored();
        for (var i = 0; i < objects.Count; i++)
        {
            Load(values);
            LoadInt(i);
            Load(objects[i]);
            _il.Emit(OpCodes.Stelem_Ref);
        }

        for (var i = 0; i < numbers.Count; i++)
        {
            Load(more);
            LoadInt(i);
            Load(numbers[i]);
            _il.Emit(OpCodes.Conv_R8);
            _il.Emit(OpCodes.Stelem_R8);
        }

        Load(_given);
        EmitRet();
        _il.MarkLabel(_resume);
        _il.Emit(OpCodes.Ldarg_S, (byte)3);
        Store(_frame);
        Load(_frame);
        _il.Emit(OpCodes.Ldfld, s_state);
        Store(_state);
        Load(_frame);
        LoadInt(0);
        _il.Emit(OpCodes.Stfld, s_state);
        LoadStored();
        for (var i = 0; i < objects.Count; i++)
        {
            Load(values);
            LoadInt(i);
            _il.Emit(OpCodes.Ldelem_Ref);
            Store(objects[i]);
        }

        for (var i = 0; i < numbers.Count; i++)
        {
            Load(more);
            LoadInt(i);
            _il.Emit(OpCodes.Ldelem_R8);
            if (numbers[i].LocalType != D)
            {
                _il.Emit(numbers[i].LocalType == L ? OpCodes.Conv_I8 : OpCodes.Conv_I4);
            }

            Store(numbers[i]);
        }

        EmitDispatch(_regions.Pop());
        LoadUndefined();
        EmitRet();

        void LoadStored()
        {
            Load(_frame);
            _il.Emit(OpCodes.Ldfld, s_values);
            Store(values);
            Load(_frame);
            _il.Emit(OpCodes.Ldfld, s_numbers);
            Store(more);
        }
    }

    private void EmitDispatch(Region region)
    {
        if (region.Resumes.Count > 0)
        {
            Load(_state);
            LoadInt(region.First);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Switch, [.. region.Resumes]);
        }
    }

    private void AddResume(int state, Label label)
    {
        var region = _regions.Peek();
        region.First = region.Resumes.Count == 0 ? state : region.First;
        region.Resumes.Add(label);
    }

    private void BeginTry()
    {
        if (!_function.IsWaiting)
        {
            _il.BeginExceptionBlock();
            _tries++;
            return;
        }

        var region = new Region { Before = _il.DefineLabel(), Start = _il.DefineLabel(), Dispatch = _il.DefineLabel() };
        _il.MarkLabel(region.Before);
        _il.BeginExceptionBlock();
        _tries++;
        _regions.Push(region);
        _il.Emit(OpCodes.Br, region.Dispatch);
        _il.MarkLabel(region.Start);
    }

    private void EndTry()
    {
        _tries--;
        if (!_function.IsWaiting)
        {
            return;
        }

        var region = _regions.Pop();
        _il.MarkLabel(region.Dispatch);
        EmitDispatch(region);
        _il.Emit(OpCodes.Br, region.Start);
        for (var i = 0; i < region.Resumes.Count; i++)
        {
            AddResume(region.First + i, region.Before);
        }
    }

    /// <summary>Puts what is on the stack in variables.</summary>
    private List<LocalBuilder> PutAway()
    {
        var kept = new List<LocalBuilder>();
        while (_il.Stack.Count > 0)
        {
            var local = Take(_il.Stack[^1] switch
            {
                Code.Slot.Object => O,
                Code.Slot.Double => D,
                Code.Slot.Int => I,
                Code.Slot.Long => L,
                _ => throw new InvalidOperationException("An address can't be kept."),
            });
            Store(local);
            kept.Add(local);
        }

        return kept;
    }

    private void TakeBack(List<LocalBuilder> kept)
    {
        for (var i = kept.Count - 1; i >= 0; i--)
        {
            Load(kept[i]);
            Give(kept[i]);
        }
    }

    /// <summary>Returns what is in _given, and goes on here later. Nothing is on the stack.</summary>
    private void EmitWait(WaitKind kind)
    {
        var state = ++_states;
        var resume = _il.DefineLabel();
        Load(_frame);
        LoadInt(state);
        _il.Emit(OpCodes.Stfld, s_state);
        Load(_frame);
        LoadInt((int)kind);
        _il.Emit(OpCodes.Stfld, s_kind);
        _il.Emit(_tries == 0 ? OpCodes.Br : OpCodes.Leave, _suspend);
        _il.MarkLabel(resume);
        AddResume(state, resume);
        LoadInt(0);
        Store(_state);
    }

    /// <summary>Gives what the function was sent when it was called again, after what was on the stack before.</summary>
    private void EmitSent(List<LocalBuilder> kept)
    {
        Load(_frame);
        Do(nameof(Runtime.Sent));
        if (kept.Count > 0)
        {
            var value = Take();
            Store(value);
            TakeBack(kept);
            Load(value);
            Give(value);
        }
    }

    /// <summary>Waits for the promise on the stack, and gives its value.</summary>
    private void EmitAwait()
    {
        Store(_given);
        var kept = PutAway();
        EmitWait(WaitKind.Await);
        EmitSent(kept);
    }

    private void EmitYield(Node node)
    {
        if (node.A is null)
        {
            LoadUndefined();
        }
        else
        {
            EmitAny(node.A);
        }

        if (node.Is(F.Generator))
        {
            EmitDelegate();
            return;
        }

        if (IsAsyncGenerator)
        {
            EmitAwait();
        }

        Store(_given);
        var kept = PutAway();
        EmitWait(WaitKind.Yield);
        var goOn = _il.DefineLabel();
        Load(_frame);
        _il.Emit(OpCodes.Ldfld, s_mode);
        LoadInt((int)SendMode.Return);
        _il.Emit(OpCodes.Bne_Un, goOn);
        Load(_frame);
        _il.Emit(OpCodes.Ldfld, s_sent);
        if (IsAsyncGenerator)
        {
            EmitAwait();
        }

        EmitReturnOfTop();
        _il.MarkLabel(goOn);
        EmitSent(kept);
    }

    private void EmitReturnOfTop()
    {
        _result ??= _il.DeclareLocal(O);
        Store(_result);
        EmitExit(null, false);
    }

    // yield* sends everything on to another iterator.
    private void EmitDelegate()
    {
        var (other, kind) = (Take(typeof(Delegated)), Take(I));
        LoadInt(IsAsyncGenerator ? 1 : 0);
        Do(nameof(Runtime.Delegate));
        Store(other);
        var kept = PutAway();
        Load(_frame);
        Do(nameof(Runtime.SendNothing));
        var (again, isDone, isReturned) = (_il.DefineLabel(), _il.DefineLabel(), _il.DefineLabel());
        _il.MarkLabel(again);
        Load(other);
        Load(_frame);
        _il.Emit(OpCodes.Callvirt, s_delegateAsk);
        if (IsAsyncGenerator)
        {
            EmitAwait();
        }

        var result = Take();
        Store(result);
        Load(other);
        Load(result);
        _il.Emit(OpCodes.Callvirt, s_delegateReceive);
        Store(kind);
        Give(result);
        Load(kind);
        _il.Emit(OpCodes.Brfalse, isDone);
        Load(kind);
        LoadInt((int)SendMode.Return);
        _il.Emit(OpCodes.Beq, isReturned);
        LoadValue();
        Store(_given);
        EmitWait(IsAsyncGenerator ? WaitKind.Yield : WaitKind.YieldResult);
        _il.Emit(OpCodes.Br, again);
        _il.MarkLabel(isReturned);
        LoadValue();
        EmitReturnOfTop();
        _il.MarkLabel(isDone);
        TakeBack(kept);
        LoadValue();
        Give(other);
        Give(kind);

        void LoadValue()
        {
            Load(other);
            _il.Emit(OpCodes.Ldfld, s_delegateValue);
        }
    }

    private void EmitClose(LocalBuilder steps, bool isAwaiting)
    {
        Load(steps);
        if (!isAwaiting)
        {
            _il.Emit(OpCodes.Callvirt, s_close);
            return;
        }

        _il.Emit(OpCodes.Callvirt, s_askToClose);
        EmitAwaitClosed();
    }

    private void EmitAwaitClosed()
    {
        var (answer, end) = (Take(), _il.DefineLabel());
        Store(answer);
        Load(answer);
        _il.Emit(OpCodes.Brfalse, end);
        Load(answer);
        Give(answer);
        EmitAwait();
        Do(nameof(Runtime.CheckClosed));
        _il.MarkLabel(end);
    }

    // What goes wrong when it is told doesn't matter, because something already has gone wrong.
    private void EmitCloseAfterError(LocalBuilder steps, bool isAwaiting)
    {
        if (!isAwaiting)
        {
            Load(steps);
            _il.Emit(OpCodes.Callvirt, s_closeQuietly);
            return;
        }

        var end = _il.DefineLabel();
        EmitGuarded(
            () =>
            {
                Load(steps);
                _il.Emit(OpCodes.Callvirt, s_askToClose);
                EmitAwaitClosed();
            },
            end,
            () =>
            {
                Do(nameof(Runtime.Kept));
                _il.Emit(OpCodes.Pop);
            });
        _il.MarkLabel(end);
    }
}
