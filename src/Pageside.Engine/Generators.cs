namespace Pageside.Engine;

/// <summary>Why a function stopped before its end.</summary>
public enum WaitKind
{
    Await,
    Yield,

    /// <summary>A value from yield*, which already is an object with value and done.</summary>
    YieldResult,
}

/// <summary>What a function is told when it goes on.</summary>
public enum SendMode { Next, Throw, Return }

/// <summary>What an async function or a generator needs to go on from where it stopped. The code that is made from scripts uses the fields.</summary>
public unsafe class Frame(JsFunction function)
{
    /// <summary>Given as the number of arguments when the function goes on, with the frame as the first argument.</summary>
    public const int IsResumed = -1;

    /// <summary>The number of arguments is this minus the real number when the function starts.</summary>
    public const int IsStarted = -2;

    /// <summary>Where to go on. It is 0 when the function has come to its end.</summary>
    public int State;
    public WaitKind Kind;
    public SendMode Mode;
    public object? Sent, This;
    public object?[] Values = [];
    public double[] Numbers = [];

    internal Realm Realm => function.Realm;

    internal object? Start(object? self, Args arguments)
    {
        Realm.Starting = this;
        return function.Code(function, self, IsStarted - arguments.Count, arguments.A, arguments.B, arguments.C, arguments.More);
    }

    internal object? Continue(SendMode mode, object? value)
    {
        (Mode, Sent) = (mode, value);
        return function.Code(function, This, IsResumed, this, null, null, null);
    }

    /// <summary>Lets go of the variables, when the function never will go on.</summary>
    internal void Clear() => (State, Values, Numbers, This, Sent) = (0, [], [], null, null);
}

/// <summary>An async function that is running.</summary>
internal sealed class AsyncFrame(JsFunction function) : Frame(function), IReaction
{
    private readonly JsPromise _promise = new(function.Realm);

    public JsPromise Run(object? self, Args arguments)
    {
        object? result;
        var depth = Realm.Depth;
        try
        {
            result = Start(self, arguments);
        }
        catch (Exception e)
        {
            _promise.Reject(Realm.Caught(e, depth));
            return _promise;
        }

        Receive(result);
        return _promise;
    }

    public void Run(bool isRejected, object? value) => Go(isRejected ? SendMode.Throw : SendMode.Next, value);

    private void Go(SendMode mode, object? value)
    {
        object? result;
        var depth = Realm.Depth;
        try
        {
            result = Continue(mode, value);
        }
        catch (Exception e)
        {
            _promise.Reject(Realm.Caught(e, depth));
            Clear();
            return;
        }

        Receive(result);
    }

    private void Receive(object? result)
    {
        if (State == 0)
        {
            Clear();
            _promise.Resolve(result);
            return;
        }

        JsPromise promise;
        var depth = Realm.Depth;
        try
        {
            promise = Realm.PromiseOf(result);
        }
        catch (Exception e)
        {
            Go(SendMode.Throw, Realm.Caught(e, depth));
            return;
        }

        promise.React(this);
    }
}

/// <summary>What a generator function gives.</summary>
public sealed class JsGenerator(JsObject proto, Frame frame) : JsObject(proto)
{
    private bool _isStarted, _isRunning, _isDone;

    public override string Class => "Generator";

    /// <summary>Whether nobody has given it a next of its own.</summary>
    internal bool IsUntouched => Shape.Count == 0;

    /// <summary>Lets the function go on to the next yield, and tells if it came to its end instead.</summary>
    internal bool Send(SendMode mode, object? sent, out object? value)
    {
        var isDone = Send(mode, sent, out value, out var isResult);
        value = isResult ? ((JsObject)value!).Get("value") : value;
        return isDone;
    }

    private bool Send(SendMode mode, object? sent, out object? value, out bool isResult)
    {
        if (_isRunning)
        {
            throw Runtime.TypeError("Generator is already running");
        }

        isResult = false;
        _isDone |= !_isStarted && mode != SendMode.Next;
        if (_isDone)
        {
            frame.Clear();
            value = mode switch { SendMode.Throw => throw new JsException(sent), SendMode.Return => sent, _ => null };
            return true;
        }

        (_isStarted, _isRunning, _isDone) = (true, true, true);
        try
        {
            value = frame.Continue(mode, sent);
            _isDone = frame.State == 0;
        }
        finally
        {
            _isRunning = false;
            if (_isDone)
            {
                frame.Clear();
            }
        }

        isResult = !_isDone && frame.Kind == WaitKind.YieldResult;
        return _isDone;
    }

    internal object? SendForResult(Realm realm, SendMode mode, object? sent)
    {
        var isDone = Send(mode, sent, out var value, out var isResult);
        return isResult ? value : realm.Result(value, isDone);
    }
}

/// <summary>What an async generator function gives. It can be asked for more before it has answered, so there is a queue.</summary>
internal sealed class JsAsyncGenerator(JsObject proto, Frame frame) : JsObject(proto), IReaction
{
    private enum Status { NotStarted, Waiting, Running, Returning, Done }

    private readonly Queue<(SendMode Mode, object? Value, JsPromise Promise)> _queue = [];
    private Status _status;

    public override string Class => "AsyncGenerator";

    public JsPromise Send(SendMode mode, object? value)
    {
        var promise = new JsPromise(frame.Realm);
        if (_status == Status.NotStarted && mode != SendMode.Next)
        {
            _status = Status.Done;
            frame.Clear();
        }

        if (_status == Status.Done && mode != SendMode.Return)
        {
            Answer(promise, mode, value);
            return promise;
        }

        _queue.Enqueue((mode, value, promise));
        if (_status is Status.NotStarted or Status.Waiting)
        {
            Go(mode, value);
        }
        else if (_status == Status.Done)
        {
            AnswerAll();
        }

        return promise;
    }

    // The answer to somebody that asks when there is nothing left.
    private void Answer(JsPromise promise, SendMode mode, object? value)
    {
        if (mode == SendMode.Throw)
        {
            promise.Reject(value);
        }
        else
        {
            promise.Resolve(frame.Realm.Result(null, true));
        }
    }

    public void Run(bool isRejected, object? value)
    {
        if (_status == Status.Returning)
        {
            AnswerReturn(isRejected, value);
        }
        else
        {
            Go(isRejected ? SendMode.Throw : SendMode.Next, value);
        }
    }

    private void Go(SendMode mode, object? value)
    {
        var depth = frame.Realm.Depth;
        while (true)
        {
            _status = Status.Running;
            object? result;
            try
            {
                result = frame.Continue(mode, value);
            }
            catch (Exception e)
            {
                var error = frame.Realm.Caught(e, depth);
                frame.Clear();
                _queue.Dequeue().Promise.Reject(error);
                AnswerAll();
                return;
            }

            if (frame.State == 0)
            {
                frame.Clear();
                _queue.Dequeue().Promise.Resolve(frame.Realm.Result(result, true));
                AnswerAll();
                return;
            }

            if (frame.Kind == WaitKind.Await)
            {
                try
                {
                    frame.Realm.PromiseOf(result).React(this);
                    return;
                }
                catch (Exception e)
                {
                    (mode, value) = (SendMode.Throw, frame.Realm.Caught(e, depth));
                    continue;
                }
            }

            _status = Status.Waiting;
            _queue.Dequeue().Promise.Resolve(frame.Realm.Result(result, false));
            if (!_queue.TryPeek(out var next))
            {
                return;
            }

            (mode, value) = (next.Mode, next.Value);
        }
    }

    // What is left in the queue when the function has come to its end.
    private void AnswerAll()
    {
        var depth = frame.Realm.Depth;
        while (_queue.TryPeek(out var next))
        {
            if (next.Mode != SendMode.Return)
            {
                _queue.Dequeue();
                Answer(next.Promise, next.Mode, next.Value);
                continue;
            }

            _status = Status.Returning;
            try
            {
                frame.Realm.PromiseOf(next.Value).React(this);
                return;
            }
            catch (Exception e)
            {
                _queue.Dequeue().Promise.Reject(frame.Realm.Caught(e, depth));
            }
        }

        _status = Status.Done;
    }

    private void AnswerReturn(bool isRejected, object? value)
    {
        var promise = _queue.Dequeue().Promise;
        if (isRejected)
        {
            promise.Reject(value);
        }
        else
        {
            promise.Resolve(frame.Realm.Result(value, true));
        }

        AnswerAll();
    }
}

/// <summary>The iterator that yield* sends everything on to.</summary>
public sealed class Delegated(JsObject iterator, bool isAsync)
{
    private readonly object? _next = iterator.Get("next");
    private SendMode _mode;
    private bool _isMissing;

    public object? Value;

    public object? Ask(Frame frame)
    {
        (_mode, _isMissing) = (frame.Mode, false);
        if (_mode == SendMode.Next)
        {
            return Runtime.Call(_next, iterator, frame.Sent);
        }

        var method = iterator.Get(_mode == SendMode.Throw ? "throw" : "return");
        if (!Runtime.IsNullish(method))
        {
            return Runtime.Call(method, iterator, frame.Sent);
        }

        _isMissing = true;
        if (_mode == SendMode.Return)
        {
            return frame.Sent;
        }

        // It can't be told about the error, but it can be told that it is over.
        var end = iterator.Get("return");
        return Runtime.IsNullish(end) ? iterator : Runtime.Call(end, iterator);
    }

    /// <summary>Is given the answer, and gives 0 when it is over, 1 when there is a value to yield, and 2 when the function is to return.</summary>
    public int Receive(object? answer)
    {
        if (_isMissing && _mode == SendMode.Return)
        {
            Value = answer;
            return (int)SendMode.Return;
        }

        if (answer is not JsObject result)
        {
            throw Runtime.TypeError($"Iterator result {Runtime.Describe(answer)} is not an object");
        }

        if (_isMissing)
        {
            throw Runtime.TypeError("The iterator does not provide a 'throw' method");
        }

        if (Runtime.Truthy(result.Get("done")))
        {
            Value = result.Get("value");
            return _mode == SendMode.Return ? (int)SendMode.Return : 0;
        }

        Value = isAsync ? result.Get("value") : result;
        return 1;
    }
}

public static unsafe partial class Runtime
{
    /// <summary>What calling an async function or a generator does.</summary>
    public static object? Start(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more)
    {
        var arguments = new Args(count, a, b, c, more);
        var isAsync = (self.Info.Flags & FunctionFlags.Async) != 0;
        if ((self.Info.Flags & FunctionFlags.Generator) == 0)
        {
            return new AsyncFrame(self).Run(@this, arguments);
        }

        var frame = new Frame(self);
        JsObject generator = isAsync ? new JsAsyncGenerator(self.Realm.AsyncGeneratorPrototype, frame) : new JsGenerator(self.Realm.GeneratorPrototype, frame);
        frame.Start(@this, arguments);
        // Default values of parameters have run now, and they can change the prototype.
        if (self.Get("prototype") is JsObject prototype)
        {
            generator.Proto = prototype;
        }

        return generator;
    }

    /// <summary>Makes room for the variables.</summary>
    public static void Reserve(Frame frame, int values, int numbers)
    {
        if (frame.Values.Length != values)
        {
            frame.Values = new object?[values];
        }

        if (frame.Numbers.Length != numbers)
        {
            frame.Numbers = new double[numbers];
        }
    }

    public static object? Sent(Frame frame)
    {
        var sent = frame.Sent;
        frame.Sent = null;
        return frame.Mode == SendMode.Throw ? throw new JsException(sent) : sent;
    }

    public static void SendNothing(Frame frame) => (frame.Mode, frame.Sent) = (SendMode.Next, null);

    private static JsObject IteratorOf(object? values, JsSymbol symbol)
    {
        var method = IsNullish(values) ? null : Get(values, symbol);
        if (IsNullish(method))
        {
            return symbol == JsSymbol.AsyncIterator ? Realm.Current.AsyncOf(IteratorOf(values, JsSymbol.Iterator)) : throw TypeError($"{Describe(values)} is not iterable");
        }

        return Call(method, values) as JsObject ?? throw TypeError($"Result of the {symbol.Description} method is not an object");
    }

    public static AsyncSteps IterateAsync(object? values) => new(IteratorOf(values, JsSymbol.AsyncIterator));

    public static Delegated Delegate(object? values, bool isAsync) => new(IteratorOf(values, isAsync ? JsSymbol.AsyncIterator : JsSymbol.Iterator), isAsync);

    internal static void CloseIterator(JsObject iterator)
    {
        var end = iterator.Get("return");
        if (!IsNullish(end))
        {
            CheckClosed(Call(end, iterator));
        }
    }

    /// <summary>The same, when something else already has gone wrong.</summary>
    internal static void CloseQuietly(JsObject iterator)
    {
        try
        {
            CloseIterator(iterator);
        }
        catch (Exception e)
        {
            Kept(e);
        }
    }

    public static void CheckClosed(object? answer)
    {
        if (answer is not JsObject)
        {
            throw TypeError($"{Describe(answer)} is not an object");
        }
    }
}

public sealed partial class Realm
{
    /// <summary>What an iterator gives.</summary>
    internal JsObject Result(object? value, bool isDone) => Runtime.NewObject(this, [value, Runtime.Box(isDone)], ref s_result, "value\0done");

    private static Shape? s_result;

    private void AddGenerators()
    {
        var names = new[] { "next", "throw", "return" };
        Tag(GeneratorPrototype, "Generator");
        Tag(AsyncGeneratorPrototype, "AsyncGenerator");
        foreach (var mode in (ReadOnlySpan<SendMode>)[SendMode.Next, SendMode.Return, SendMode.Throw])
        {
            Method(GeneratorPrototype, names[(int)mode], 1, (self, a) =>
                (self as JsGenerator ?? throw Runtime.TypeError($"{names[(int)mode]} method called on incompatible receiver {Runtime.Describe(self)}")).SendForResult(this, mode, a[0]));
            Method(AsyncGeneratorPrototype, names[(int)mode], 1, (self, a) =>
            {
                if (self is JsAsyncGenerator generator)
                {
                    return generator.Send(mode, a[0]);
                }

                var promise = new JsPromise(this);
                promise.Reject(Runtime.TypeError($"{names[(int)mode]} method called on incompatible receiver {Runtime.Describe(self)}").Value);
                return promise;
            });
        }

        Method(AsyncIteratorPrototype, JsSymbol.AsyncIterator, "[Symbol.asyncIterator]", 0, (self, _) => self);

        // These can't be reached by name, only from a function: Object.getPrototypeOf(function* () {}).constructor.
        foreach (var (name, start, prototype, instances) in (ReadOnlySpan<(string, string, JsObject, JsObject?)>)
        [
            ("GeneratorFunction", "function*", GeneratorFunctionPrototype, GeneratorPrototype),
            ("AsyncGeneratorFunction", "async function*", AsyncGeneratorFunctionPrototype, AsyncGeneratorPrototype), ("AsyncFunction", "async function", AsyncFunctionPrototype, null),
        ])
        {
            var type = new NativeFunction(this, name, 1, (_, a) => MakeFunction(start, a), (_, a) => MakeFunction(start, a))
            {
                Proto = Global.Get("Function") as JsObject,
            };
            type.SetPrototype(prototype, P.None);
            prototype.Define("constructor", type, P.Configurable);
            Tag(prototype, name);
            if (instances is not null)
            {
                prototype.Define("prototype", instances, P.Configurable);
                instances.Define("constructor", prototype, P.Configurable);
            }
        }
    }

    private static void Tag(JsObject target, string name) => target.Define(JsSymbol.ToStringTag, name, P.Configurable);

    internal JsObject PrototypeOf(FunctionFlags flags) => (flags & (FunctionFlags.Async | FunctionFlags.Generator)) switch
    {
        FunctionFlags.None => FunctionPrototype,
        FunctionFlags.Async => AsyncFunctionPrototype,
        FunctionFlags.Generator => GeneratorFunctionPrototype,
        _ => AsyncGeneratorFunctionPrototype,
    };

    /// <summary>An iterator over promises, or what else there is, for something that wants to wait for each one.</summary>
    internal JsObject AsyncOf(JsObject iterator)
    {
        var made = new JsObject(AsyncIteratorPrototype);
        var next = iterator.Get("next");
        made.Define("next", Function("next", 1, (_, a) => Answer(() => Runtime.Call(next, iterator, a[0]), isClosing: true)));
        made.Define("return", Function("return", 1, (_, a) => Answer(
            () => iterator.Get("return") is var end && Runtime.IsNullish(end) ? Result(a[0], true) : Runtime.Call(end, iterator, a[0]), isClosing: false)));
        made.Define("throw", Function("throw", 1, (_, a) => Answer(
            () =>
            {
                var method = iterator.Get("throw");
                if (!Runtime.IsNullish(method))
                {
                    return Runtime.Call(method, iterator, a[0]);
                }

                Runtime.CloseIterator(iterator);
                throw Runtime.TypeError("The iterator does not provide a 'throw' method");
            },
            isClosing: true)));
        return made;

        JsPromise Answer(Func<object?> ask, bool isClosing)
        {
            var promise = new JsPromise(this);
            var depth = Depth;
            try
            {
                var result = ask() as JsObject ?? throw Runtime.TypeError("Iterator result is not an object");
                var isDone = Runtime.Truthy(result.Get("done"));
                var value = result.Get("value");
                JsPromise inner;
                try
                {
                    inner = PromiseOf(value);
                }
                catch (Exception) when (!isDone && isClosing)
                {
                    Runtime.CloseQuietly(iterator);
                    throw;
                }

                inner.React(new Reaction((isRejected, settled) =>
                {
                    if (!isRejected)
                    {
                        promise.Resolve(Result(settled, isDone));
                        return;
                    }

                    if (!isDone && isClosing)
                    {
                        Runtime.CloseQuietly(iterator);
                    }

                    promise.Reject(settled);
                }));
            }
            catch (Exception e)
            {
                promise.Reject(Caught(e, depth));
            }

            return promise;
        }
    }
}
