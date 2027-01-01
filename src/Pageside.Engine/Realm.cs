using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Pageside.Engine;

/// <summary>What a script has around it: the global object and all that is built in. It is used by one thread at a time.</summary>
public sealed unsafe partial class Realm
{
    [ThreadStatic]
    private static Realm? t_current;

    public static Realm Current
    {
        get => t_current ?? throw new InvalidOperationException("No script is running.");
        internal set => t_current = value;
    }

    internal static Realm? CurrentOrNone => t_current;

    public readonly JsObject ObjectPrototype = new JsRoot();
    public readonly JsObject FunctionPrototype;
    public readonly JsArray ArrayPrototype;
    public readonly JsObject
        StringPrototype, NumberPrototype, BooleanPrototype, SymbolPrototype, BigIntPrototype, ErrorPrototype, TypeErrorPrototype, RangeErrorPrototype,
        SyntaxErrorPrototype, ReferenceErrorPrototype, IteratorPrototype, MapPrototype, SetPrototype, WeakMapPrototype, WeakSetPrototype,
        RegExpPrototype, DatePrototype, PromisePrototype, AggregateErrorPrototype,
        GeneratorPrototype, GeneratorFunctionPrototype, AsyncFunctionPrototype, AsyncIteratorPrototype, AsyncGeneratorPrototype, AsyncGeneratorFunctionPrototype;

    public readonly JsObject Global;

    internal readonly ScriptNames Names = new();

    /// <summary>What goes through the values of an array, when nobody has changed it.</summary>
    public readonly object? ArrayValues;

    /// <summary>The function that new was used with, on the way to the constructor.</summary>
    public JsObject? NewTarget;

    /// <summary>What an async function or a generator is to use, on the way to it.</summary>
    public Frame? Starting;

    private readonly object? _generatorNext;

    /// <summary>Set by another thread, to stop a script that takes too long.</summary>
    public volatile bool IsStopping;

    /// <summary>How far down on the stack scripts can go before somebody has to look at how much is left.</summary>
    internal nuint StackLimit = nuint.MaxValue;

    /// <summary>Stops what is running, from another thread.</summary>
    internal void Stop()
    {
        IsStopping = true;
        // The next function that is called has to look at the stack, and sees that it is to stop. So the others have nothing more to check.
        Interlocked.MemoryBarrier();
        StackLimit = nuint.MaxValue;
    }

    /// <summary>Where the next function that is called tells where it is. Those that are too many share the last place.</summary>
    internal Spot* Spot;

    internal readonly Spot* FirstSpot, EndOfSpots;

    /// <summary>How many functions are running.</summary>
    internal int Depth => (int)(Spot - FirstSpot);

    /// <summary>What catch is given, when a function in the engine goes on after an error in a script.</summary>
    internal object? Caught(Exception exception, int depth)
    {
        var value = Runtime.Caught(exception);
        Spot = FirstSpot + depth;
        return value;
    }

    private readonly Spot[] _spots = GC.AllocateArray<Spot>(4096, pinned: true);

    /// <summary>What a function before a template is given. The id is in the code, and it is the same object each time for as long as that is in memory.</summary>
    internal readonly ConditionalWeakTable<string, JsArray> Templates = [];
    internal readonly Queue<Action> Jobs = [];

    public Realm()
    {
        FirstSpot = Spot = (Spot*)Unsafe.AsPointer(ref _spots[0]);
        EndOfSpots = FirstSpot + _spots.Length;
        FunctionPrototype = new NativeFunction(this, "", 0, (_, _) => null) { Proto = ObjectPrototype };
        ArrayPrototype = new(ObjectPrototype, []);
        JsObject New(JsObject? proto = null) => new(proto ?? ObjectPrototype);
        JsWrapper Wrapped(object value) => new(ObjectPrototype, value);
        (StringPrototype, NumberPrototype, BooleanPrototype, SymbolPrototype, BigIntPrototype) = (Wrapped(""), Wrapped(Runtime.Box(0)), Wrapped(Runtime.False), New(), New());
        ErrorPrototype = New();
        (TypeErrorPrototype, RangeErrorPrototype, SyntaxErrorPrototype, ReferenceErrorPrototype) = (New(ErrorPrototype), New(ErrorPrototype), New(ErrorPrototype), New(ErrorPrototype));
        (IteratorPrototype, MapPrototype, SetPrototype, WeakMapPrototype, WeakSetPrototype) = (New(), New(), New(), New(), New());
        (RegExpPrototype, DatePrototype, PromisePrototype) = (New(), New(), New());
        AggregateErrorPrototype = New(ErrorPrototype);
        (GeneratorPrototype, GeneratorFunctionPrototype, AsyncFunctionPrototype) = (New(IteratorPrototype), New(FunctionPrototype), New(FunctionPrototype));
        AsyncIteratorPrototype = New();
        (AsyncGeneratorPrototype, AsyncGeneratorFunctionPrototype) = (New(AsyncIteratorPrototype), New(FunctionPrototype));
        Global = New();
        Global.Add("globalThis", Global, P.Hidden);
        var before = t_current;
        t_current = this;
        try
        {
            AddObject();
            AddFunction();
            AddIterators();
            AddErrors();
            AddArray();
            AddString();
            AddNumbers();
            AddSymbol();
            AddCollections();
            AddRegExp();
            AddDate();
            AddPromise();
            AddGenerators();
            AddDisposal();
            AddJson();
            AddReflect();
            AddTyped();
            AddIntl();
            AddTemporal();
            AddQuick();
        }
        finally
        {
            t_current = before;
        }

        ArrayValues = ArrayPrototype.Get(JsSymbol.Iterator);
        _generatorNext = GeneratorPrototype.Get("next");
    }

    /// <summary>Whether nobody has given generators another next.</summary>
    internal bool HasUsualGenerators(JsGenerator generator) => ReferenceEquals(generator.Get("next"), _generatorNext);

    // Ways to add what is built in

    private NativeFunction Function(string name, int length, NativeCode code) => new(this, name, length, code);

    private void Method(JsObject target, string name, int length, NativeCode code) => target.Define(name, Function(name, length, code), P.Hidden);

    private void Method(JsObject target, JsSymbol name, string text, int length, NativeCode code) => target.Define(name, Function(text, length, code), P.Hidden);

    private void Getter(JsObject target, object name, NativeCode code) =>
        target.Define(name, new Accessor(Function($"get {(name is JsSymbol symbol ? $"[{symbol.Description}]" : name)}", 0, code), null), P.Configurable | P.Accessor);

    private NativeFunction Constructor(string name, int length, JsObject prototype, NativeCode? call, NativeConstruct construct, bool findsPrototype = false)
    {
        var type = new NativeFunction(this, name, length, call ?? ((_, _) => throw Runtime.TypeError($"Constructor {name} requires 'new'")), construct) { FindsPrototype = findsPrototype };
        type.SetPrototype(prototype, P.None);
        prototype.Define("constructor", type, P.Hidden);
        Global.Define(name, type, P.Hidden);
        return type;
    }

    internal JsArray Array(IEnumerable<object?> items) => new(ArrayPrototype, [.. items]);

    internal JsArray Array(params ReadOnlySpan<object?> items) => new(ArrayPrototype, items.ToArray());

    private static JsSteps Steps(StepsPrototype type, IEnumerable<object?> values) => new(type, new ListSteps(values.GetEnumerator()));

    private static int IndexFrom(object? value, int length, int missing)
    {
        if (value is null)
        {
            return missing;
        }

        var index = Runtime.ToInteger(value);
        return (int)(index < 0 ? Math.Max(0, length + index) : Math.Min(index, length));
    }

    // Object

    /// <summary>What a property descriptor says.</summary>
    internal static Descriptor ReadDescriptor(object? value)
    {
        var from = value as JsObject ?? throw Runtime.TypeError($"Property description must be an object: {Runtime.Describe(value)}");
        var descriptor = new Descriptor();
        void Read(string name, P flag)
        {
            if (from.Has(name))
            {
                descriptor.Given |= flag;
                descriptor.Flags |= Runtime.Truthy(from.Get(name)) ? flag : P.None;
            }
        }

        Read("enumerable", P.Enumerable);
        Read("configurable", P.Configurable);
        if (from.Has("value"))
        {
            (descriptor.HasValue, descriptor.Value) = (true, from.Get("value"));
        }

        Read("writable", P.Writable);
        object? Function(string name, out bool isThere)
        {
            isThere = from.Has(name);
            return isThere && from.Get(name) is { } function ? Runtime.IsCallable(function) ? function : throw Runtime.TypeError($"{(name == "get" ? "Getter" : "Setter")} must be a function: {Runtime.Describe(function)}") : null;
        }

        descriptor.Get = Function("get", out descriptor.HasGet);
        descriptor.Set = Function("set", out descriptor.HasSet);
        return descriptor.IsAccessor && descriptor.IsData ? throw Runtime.TypeError("Invalid property descriptor. Cannot both specify accessors and a value or writable attribute") : descriptor;
    }

    internal JsObject? DescriptorOf(JsObject o, object key) =>
        o.TryGetOwn(key, out var value, out var flags) ? DescriptorOf((flags & P.Accessor) != 0
            ? new() { Get = ((Accessor)value!).Get, Set = ((Accessor)value).Set, HasGet = true, HasSet = true, Flags = flags, Given = P.Enumerable | P.Configurable }
            : Descriptor.Of(value, flags)) : null;

    internal JsObject DescriptorOf(in Descriptor from)
    {
        var descriptor = new JsObject(ObjectPrototype);
        void Add(string name, object? value, bool isThere)
        {
            if (isThere)
            {
                descriptor.Add(name, value, P.All);
            }
        }

        Add("value", from.Value, from.HasValue);
        foreach (var (name, flag) in (ReadOnlySpan<(string, P)>)[("writable", P.Writable), ("get", P.None), ("set", P.None), ("enumerable", P.Enumerable), ("configurable", P.Configurable)])
        {
            if (flag != P.None)
            {
                Add(name, Runtime.Box((from.Flags & flag) != 0), (from.Given & flag) != 0);
            }
            else
            {
                Add(name, name == "get" ? from.Get : from.Set, name == "get" ? from.HasGet : from.HasSet);
            }
        }

        return descriptor;
    }

    private static void DefineProperty(JsObject o, object key, in Descriptor descriptor)
    {
        if (!o.TryDefine(key, descriptor))
        {
            throw Runtime.TypeError(o.TryGetOwn(key, out _, out _) ? $"Cannot redefine property: {Runtime.KeyText(key)}" : $"Cannot define property {Runtime.KeyText(key)}, object is not extensible");
        }
    }

    private static JsObject DefineAll(JsObject o, object? properties)
    {
        var from = Runtime.ToObject(properties);
        var all = from.OwnKeys().Where(from.IsEnumerable).Select(key => (key, ReadDescriptor(from.Get(key)))).ToList();
        foreach (var (key, descriptor) in all)
        {
            DefineProperty(o, key, descriptor);
        }

        return o;
    }

    private static object? Lock(object? value, bool isFrozen)
    {
        if (value is not JsObject o)
        {
            return value;
        }

        if (!o.PreventExtensions())
        {
            throw Runtime.TypeError(isFrozen ? "Cannot freeze" : "Cannot seal");
        }

        var keys = o.OwnKeys();
        if (o is JsArray { IsSlow: false } array)
        {
            array.Lock(isFrozen);
            keys.RemoveAll(k => k is string name && JsObject.IsIndex(name, out _));
        }

        foreach (var key in keys)
        {
            var wanted = new Descriptor { Given = P.Configurable };
            if (isFrozen)
            {
                if (!o.TryGetOwn(key, out _, out var flags))
                {
                    continue;
                }

                wanted.Given |= (flags & P.Accessor) != 0 ? P.None : P.Writable;
            }

            DefineProperty(o, key, wanted);
        }

        return value;
    }

    private static bool IsLocked(object? value, bool isFrozen)
    {
        if (value is not JsObject o)
        {
            return true;
        }

        if (o.IsExtensible)
        {
            return false;
        }

        foreach (var key in o.OwnKeys())
        {
            if (o.TryGetOwn(key, out _, out var flags) && ((flags & P.Configurable) != 0 || isFrozen && (flags & P.Writable) != 0))
            {
                return false;
            }
        }

        return true;
    }

    private JsArray Shown(object? value, Func<JsObject, object, object?> select)
    {
        var (o, all) = (Runtime.ToObject(value), Array());
        if (o.GetType() == typeof(JsObject) && o.Shape is { IsOwned: false, IsPlain: true, HasIndexes: false } shape)
        {
            all.Items = new object?[shape.Count];
            for (var i = 0; i < shape.Count; i++)
            {
                all.Push(select(o, shape.KeyAt(i)!));
            }

            return all;
        }

        foreach (var key in o.OwnKeys())
        {
            if (key is string && o.IsEnumerable(key))
            {
                all.Push(select(o, key));
            }
        }

        return all;
    }

    // Most objects that are copied have only values, and nothing can see how they come to the other.
    private bool TryAssign(JsObject target, JsObject from, object? next)
    {
        var (shape, into) = (from.Shape, target.Shape);
        if (from.GetType() != typeof(JsObject) || shape is not { IsPlain: true, HasIndexes: false } || target.GetType() != typeof(JsObject) || !into.IsPlain
            || !ReferenceEquals(target.Proto, ObjectPrototype) || !ReferenceEquals(ObjectPrototype.Shape, _objectShape) || shape.Find("__proto__") >= 0)
        {
            return false;
        }

        if (target.TryCopy(from, next is JsObject more && more.GetType() == typeof(JsObject) ? more.Shape.Count : 0))
        {
            return true;
        }

        for (var i = 0; i < shape.Count; i++)
        {
            target.Define(shape.KeyAt(i)!, from.Slots[i]);
        }

        return true;
    }

    private void AddObject()
    {
        JsFunction type = null!;
        type = Constructor("Object", 1, ObjectPrototype, (_, a) => a[0] is null or Null ? new JsObject(ObjectPrototype) : Runtime.ToObject(a[0]),
            (target, a) => a[0] is null or Null || !ReferenceEquals(target, type) ? new JsObject(ObjectPrototype) : Runtime.ToObject(a[0]));
        Method(type, "keys", 1, (_, a) => Shown(a[0], (_, key) => key));
        Method(type, "values", 1, (_, a) => Shown(a[0], (o, key) => o.Get(key)));
        Method(type, "entries", 1, (_, a) => Shown(a[0], (o, key) => Array(key, o.Get(key))));
        Method(type, "assign", 2, (_, a) =>
        {
            var target = Runtime.ToObject(a[0]);
            for (var i = 1; i < a.Count; i++)
            {
                if (a[i] is not (null or Null) && Runtime.ToObject(a[i]) is var from && !TryAssign(target, from, i + 1 < a.Count ? a[i + 1] : null))
                {
                    foreach (var key in from.OwnKeys())
                    {
                        if (from.IsEnumerable(key))
                        {
                            target.Set(key, from.Get(key));
                        }
                    }
                }
            }

            return target;
        });
        static JsObject? Proto(object? value) => value is JsObject or Null ? value as JsObject : throw Runtime.TypeError($"Object prototype may only be an Object or null: {Runtime.Describe(value)}");
        static object? SetProto(object? value, object? proto)
        {
            if (Runtime.IsNullish(value))
            {
                throw Runtime.TypeError("Object.setPrototypeOf called on null or undefined");
            }

            var wanted = Proto(proto);
            return value is not JsObject o || o.SetProto(wanted) ? value : throw Runtime.TypeError(o.IsExtensible ? "Cyclic __proto__ value" : $"{Runtime.Describe(o)} is not extensible");
        }

        Method(type, "create", 2, (_, a) => new JsObject(Proto(a[0])) is var o && a[1] is null ? o : DefineAll(o, a[1]));
        Method(type, "getPrototypeOf", 1, (_, a) => Runtime.ToObject(a[0]).GetProto() ?? (object)Null.Value);
        Method(type, "setPrototypeOf", 2, (_, a) => SetProto(a[0], a[1]));
        Method(type, "defineProperty", 3, (_, a) =>
        {
            var o = a[0] as JsObject ?? throw Runtime.TypeError("Object.defineProperty called on non-object");
            var key = Runtime.ToKey(a[1]);
            DefineProperty(o, key, ReadDescriptor(a[2]));
            return o;
        });
        Method(type, "defineProperties", 2, (_, a) => DefineAll(a[0] as JsObject ?? throw Runtime.TypeError("Object.defineProperties called on non-object"), a[1]));
        Method(type, "getOwnPropertyNames", 1, (_, a) => Array(Runtime.ToObject(a[0]).OwnKeys().Where(k => k is string)));
        Method(type, "getOwnPropertySymbols", 1, (_, a) => Array(Runtime.ToObject(a[0]).OwnKeys().Where(k => k is JsSymbol)));
        Method(type, "getOwnPropertyDescriptor", 2, (_, a) => DescriptorOf(Runtime.ToObject(a[0]), Runtime.ToKey(a[1])));
        Method(type, "getOwnPropertyDescriptors", 1, (_, a) =>
        {
            var (from, all) = (Runtime.ToObject(a[0]), new JsObject(ObjectPrototype));
            foreach (var key in from.OwnKeys())
            {
                if (DescriptorOf(from, key) is { } descriptor)
                {
                    all.Define(key, descriptor);
                }
            }

            return all;
        });
        Method(type, "hasOwn", 2, (_, a) => Runtime.Box(Runtime.ToObject(a[0]).TryGetOwn(Runtime.ToKey(a[1]), out object? _, out P _)));
        Method(type, "is", 2, (_, a) => Runtime.Box(Runtime.SameValue(a[0], a[1])));
        Method(type, "freeze", 1, (_, a) => Lock(a[0], isFrozen: true));
        Method(type, "seal", 1, (_, a) => Lock(a[0], isFrozen: false));
        Method(type, "preventExtensions", 1, (_, a) => a[0] is not JsObject o || o.PreventExtensions() ? a[0] : throw Runtime.TypeError("Cannot prevent extensions"));
        Method(type, "isExtensible", 1, (_, a) => Runtime.Box(a[0] is JsObject { IsExtensible: true }));
        Method(type, "isFrozen", 1, (_, a) => Runtime.Box(IsLocked(a[0], isFrozen: true)));
        Method(type, "isSealed", 1, (_, a) => Runtime.Box(IsLocked(a[0], isFrozen: false)));
        Method(type, "fromEntries", 1, (_, a) =>
        {
            var o = new JsObject(ObjectPrototype);
            AddEntries(Runtime.IsNullish(a[0]) ? throw Runtime.TypeError($"{Runtime.Describe(a[0])} is not iterable") : a[0], (key, value) => Create(o, Runtime.ToKey(key), value));
            return o;
        });
        Method(type, "groupBy", 2, (_, a) =>
        {
            var groups = new JsObject(null);
            foreach (var (key, group) in GroupBy(a[0], a[1], Runtime.ToKey))
            {
                groups.Define(key!, group);
            }

            return groups;
        });

        Method(ObjectPrototype, "hasOwnProperty", 1, (self, a) =>
        {
            var key = Runtime.ToKey(a[0]);
            return Runtime.Box(Runtime.ToObject(self).TryGetOwn(key, out _, out _));
        });
        Method(ObjectPrototype, "isPrototypeOf", 1, (self, a) =>
        {
            if (a[0] is not JsObject value)
            {
                return Runtime.False;
            }

            var wanted = Runtime.ToObject(self);
            for (var o = value.GetProto(); o is not null; o = o.GetProto())
            {
                if (ReferenceEquals(o, wanted))
                {
                    return Runtime.True;
                }
            }

            return Runtime.False;
        });
        Method(ObjectPrototype, "propertyIsEnumerable", 1, (self, a) =>
        {
            var key = Runtime.ToKey(a[0]);
            return Runtime.Box(Runtime.ToObject(self).IsEnumerable(key));
        });
        Method(ObjectPrototype, "valueOf", 0, (self, _) => Runtime.ToObject(self));
        Method(ObjectPrototype, "toLocaleString", 0, (self, _) => Runtime.Call(Runtime.Get(self, "toString"), self));
        Method(ObjectPrototype, "toString", 0, (self, _) => Describe(self));
        ObjectPrototype.Define("__proto__", new Accessor(
            Function("get __proto__", 0, (self, _) => Runtime.ToObject(self).GetProto() ?? (object)Null.Value),
            Function("set __proto__", 1, (self, a) =>
            {
                if (Runtime.IsNullish(self) || a[0] is JsObject or Null)
                {
                    SetProto(self, a[0]);
                }

                return null;
            })), P.Configurable | P.Accessor);
        foreach (var isGetter in (ReadOnlySpan<bool>)[true, false])
        {
            var name = isGetter ? "Getter__" : "Setter__";
            Method(ObjectPrototype, $"__define{name}", 2, (self, a) =>
            {
                var (o, function) = (Runtime.ToObject(self), CheckFunction(a[1]));
                var wanted = new Descriptor { Get = function, Set = function, HasGet = isGetter, HasSet = !isGetter, Flags = P.Enumerable | P.Configurable, Given = P.Enumerable | P.Configurable };
                DefineProperty(o, Runtime.ToKey(a[0]), wanted);
                return null;
            });
            Method(ObjectPrototype, $"__lookup{name}", 1, (self, a) =>
            {
                var key = (JsObject?)Runtime.ToObject(self) is var o ? Runtime.ToKey(a[0]) : null!;
                for (; o is not null; o = o.GetProto())
                {
                    if (o.TryGetOwn(key, out var value, out var flags))
                    {
                        return (flags & P.Accessor) == 0 ? null : isGetter ? ((Accessor)value!).Get : ((Accessor)value!).Set;
                    }
                }

                return null;
            });
        }
    }

    /// <summary>What Object.prototype.toString gives.</summary>
    private static string Describe(object? value) => value switch
    {
        null => "[object Undefined]",
        Null => "[object Null]",
        _ => $"[object {(Runtime.ToObject(value) is var o && ClassOf(o) is var usual && o.Get(JsSymbol.ToStringTag, value) is string tag ? tag : usual)}]",
    };

    private static string ClassOf(JsObject o) => Runtime.IsArray(o) ? "Array" : Runtime.IsCallable(o) ? "Function"
        : o is JsArray or JsError or JsWrapper { Value: string or double or bool } or JsDate or JsRegExp ? o.Class : "Object";

    /// <summary>Reads pairs of a key and a value.</summary>
    private static void AddEntries(object? from, Action<object?, object?> add)
    {
        var steps = Runtime.Iterate(from);
        while (steps.MoveNext())
        {
            try
            {
                var entry = steps.Current as JsObject ?? throw Runtime.TypeError($"Iterator value {Runtime.Describe(steps.Current)} is not an entry object");
                var key = Runtime.GetIndex(entry, 0);
                add(key, Runtime.GetIndex(entry, 1));
            }
            catch
            {
                steps.CloseQuietly();
                throw;
            }
        }
    }

    /// <summary>Puts values together that have the same key.</summary>
    private IEnumerable<(object? Key, JsArray Values)> GroupBy(object? values, object? choose, Func<object?, object?> toKey)
    {
        if (Runtime.IsNullish(values))
        {
            throw Runtime.TypeError($"{Runtime.Describe(values)} is not iterable");
        }

        CheckFunction(choose);
        var groups = new OrderedTable();
        var steps = Runtime.Iterate(values);
        for (var i = 0; steps.MoveNext(); i++)
        {
            object? key;
            try
            {
                key = toKey(Runtime.Call(choose, null, steps.Current, Runtime.Box(i)));
            }
            catch
            {
                steps.CloseQuietly();
                throw;
            }

            if (!groups.TryGet(key, out var group))
            {
                groups.Set(key, group = Array());
            }

            ((JsArray)group!).Push(steps.Current);
        }

        return groups.Entries().Select(e => (e.Key, (JsArray)e.Value!));
    }

    // Function

    private void AddFunction()
    {
        Constructor("Function", 1, FunctionPrototype, (_, a) => MakeFunction("function", a), (_, a) => MakeFunction("function", a));
        Eval = Function("eval", 1, (_, a) => a[0] is string text ? Run(text) : a[0]);
        Global.Define("eval", Eval, P.Hidden);
        FunctionPrototype.Define("call", new CallFunction(this, isApply: false), P.Hidden);
        FunctionPrototype.Define("apply", new CallFunction(this, isApply: true), P.Hidden);
        Method(FunctionPrototype, "bind", 1, (self, a) =>
        {
            var target = Runtime.IsCallable(self) ? (JsObject)self! : throw Runtime.TypeError("Bind must be called on a function");
            var first = a.ToArray(1);
            var length = target.TryGetOwn("length", out _, out _) && target.Get("length") is double count ? Math.Max(0, Runtime.ToInteger(count) - first.Length) : 0;
            return new BoundFunction(this, target, a[0], first, $"bound {target.Get("name") as string}", length);
        });
        Method(FunctionPrototype, "toString", 0, (self, _) => self switch
        {
            JsFunction function => $"function {(function.Info.Name.StartsWith('#') ? "" : function.Info.Name)}() {{ [native code] }}",
            _ => Runtime.IsCallable(self) ? "function () { [native code] }" : throw Runtime.TypeError("Function.prototype.toString requires that 'this' be a Function"),
        });

        // What strict functions don't tell.
        ThrowTypeError = Function("", 0, (_, _) => throw Runtime.TypeError("'caller', 'callee', and 'arguments' properties may not be accessed on strict mode functions or the arguments objects for calls to them"));
        Lock(ThrowTypeError, isFrozen: true);
        NoCallee = new(ThrowTypeError, ThrowTypeError);
        foreach (var name in (ReadOnlySpan<string>)["arguments", "caller"])
        {
            FunctionPrototype.Define(name, new Accessor(ThrowTypeError, ThrowTypeError), P.Configurable | P.Accessor);
        }

        _isInstance = Function("[Symbol.hasInstance]", 1, (self, a) => Runtime.Box(Runtime.IsInstance(a[0], self)));
        FunctionPrototype.Define(JsSymbol.HasInstance, _isInstance, P.None);
    }

    // Code that is made while the program runs.

    internal NativeFunction Eval { get; private set; } = null!;

    /// <summary>Whether eval runs right now. What it declares can be deleted.</summary>
    internal bool IsEvaluating { get; private set; }

    /// <param name="text">The code.</param>
    /// <param name="variables">The variables around it. Without them, it only sees what is global.</param>
    /// <param name="around">What they are called.</param>
    /// <param name="parts">What has to be right by itself too, for new Function.</param>
    internal object? Run(string text, object?[]? variables = null, string? around = null, string[]? parts = null)
    {
        var wasEvaluating = IsEvaluating;
        try
        {
            var script = RecentScripts.Get(text, around, parts);
            IsEvaluating = true;
            unsafe
            {
                return Runtime.Call(new JsFunction(this, new("", 0, FunctionFlags.None) { Script = script }, variables, script.Main), Global);
            }
        }
        catch (Compiler.SyntaxException e)
        {
            throw Runtime.Error(SyntaxErrorPrototype, e.Message);
        }
        finally
        {
            IsEvaluating = wasEvaluating;
        }
    }

    private JsFunction MakeFunction(string start, Args a)
    {
        var parts = a.ToArray().Select(Runtime.ToStr).ToList();
        var body = parts.Count == 0 ? "" : parts[^1];
        var parameters = string.Join(',', parts.Take(parts.Count - 1));
        // Each part has to be right by itself, so that nothing can end the function and begin something else.
        string[] alone = [$"({start} anonymous({parameters}\n) {{\n}})", $"({start} anonymous(\n) {{\n{body}\n}})"];
        return (JsFunction)Run($"({start} anonymous({parameters}\n) {{\n{body}\n}})", parts: alone)!;
    }

    private NativeFunction? _isInstance;

    internal NativeFunction ThrowTypeError { get; private set; } = null!;

    /// <summary>What arguments.callee is in a strict function.</summary>
    internal Accessor NoCallee { get; private set; } = null!;

    /// <summary>Whether a class says itself what belongs to it.</summary>
    internal bool HasOwnInstanceCheck(JsObject type, out object? check)
    {
        check = type.Get(JsSymbol.HasInstance);
        return !ReferenceEquals(check, _isInstance) && (Runtime.IsNullish(check) || Runtime.IsCallable(check) ? !Runtime.IsNullish(check) : throw Runtime.TypeError($"{Runtime.Describe(check)} is not a function"));
    }

    // Errors

    private void AddErrors()
    {
        NativeFunction Add(string name, JsObject prototype, JsObject? parent = null)
        {
            var (isMany, isSuppressed) = (prototype == AggregateErrorPrototype, prototype == _suppressedErrorPrototype);
            JsObject Make(Args a)
            {
                var (given, options) = isSuppressed ? (a[2], null) : isMany ? (a[1], a[2]) : (a[0], a[1]);
                var error = new JsError(prototype);
                var message = given is null ? "" : Runtime.ToStr(given);
                error.Add("stack", (message.Length == 0 ? name : $"{name}: {message}") + Traces.Trace(this), P.Hidden);
                if (given is not null)
                {
                    error.Add("message", message, P.Hidden);
                }

                if (options is JsObject more && more.Has("cause"))
                {
                    error.Add("cause", more.Get("cause"), P.Hidden);
                }

                if (isMany)
                {
                    error.Add("errors", Array(ToList(a[0])), P.Hidden);
                }

                if (isSuppressed)
                {
                    error.Add("error", a[0], P.Hidden);
                    error.Add("suppressed", a[1], P.Hidden);
                }

                return error;
            }

            var type = Constructor(name, isSuppressed ? 3 : isMany ? 2 : 1, prototype, (_, a) => Make(a), (_, a) => Make(a));
            type.Proto = parent ?? type.Proto;
            prototype.Define("name", name, P.Hidden);
            prototype.Define("message", "", P.Hidden);
            return type;
        }

        var error = Add("Error", ErrorPrototype);
        Method(error, "captureStackTrace", 1, (_, a) =>
        {
            var target = a[0] as JsObject ?? throw Runtime.TypeError("Invalid object passed to captureStackTrace");
            var (name, message) = (target.Get("name"), target.Get("message"));
            var first = string.Join(": ", new[] { name is null ? "Error" : Runtime.ToStr(name), message is null ? "" : Runtime.ToStr(message) }.Where(t => t.Length > 0));
            target.Define("stack", first + Traces.Trace(this), P.Hidden);
            return null;
        });
        Method(error, "isError", 1, (_, a) => Runtime.Box(a[0] is JsError));
        Method(ErrorPrototype, "toString", 0, (self, _) =>
        {
            if (self is not JsObject)
            {
                throw Runtime.TypeError("Error.prototype.toString requires that 'this' be a JSReceiver");
            }

            var (name, message) = (Runtime.ToStr(Runtime.Get(self, "name") ?? "Error"), Runtime.ToStr(Runtime.Get(self, "message") ?? ""));
            return message.Length == 0 ? name : name.Length == 0 ? message : $"{name}: {message}";
        });
        Add("TypeError", TypeErrorPrototype, error);
        Add("RangeError", RangeErrorPrototype, error);
        Add("SyntaxError", SyntaxErrorPrototype, error);
        Add("ReferenceError", ReferenceErrorPrototype, error);
        Add("URIError", new(ErrorPrototype), error);
        Add("EvalError", new(ErrorPrototype), error);
        Add("AggregateError", AggregateErrorPrototype, error);
        _suppressedErrorPrototype.Proto = ErrorPrototype;
        Add("SuppressedError", _suppressedErrorPrototype, error);
    }

    // Symbol

    /// <summary>Those from Symbol.for.</summary>
    private readonly Dictionary<string, JsSymbol> _symbols = [];

    private void AddSymbol()
    {
        var known = _symbols;
        var type = Constructor("Symbol", 0, SymbolPrototype, (_, a) => new JsSymbol(a[0] is null ? null : Runtime.ToStr(a[0])), (_, _) => throw Runtime.TypeError("Symbol is not a constructor"));
        Method(type, "for", 1, (_, a) => known.TryGetValue(Runtime.ToStr(a[0]), out var symbol) ? symbol : known[Runtime.ToStr(a[0])] = new(Runtime.ToStr(a[0])));
        Method(type, "keyFor", 1, (_, a) => a[0] is not JsSymbol symbol ? throw Runtime.TypeError($"{Runtime.Describe(a[0])} is not a symbol")
            : symbol.Description is { } name && known.TryGetValue(name, out var other) && other == symbol ? name : null);
        foreach (var symbol in (ReadOnlySpan<JsSymbol>)[JsSymbol.Iterator, JsSymbol.AsyncIterator, JsSymbol.HasInstance, JsSymbol.ToPrimitive, JsSymbol.ToStringTag, JsSymbol.Species,
            JsSymbol.IsConcatSpreadable, JsSymbol.Unscopables, JsSymbol.Match, JsSymbol.MatchAll, JsSymbol.Replace, JsSymbol.Search, JsSymbol.Split,
            JsSymbol.Dispose, JsSymbol.AsyncDispose])
        {
            type.Define(symbol.Description!["Symbol.".Length..], symbol, P.None);
        }

        static JsSymbol Self(object? self) => Unwrap(self) as JsSymbol ?? throw Runtime.TypeError("This method requires that 'this' be a Symbol");
        Method(SymbolPrototype, "toString", 0, (self, _) => Self(self).ToString());
        Method(SymbolPrototype, "valueOf", 0, (self, _) => Self(self));
        Getter(SymbolPrototype, "description", (self, _) => Self(self).Description);
        Tag(SymbolPrototype, "Symbol");
        SymbolPrototype.Define(JsSymbol.ToPrimitive, Function("[Symbol.toPrimitive]", 1, (self, _) => Self(self)), P.Configurable);
    }

    /// <summary>The values of an array, or of something that looks like one.</summary>
    internal static object?[] ListOf(object? value)
    {
        switch (value)
        {
            case null or Null:
                return [];
            case JsArray { IsSlow: false, HasHoles: false, IsArguments: false } array:
                return array.Values.ToArray();
        }

        var o = value as JsObject ?? throw Runtime.TypeError("CreateListFromArrayLike called on non-object");
        return CopyOf(o, Runtime.LengthOf(o));
    }

    internal static List<object?> ToList(object? values) => ToList(Runtime.Iterate(values));

    /// <summary>The same, when what gives the iterator is known.</summary>
    private static List<object?> ToList(object? values, object method) => ToList(Runtime.Iterate(values, method));

    private static List<object?> ToList(Steps steps)
    {
        var list = new List<object?>();
        while (steps.MoveNext())
        {
            list.Add(steps.Current);
        }

        return list;
    }
}
