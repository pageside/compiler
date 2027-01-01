using System.Runtime.ExceptionServices;

namespace Pageside.Engine;

/// <summary>What is to be disposed of when a block ends, or when somebody asks a DisposableStack. The last that came is the first that goes.</summary>
public sealed class Disposer
{
    /// <param name="Run">Disposes of it. It is null for nothing, which await using waits for anyway.</param>
    private readonly record struct Resource(Func<object?>? Run, bool IsAsync);

    private readonly Stack<Resource> _resources = [];
    private Exception? _error;
    private bool _isWaitNeeded, _hasWaited;

    /// <summary>Adds the value of using, or of await using.</summary>
    public void Add(object? value, bool isAsync)
    {
        if (Runtime.IsNullish(value))
        {
            if (isAsync)
            {
                _resources.Push(new(null, true));
            }

            return;
        }

        if (value is not JsObject)
        {
            throw Runtime.TypeError($"{Runtime.Describe(value)} is not an object, so it can't be disposed of");
        }

        var method = isAsync ? Runtime.GetMethod(value, JsSymbol.AsyncDispose) : null;
        if (method is not null)
        {
            _resources.Push(new(() => Runtime.Call(method, value), true));
            return;
        }

        method = Runtime.GetMethod(value, JsSymbol.Dispose) ?? throw Runtime.TypeError($"{Runtime.Describe(value)} has no method for {(isAsync ? "Symbol.asyncDispose or " : "")}Symbol.dispose");
        // What a method that isn't async gives is nothing to wait for.
        _resources.Push(isAsync ? new(() => RunAndForget(method, value), true) : new(() => Runtime.Call(method, value), false));
    }

    public void Add(Func<object?> run, bool isAsync) => _resources.Push(new(run, isAsync));

    private static object? RunAndForget(object method, object value)
    {
        Runtime.Call(method, value);
        return null;
    }

    /// <summary>Gives everything to another one.</summary>
    internal Disposer Move()
    {
        var other = new Disposer();
        foreach (var resource in _resources.Reverse())
        {
            other._resources.Push(resource);
        }

        _resources.Clear();
        return other;
    }

    /// <summary>Remembers an error, together with the one from before if there is one.</summary>
    public void Fail(object error)
    {
        var exception = (Exception)Runtime.Kept((Exception)error);
        if (_error is null)
        {
            _error = exception;
            return;
        }

        var realm = Realm.Current;
        _error = new JsException(realm.Suppressed(Runtime.Caught(exception), Runtime.Caught(_error)));
    }

    /// <summary>Disposes of what there is until there is something to wait for, and gives that. It is null when nothing is left.</summary>
    public object? Next()
    {
        var realm = Realm.Current;
        while (_resources.TryPeek(out var resource))
        {
            if (!resource.IsAsync && _isWaitNeeded && !_hasWaited)
            {
                _isWaitNeeded = false;
                return Null.Value;
            }

            _resources.Pop();
            if (resource.Run is null)
            {
                _isWaitNeeded = true;
                continue;
            }

            var depth = realm.Depth;
            try
            {
                var result = resource.Run();
                if (resource.IsAsync)
                {
                    _hasWaited = true;
                    return result ?? Null.Value;
                }
            }
            catch (Exception e)
            {
                realm.Return(depth);
                Fail(e);
            }
        }

        if (_isWaitNeeded && !_hasWaited)
        {
            _hasWaited = true;
            return Null.Value;
        }

        return null;
    }

    /// <summary>Throws what has gone wrong, if something has.</summary>
    public void End()
    {
        if (_error is not null)
        {
            ExceptionDispatchInfo.Throw(_error);
        }
    }

    /// <summary>The same, for somebody that wants to know without it being thrown.</summary>
    internal bool HasFailed(out object? error)
    {
        error = _error is null ? null : Runtime.Caught(_error);
        return _error is not null;
    }

    /// <summary>Disposes of everything, when nothing is to be waited for.</summary>
    public void Dispose()
    {
        Next();
        End();
    }
}

/// <summary>A DisposableStack, or an AsyncDisposableStack.</summary>
internal sealed class JsDisposableStack(JsObject proto, bool isAsync) : JsObject(proto)
{
    public bool IsAsync => isAsync;

    public Disposer Resources { get; set; } = new();

    public bool IsDisposed { get; set; }
}

public static unsafe partial class Runtime
{
    public static Disposer NewDisposer() => new();
}

public sealed unsafe partial class Realm
{
    private readonly JsObject _suppressedErrorPrototype = new(null);

    /// <summary>Goes back to a function that was running, after an error in one that it called.</summary>
    internal void Return(int depth) => Spot = FirstSpot + depth;

    /// <summary>An error that came while there already was another one.</summary>
    internal JsObject Suppressed(object? error, object? suppressed)
    {
        var made = (JsObject)Runtime.Error(_suppressedErrorPrototype, "An error was suppressed during disposal").Value!;
        made.Add("error", error, P.Hidden);
        made.Add("suppressed", suppressed, P.Hidden);
        return made;
    }

    private void AddDisposal()
    {
        Method(IteratorPrototype, JsSymbol.Dispose, "[Symbol.dispose]", 0, (self, _) =>
        {
            if (Runtime.GetMethod(self, "return") is { } end)
            {
                Runtime.Call(end, self);
            }

            return null;
        });
        Method(AsyncIteratorPrototype, JsSymbol.AsyncDispose, "[Symbol.asyncDispose]", 0, (self, _) =>
        {
            var promise = new JsPromise(this);
            var depth = Depth;
            try
            {
                if (Runtime.GetMethod(self, "return") is not { } end)
                {
                    promise.Resolve(null);
                    return promise;
                }

                PromiseOf(Runtime.Call(end, self)).React(new Reaction((isRejected, value) =>
                {
                    if (isRejected)
                    {
                        promise.Reject(value);
                    }
                    else
                    {
                        promise.Resolve(null);
                    }
                }));
            }
            catch (Exception e)
            {
                promise.Reject(Caught(e, depth));
            }

            return promise;
        });
        foreach (var isAsync in (ReadOnlySpan<bool>)[false, true])
        {
            AddDisposableStack(isAsync);
        }
    }

    private void AddDisposableStack(bool isAsync)
    {
        var (name, p) = (isAsync ? "AsyncDisposableStack" : "DisposableStack", new JsObject(ObjectPrototype));
        Constructor(name, 0, p, null, (target, _) => new JsDisposableStack(PrototypeFor(target, p), isAsync), findsPrototype: true);
        JsDisposableStack Self(object? self) => self is JsDisposableStack stack && stack.IsAsync == isAsync ? stack
            : throw Runtime.TypeError($"Method {name}.prototype called on incompatible receiver {Runtime.Describe(self)}");
        JsDisposableStack Usable(object? self) => Self(self) is { IsDisposed: false } stack ? stack
            : throw Runtime.Error(ReferenceErrorPrototype, $"The {name} is already disposed");

        Method(p, "use", 1, (self, a) =>
        {
            Usable(self).Resources.Add(a[0], isAsync);
            return a[0];
        });
        Method(p, "adopt", 2, (self, a) =>
        {
            var (stack, value, function) = (Usable(self), a[0], CheckFunction(a[1]));
            stack.Resources.Add(() => Runtime.Call(function, null, value), isAsync);
            return value;
        });
        Method(p, "defer", 1, (self, a) =>
        {
            var (stack, function) = (Usable(self), CheckFunction(a[0]));
            stack.Resources.Add(() => Runtime.Call(function, null), isAsync);
            return null;
        });
        Method(p, "move", 0, (self, _) =>
        {
            var stack = Usable(self);
            stack.IsDisposed = true;
            return new JsDisposableStack(p, isAsync) { Resources = stack.Resources.Move() };
        });
        Getter(p, "disposed", (self, _) => Runtime.Box(Self(self).IsDisposed));
        var dispose = isAsync ? Function("disposeAsync", 0, (self, _) =>
        {
            var promise = new JsPromise(this);
            if (self is not JsDisposableStack { IsAsync: true } stack)
            {
                promise.Reject(Runtime.TypeError($"disposeAsync called on incompatible receiver {Runtime.Describe(self)}").Value);
                return promise;
            }

            if (stack.IsDisposed)
            {
                promise.Resolve(null);
                return promise;
            }

            stack.IsDisposed = true;
            DisposeAsync(stack.Resources, promise);
            return promise;
        }) : Function("dispose", 0, (self, _) =>
        {
            var stack = Self(self);
            if (!stack.IsDisposed)
            {
                stack.IsDisposed = true;
                stack.Resources.Dispose();
            }

            return null;
        });
        p.Define(dispose.Get("name")!, dispose, P.Hidden);
        p.Define(isAsync ? JsSymbol.AsyncDispose : JsSymbol.Dispose, dispose, P.Hidden);
        Tag(p, name);
    }

    private void DisposeAsync(Disposer resources, JsPromise promise)
    {
        while (resources.Next() is { } next)
        {
            var depth = Depth;
            try
            {
                PromiseOf(next).React(new Reaction((isRejected, value) =>
                {
                    if (isRejected)
                    {
                        resources.Fail(new JsException(value));
                    }

                    DisposeAsync(resources, promise);
                }));
                return;
            }
            catch (Exception e)
            {
                Return(depth);
                resources.Fail(e);
            }
        }

        if (resources.HasFailed(out var error))
        {
            promise.Reject(error);
        }
        else
        {
            promise.Resolve(null);
        }
    }
}
