namespace Pageside.Engine;

/// <summary>Something that waits for a promise.</summary>
internal interface IReaction
{
    void Run(bool isRejected, object? value);
}

internal sealed class Reaction(Action<bool, object?> action) : IReaction
{
    public void Run(bool isRejected, object? value) => action(isRejected, value);
}

public sealed class JsPromise(Realm realm) : JsObject(realm.PromisePrototype)
{
    private readonly List<IReaction> _waiting = [];

    public override string Class => "Promise";

    public bool IsSettled { get; private set; }

    public bool IsRejected { get; private set; }

    /// <summary>What it became, or why it didn't become anything.</summary>
    public object? Value { get; private set; }

    /// <summary>Gives it a value, or lets it wait for another promise.</summary>
    internal void Resolve(object? value)
    {
        if (ReferenceEquals(value, this))
        {
            Reject(Runtime.TypeError("Chaining cycle detected for promise #<Promise>").Value);
            return;
        }

        object? then;
        var depth = realm.Depth;
        try
        {
            then = value is JsObject o ? o.Get("then") : null;
        }
        catch (Exception e)
        {
            Reject(realm.Caught(e, depth));
            return;
        }

        if (!Runtime.TypeIs(then, "function"))
        {
            Settle(value, isRejected: false);
            return;
        }

        realm.Jobs.Enqueue(() =>
        {
            if (value is JsPromise other && ReferenceEquals(then, realm.PromiseThen) && realm.HasUsualType(other))
            {
                other.React(new Reaction((isRejected, settled) =>
                {
                    if (isRejected)
                    {
                        Reject(settled);
                    }
                    else
                    {
                        Resolve(settled);
                    }
                }));
                return;
            }

            var (resolve, reject) = Functions();
            try
            {
                Runtime.Call(then, value, resolve, reject);
            }
            catch (Exception e)
            {
                Runtime.Call(reject, null, Runtime.Caught(e));
            }
        });
    }

    internal void Reject(object? reason) => Settle(reason, isRejected: true);

    /// <summary>What the function in new Promise is given. Only the first call to one of them does something.</summary>
    internal (NativeFunction Resolve, NativeFunction Reject) Functions()
    {
        var isCalled = false;
        NativeFunction Make(Action<object?> action) => new(realm, "", 1, (_, a) =>
        {
            if (!isCalled)
            {
                isCalled = true;
                action(a[0]);
            }

            return null;
        });
        return (Make(Resolve), Make(Reject));
    }

    /// <summary>Gives it its value. Unlike <see cref="Resolve"/>, that can be another promise.</summary>
    internal void Settle(object? value, bool isRejected)
    {
        (IsSettled, IsRejected, Value) = (true, isRejected, value);
        _waiting.ForEach(Enqueue);
        _waiting.Clear();
    }

    private void Enqueue(IReaction reaction) => realm.Jobs.Enqueue(() => reaction.Run(IsRejected, Value));

    internal void React(IReaction reaction)
    {
        if (IsSettled)
        {
            Enqueue(reaction);
        }
        else
        {
            _waiting.Add(reaction);
        }
    }
}

/// <summary>A promise and how it is settled, for Promise itself or for a class of somebody else that works in the same way.</summary>
internal sealed class Capability
{
    private readonly JsPromise? _own;
    private object? _resolve, _reject;

    public Capability(Realm realm, object? type)
    {
        if (ReferenceEquals(type, realm.PromiseType))
        {
            Promise = _own = new(realm);
            return;
        }

        if (!Runtime.IsConstructor(type))
        {
            throw Runtime.TypeError($"{Runtime.Describe(type)} is not a constructor");
        }

        Promise = Runtime.Construct(type, null, [new NativeFunction(realm, "", 2, (_, a) =>
        {
            if (_resolve is not null || _reject is not null)
            {
                throw Runtime.TypeError("Promise executor has already been invoked with non-undefined arguments");
            }

            (_resolve, _reject) = (a[0], a[1]);
            return null;
        })]);
        if (!Runtime.TypeIs(_resolve, "function") || !Runtime.TypeIs(_reject, "function"))
        {
            throw Runtime.TypeError("Promise resolve or reject function is not callable");
        }
    }

    public JsObject Promise { get; }

    public void Resolve(object? value)
    {
        if (_own is not null && _resolve is null)
        {
            _own.Resolve(value);
        }
        else
        {
            Runtime.Call(_resolve, null, value);
        }
    }

    public void Reject(object? reason)
    {
        if (_own is not null && _reject is null)
        {
            _own.Reject(reason);
        }
        else
        {
            Runtime.Call(_reject, null, reason);
        }
    }

    /// <summary>The same as functions, for somebody that wants to have them.</summary>
    public (object? Resolve, object? Reject) Functions()
    {
        if (_own is not null && _resolve is null)
        {
            (_resolve, _reject) = _own.Functions();
        }

        return (_resolve, _reject);
    }
}

public sealed partial class Realm
{
    internal JsFunction PromiseType { get; private set; } = null!;

    internal object? PromiseThen { get; private set; }

    /// <summary>Whether nobody has given the promise, or all promises, another constructor.</summary>
    internal bool HasUsualType(JsPromise promise) => ReferenceEquals(promise.Get("constructor"), PromiseType);

    /// <summary>The value itself if it is a promise, or else a promise of it.</summary>
    internal JsPromise PromiseOf(object? value)
    {
        if (value is JsPromise promise && HasUsualType(promise))
        {
            return promise;
        }

        var made = new JsPromise(this);
        made.Resolve(value);
        return made;
    }

    private JsObject PromiseOf(object? type, object? value)
    {
        if (value is JsPromise promise && ReferenceEquals(promise.Get("constructor"), type))
        {
            return promise;
        }

        var capability = new Capability(this, type);
        capability.Resolve(value);
        return capability.Promise;
    }

    /// <summary>The type of a new object that is made from another one.</summary>
    internal object? SpeciesOf(JsObject o, JsFunction usual)
    {
        var type = o.Get("constructor");
        if (type is null)
        {
            return usual;
        }

        if (type is not JsObject constructor)
        {
            throw Runtime.TypeError("The constructor property is not an object");
        }

        var species = constructor.Get(JsSymbol.Species);
        return Runtime.IsNullish(species) ? usual : Runtime.IsConstructor(species) ? species : throw Runtime.TypeError("object.constructor[Symbol.species] is not a constructor");
    }

    private static JsPromise PromiseIn(object? self, string method) =>
        self as JsPromise ?? throw Runtime.TypeError($"Method Promise.prototype.{method} called on incompatible receiver {Runtime.Describe(self)}");

    private void AddPromise()
    {
        var type = Constructor("Promise", 1, PromisePrototype, null, (_, a) =>
        {
            if (!Runtime.TypeIs(a[0], "function"))
            {
                throw Runtime.TypeError($"Promise resolver {Runtime.Describe(a[0])} is not a function");
            }

            var promise = new JsPromise(this);
            var (resolve, reject) = promise.Functions();
            var depth = Depth;
            try
            {
                Runtime.Call(a[0], null, resolve, reject);
            }
            catch (Exception e)
            {
                Runtime.Call(reject, null, Caught(e, depth));
            }

            return promise;
        });
        PromiseType = type;
        Getter(type, JsSymbol.Species, (self, _) => self);
        Method(type, "resolve", 1, (self, a) => PromiseOf(self as JsObject ?? throw Runtime.TypeError("PromiseResolve called on non-object"), a[0]));
        Method(type, "reject", 1, (self, a) =>
        {
            var capability = new Capability(this, self);
            capability.Reject(a[0]);
            return capability.Promise;
        });
        Method(type, "withResolvers", 0, (self, _) =>
        {
            var capability = new Capability(this, self);
            var (resolve, reject) = capability.Functions();
            var result = Runtime.NewObject(this);
            result.Add("promise", capability.Promise, P.All);
            result.Add("resolve", resolve, P.All);
            result.Add("reject", reject, P.All);
            return result;
        });
        Method(type, "try", 1, (self, a) =>
        {
            var target = self as JsObject ?? throw Runtime.TypeError("Promise.try called on non-object");
            object? value;
            var depth = Depth;
            try
            {
                value = Runtime.CallWith(a[0], null, a.ToArray(1));
            }
            catch (Exception e)
            {
                var error = Caught(e, depth);
                var capability = new Capability(this, target);
                capability.Reject(error);
                return capability.Promise;
            }

            return PromiseOf(target, value);
        });
        AddPromiseLists(type);

        Method(PromisePrototype, "then", 2, (self, a) =>
        {
            var promise = PromiseIn(self, "then");
            var (onValue, onError) = (a[0], a[1]);
            var next = new Capability(this, SpeciesOf(promise, type));
            promise.React(new Reaction((isRejected, value) =>
            {
                var function = isRejected ? onError : onValue;
                try
                {
                    if (Runtime.TypeIs(function, "function"))
                    {
                        value = Runtime.Call(function, null, value);
                        isRejected = false;
                    }
                }
                catch (Exception e)
                {
                    (isRejected, value) = (true, Runtime.Caught(e));
                }

                if (isRejected)
                {
                    next.Reject(value);
                }
                else
                {
                    next.Resolve(value);
                }
            }));
            return next.Promise;
        });
        PromiseThen = PromisePrototype.Get("then");
        Method(PromisePrototype, "catch", 1, (self, a) => Runtime.Call(Runtime.Get(self, "then"), self, null, a[0]));
        Method(PromisePrototype, "finally", 1, (self, a) =>
        {
            var promise = self as JsObject ?? throw Runtime.TypeError("Promise.prototype.finally called on a non-object");
            var (function, made) = (a[0], SpeciesOf(promise, type));
            if (!Runtime.TypeIs(function, "function"))
            {
                return Runtime.Call(promise.Get("then"), promise, function, function);
            }

            return Runtime.Call(promise.Get("then"), promise,
                Function("", 1, (_, v) => After(v[0], value => value)),
                Function("", 1, (_, v) => After(v[0], reason => throw new JsException(reason))));

            object? After(object? settled, Func<object?, object?> give)
            {
                var waiting = PromiseOf(made, Runtime.Call(function, null));
                return Runtime.Call(waiting.Get("then"), waiting, Function("", 0, (_, _) => give(settled)));
            }
        });
        Tag(PromisePrototype, "Promise");
        Method(Global, "queueMicrotask", 1, (_, a) =>
        {
            var function = a[0];
            if (!Runtime.TypeIs(function, "function"))
            {
                throw Runtime.TypeError("The argument to queueMicrotask must be a function");
            }

            Jobs.Enqueue(() => Runtime.Call(function, null));
            return null;
        });
    }

    private void AddPromiseLists(JsFunction type)
    {
        foreach (var name in (ReadOnlySpan<string>)["all", "allSettled", "race", "any"])
        {
            Method(type, name, 1, (self, a) =>
            {
                var capability = new Capability(this, self);
                Steps? steps = null;
                var depth = Depth;
                try
                {
                    var resolve = ((JsObject)self!).Get("resolve");
                    if (!Runtime.TypeIs(resolve, "function"))
                    {
                        throw Runtime.TypeError("Promise resolve or reject function is not callable");
                    }

                    var results = new List<object?>();
                    var left = 1;
                    steps = Runtime.Iterate(a[0]);
                    while (steps.MoveNext())
                    {
                        var next = Runtime.Call(resolve, self, steps.Current);
                        var (place, isCalled) = (results.Count, false);
                        var (onValue, onError) = capability.Functions();
                        if (name != "race")
                        {
                            results.Add(null);
                            left++;
                            onValue = name switch { "all" => Keep(v => v), "allSettled" => Keep(v => Outcome("fulfilled", "value", v)), _ => onValue };
                            onError = name switch { "any" => Keep(v => v), "allSettled" => Keep(v => Outcome("rejected", "reason", v)), _ => onError };
                        }

                        Runtime.Call(Runtime.Get(next, "then"), next, onValue, onError);

                        NativeFunction Keep(Func<object?, object?> make) => Function("", 1, (_, v) =>
                        {
                            if (!isCalled)
                            {
                                isCalled = true;
                                results[place] = make(v[0]);
                                Finish();
                            }

                            return null;
                        });
                    }

                    if (name != "race")
                    {
                        Finish();
                    }

                    void Finish()
                    {
                        if (--left > 0)
                        {
                            return;
                        }

                        if (name != "any")
                        {
                            capability.Resolve(Array(results));
                            return;
                        }

                        var error = Runtime.Error(AggregateErrorPrototype, "All promises were rejected").Value;
                        ((JsObject)error!).Define("errors", Array(results), P.Hidden);
                        capability.Reject(error);
                    }
                }
                catch (Exception e)
                {
                    steps?.CloseQuietly();
                    capability.Reject(Caught(e, depth));
                }

                return capability.Promise;
            });
        }

        JsObject Outcome(string status, string key, object? value)
        {
            var outcome = Runtime.NewObject(this);
            outcome.Add("status", status, P.All);
            outcome.Add(key, value, P.All);
            return outcome;
        }
    }
}
