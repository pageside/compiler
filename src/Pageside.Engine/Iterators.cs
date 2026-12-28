namespace Pageside.Engine;

/// <summary>What map, filter and the others of an iterator give: an iterator that asks another one when somebody asks it.</summary>
internal sealed class JsHelper(JsObject proto, Steps? source, Func<JsHelper, bool> step) : JsObject(proto)
{
    private bool _isRunning, _isDone, _hasBegun;

    /// <summary>What flatMap and concat are in the middle of.</summary>
    public Steps? Inner;

    public object? Current;

    public Steps Source => source!;

    public bool MoveNext()
    {
        CheckRunning();
        if (_isDone)
        {
            return false;
        }

        (_isRunning, _isDone, _hasBegun) = (true, true, true);
        try
        {
            _isDone = !step(this);
        }
        finally
        {
            _isRunning = false;
        }

        return !_isDone;
    }

    public void Return()
    {
        CheckRunning();
        if (_isDone)
        {
            return;
        }

        // One that hasn't begun is over at once, but one that waits is running until everything is closed.
        (_isRunning, _isDone) = (_hasBegun, true);
        try
        {
            try
            {
                Inner?.Close();
            }
            catch
            {
                source?.CloseQuietly();
                throw;
            }

            source?.Close();
        }
        finally
        {
            _isRunning = false;
        }
    }

    private void CheckRunning()
    {
        if (_isRunning)
        {
            throw Runtime.TypeError("Generator is already running");
        }
    }
}

/// <summary>What Iterator.from gives for something that isn't an Iterator, but works as one.</summary>
internal sealed class JsWrapped(JsObject proto, JsObject iterator, object? next) : JsObject(proto)
{
    public JsObject Iterator => iterator;

    public object? Next => next;
}

public sealed partial class Realm
{
    internal StepsPrototype ArrayIteratorPrototype { get; private set; } = null!;
    internal StepsPrototype MapIteratorPrototype { get; private set; } = null!;
    internal StepsPrototype SetIteratorPrototype { get; private set; } = null!;
    internal StepsPrototype StringIteratorPrototype { get; private set; } = null!;
    internal StepsPrototype RegExpStringIteratorPrototype { get; private set; } = null!;

    private void AddIterators()
    {
        Method(IteratorPrototype, JsSymbol.Iterator, "[Symbol.iterator]", 0, (self, _) => self);
        ArrayIteratorPrototype = new(this, "Array Iterator");
        MapIteratorPrototype = new(this, "Map Iterator");
        SetIteratorPrototype = new(this, "Set Iterator");
        StringIteratorPrototype = new(this, "String Iterator");
        RegExpStringIteratorPrototype = new(this, "RegExp String Iterator");

        NativeFunction type = null!;
        type = Constructor("Iterator", 0, IteratorPrototype, null, (target, _) => ReferenceEquals(target, type) ? throw Runtime.TypeError("Abstract class Iterator not directly constructable") : new(IteratorPrototype));

        // These two were properties that anyone could write over before there was an Iterator, so they still have to be.
        foreach (var (key, value) in (ReadOnlySpan<(object, object)>)[("constructor", type), (JsSymbol.ToStringTag, "Iterator")])
        {
            var name = key is JsSymbol symbol ? $"[{symbol.Description}]" : (string)key;
            IteratorPrototype.Define(key, new Accessor(Function($"get {name}", 0, (_, _) => value), Function($"set {name}", 1, (self, a) =>
            {
                if (self is not JsObject o || ReferenceEquals(o, IteratorPrototype))
                {
                    throw Runtime.TypeError($"Cannot assign to read only property '{name}'");
                }

                if (o.TryGetOwn(key, out _, out _))
                {
                    o.Set(key, a[0]);
                }
                else
                {
                    Create(o, key, a[0]);
                }

                return null;
            })), P.Configurable | P.Accessor);
        }

        var wrapped = new JsObject(IteratorPrototype);
        static JsWrapped Wrapped(object? self) => self as JsWrapped ?? throw Runtime.TypeError($"Method called on incompatible receiver {Runtime.Describe(self)}");
        Method(wrapped, "next", 0, (self, _) => Runtime.Call(Wrapped(self).Next, Wrapped(self).Iterator));
        Method(wrapped, "return", 0, (self, _) =>
        {
            var iterator = Wrapped(self).Iterator;
            return Runtime.GetMethod(iterator, "return") is { } end ? Runtime.Call(end, iterator) : Result(null, true);
        });
        Method(type, "from", 1, (_, a) =>
        {
            var iterator = Flattenable(a[0], canBeText: true);
            var next = iterator.Get("next");
            return Runtime.IsInstance(iterator, type) ? iterator : new JsWrapped(wrapped, iterator, next);
        });

        var helper = new JsObject(IteratorPrototype);
        static JsHelper Self(object? self, string name) => self as JsHelper ?? throw Runtime.TypeError($"Iterator Helper.prototype.{name} called on incompatible receiver {Runtime.Describe(self)}");
        Method(helper, "next", 0, (self, _) => Self(self, "next") is var h && h.MoveNext() ? Result(h.Current, false) : Result(null, true));
        Method(helper, "return", 0, (self, _) =>
        {
            Self(self, "return").Return();
            return Result(null, true);
        });
        Tag(helper, "Iterator Helper");
        Method(type, "concat", 0, (_, a) =>
        {
            var items = new Queue<(JsObject, object)>();
            for (var i = 0; i < a.Count; i++)
            {
                var item = a[i] as JsObject ?? throw Runtime.TypeError($"{Runtime.Describe(a[i])} is not an object");
                items.Enqueue((item, Runtime.GetMethod(item, JsSymbol.Iterator) ?? throw Runtime.TypeError($"{Runtime.Describe(item)} is not iterable")));
            }

            return new JsHelper(helper, null, h =>
            {
                while (true)
                {
                    if (h.Inner is null)
                    {
                        if (!items.TryDequeue(out var next))
                        {
                            return false;
                        }

                        h.Inner = new ObjectSteps(Runtime.Call(next.Item2, next.Item1) as JsObject ?? throw Runtime.TypeError("Result of the Symbol.iterator method is not an object"));
                    }

                    if (h.Inner.MoveNext())
                    {
                        h.Current = h.Inner.Current;
                        return true;
                    }

                    h.Inner = null;
                }
            });
        });
        AddIteratorHelpers(helper);
        AddIteratorEnds();
    }

    /// <summary>The iterator of something that has one, or that is one.</summary>
    private static JsObject Flattenable(object? value, bool canBeText)
    {
        if (value is not JsObject && !(canBeText && value is string))
        {
            throw Runtime.TypeError($"{Runtime.Describe(value)} is not an object");
        }

        var method = Runtime.GetMethod(value, JsSymbol.Iterator);
        return (method is null ? value : Runtime.Call(method, value)) as JsObject ?? throw Runtime.TypeError("Result of the Symbol.iterator method is not an object");
    }

    private static JsObject IteratorIn(object? self, string name) => self as JsObject ?? throw Runtime.TypeError($"Iterator.prototype.{name} called on non-object");

    // An iterator is told that it isn't needed, when something is wrong with what was to be done with it.
    private static T CheckOrClose<T>(JsObject iterator, Func<T> check)
    {
        try
        {
            return check();
        }
        catch
        {
            Runtime.CloseQuietly(iterator);
            throw;
        }
    }

    private static T OrClose<T>(Steps steps, Func<T> code)
    {
        try
        {
            return code();
        }
        catch
        {
            steps.CloseQuietly();
            throw;
        }
    }

    // Those that give another iterator.
    private void AddIteratorHelpers(JsObject helper)
    {
        var p = IteratorPrototype;
        Method(p, "map", 1, (self, a) =>
        {
            var o = IteratorIn(self, "map");
            var (function, count) = (CheckOrClose(o, () => CheckFunction(a[0])), 0.0);
            return new JsHelper(helper, new ObjectSteps(o), h =>
            {
                if (!h.Source.MoveNext())
                {
                    return false;
                }

                h.Current = OrClose(h.Source, () => Runtime.Call(function, null, h.Source.Current, Runtime.Box(count++)));
                return true;
            });
        });
        Method(p, "filter", 1, (self, a) =>
        {
            var o = IteratorIn(self, "filter");
            var (function, count) = (CheckOrClose(o, () => CheckFunction(a[0])), 0.0);
            return new JsHelper(helper, new ObjectSteps(o), h =>
            {
                while (h.Source.MoveNext())
                {
                    h.Current = h.Source.Current;
                    if (OrClose(h.Source, () => Runtime.Truthy(Runtime.Call(function, null, h.Current, Runtime.Box(count++)))))
                    {
                        return true;
                    }
                }

                return false;
            });
        });
        static double Limit(object? value)
        {
            var number = Runtime.ToNumber(value);
            return double.IsNaN(number) || Math.Truncate(number) < 0 || double.IsFinite(number) && number > 9007199254740991 ? throw Runtime.RangeError($"{Runtime.ToStr(value)} must be positive") : Math.Truncate(number);
        }

        Method(p, "take", 1, (self, a) =>
        {
            var o = IteratorIn(self, "take");
            var left = CheckOrClose(o, () => Limit(a[0]));
            return new JsHelper(helper, new ObjectSteps(o), h =>
            {
                if (left == 0)
                {
                    h.Source.Close();
                    return false;
                }

                left--;
                var isThere = h.Source.MoveNext();
                h.Current = h.Source.Current;
                return isThere;
            });
        });
        Method(p, "drop", 1, (self, a) =>
        {
            var o = IteratorIn(self, "drop");
            var left = CheckOrClose(o, () => Limit(a[0]));
            return new JsHelper(helper, new ObjectSteps(o), h =>
            {
                for (; left > 0; left--)
                {
                    if (!h.Source.MoveNext())
                    {
                        return false;
                    }
                }

                var isThere = h.Source.MoveNext();
                h.Current = h.Source.Current;
                return isThere;
            });
        });
        Method(p, "flatMap", 1, (self, a) =>
        {
            var o = IteratorIn(self, "flatMap");
            var (function, count) = (CheckOrClose(o, () => CheckFunction(a[0])), 0.0);
            return new JsHelper(helper, new ObjectSteps(o), h =>
            {
                while (true)
                {
                    if (h.Inner is null)
                    {
                        if (!h.Source.MoveNext())
                        {
                            return false;
                        }

                        h.Inner = OrClose(h.Source, () => new ObjectSteps(Flattenable(Runtime.Call(function, null, h.Source.Current, Runtime.Box(count++)), canBeText: false)));
                    }

                    if (OrClose(h.Source, h.Inner.MoveNext))
                    {
                        h.Current = h.Inner.Current;
                        return true;
                    }

                    h.Inner = null;
                }
            });
        });
    }

    // Those that go through all the values.
    private void AddIteratorEnds()
    {
        var p = IteratorPrototype;

        // What is done with each value tells if it is over, and then the iterator is closed.
        object? Each(object? self, string name, object? given, Func<object?, object?, (bool IsOver, object? Result)> use, object? atEnd)
        {
            var o = IteratorIn(self, name);
            var function = CheckOrClose(o, () => CheckFunction(given));
            var steps = new ObjectSteps(o);
            for (var count = 0.0; steps.MoveNext(); count++)
            {
                var (isOver, result) = OrClose(steps, () => use(steps.Current, Runtime.Call(function, null, steps.Current, Runtime.Box(count))));
                if (isOver)
                {
                    steps.Close();
                    return result;
                }
            }

            return atEnd;
        }

        Method(p, "forEach", 1, (self, a) => Each(self, "forEach", a[0], (_, _) => (false, null), null));
        Method(p, "some", 1, (self, a) => Each(self, "some", a[0], (_, answer) => (Runtime.Truthy(answer), Runtime.True), Runtime.False));
        Method(p, "every", 1, (self, a) => Each(self, "every", a[0], (_, answer) => (!Runtime.Truthy(answer), Runtime.False), Runtime.True));
        Method(p, "find", 1, (self, a) => Each(self, "find", a[0], (value, answer) => (Runtime.Truthy(answer), value), null));
        Method(p, "toArray", 0, (self, _) =>
        {
            var (steps, all) = (new ObjectSteps(IteratorIn(self, "toArray")), Array());
            while (steps.MoveNext())
            {
                all.Push(steps.Current);
            }

            return all;
        });
        Method(p, "reduce", 1, (self, a) =>
        {
            var o = IteratorIn(self, "reduce");
            var function = CheckOrClose(o, () => CheckFunction(a[0]));
            var steps = new ObjectSteps(o);
            var (value, count) = (a[1], 0.0);
            if (a.Count < 2)
            {
                value = steps.MoveNext() ? steps.Current : throw Runtime.TypeError("Reduce of a done iterator with no initial value");
                count = 1;
            }

            for (; steps.MoveNext(); count++)
            {
                value = OrClose(steps, () => Runtime.Call(function, null, value, steps.Current, Runtime.Box(count)));
            }

            return value;
        });
    }
}
