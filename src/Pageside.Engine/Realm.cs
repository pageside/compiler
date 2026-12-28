using System.Globalization;
using System.Text;

namespace Pageside.Engine;

/// <summary>What a script has around it: the global object and all that is built in. It is used by one thread at a time.</summary>
public sealed partial class Realm
{
    [ThreadStatic]
    private static Realm? t_current;

    public static Realm Current
    {
        get => t_current ?? throw new InvalidOperationException("No script is running.");
        internal set => t_current = value;
    }

    internal static Realm? CurrentOrNone => t_current;

    public readonly JsObject ObjectPrototype = new(null);
    public readonly JsObject FunctionPrototype;
    public readonly JsArray ArrayPrototype;
    public readonly JsObject
        StringPrototype, NumberPrototype, BooleanPrototype, SymbolPrototype, BigIntPrototype, ErrorPrototype, TypeErrorPrototype, RangeErrorPrototype,
        SyntaxErrorPrototype, ReferenceErrorPrototype, IteratorPrototype, MapPrototype, SetPrototype, WeakMapPrototype, WeakSetPrototype,
        RegExpPrototype, DatePrototype, PromisePrototype, BytesPrototype, AggregateErrorPrototype,
        GeneratorPrototype, GeneratorFunctionPrototype, AsyncFunctionPrototype, AsyncIteratorPrototype, AsyncGeneratorPrototype, AsyncGeneratorFunctionPrototype;

    public readonly JsObject Global;

    /// <summary>What goes through the values of an array, when nobody has changed it.</summary>
    public readonly object? ArrayValues;

    /// <summary>The function that new was used with, on the way to the constructor.</summary>
    public JsFunction? NewTarget;

    /// <summary>What an async function or a generator is to use, on the way to it.</summary>
    public Frame? Starting;

    private readonly object? _generatorNext;

    /// <summary>Set by another thread, to stop a script that takes too long.</summary>
    public volatile bool IsStopping;

    internal readonly Dictionary<string, JsArray> Templates = [];
    internal readonly Queue<Action> Jobs = [];

    public Realm()
    {
        FunctionPrototype = new(ObjectPrototype);
        ArrayPrototype = new(ObjectPrototype, []);
        JsObject New(JsObject? proto = null) => new(proto ?? ObjectPrototype);
        (StringPrototype, NumberPrototype, BooleanPrototype, SymbolPrototype, BigIntPrototype) = (New(), New(), New(), New(), New());
        ErrorPrototype = New();
        (TypeErrorPrototype, RangeErrorPrototype, SyntaxErrorPrototype, ReferenceErrorPrototype) = (New(ErrorPrototype), New(ErrorPrototype), New(ErrorPrototype), New(ErrorPrototype));
        (IteratorPrototype, MapPrototype, SetPrototype, WeakMapPrototype, WeakSetPrototype) = (New(), New(), New(), New(), New());
        (RegExpPrototype, DatePrototype, PromisePrototype, BytesPrototype) = (New(), New(), New(), New());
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
            AddJson();
            AddReflect();
            AddBytes();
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
        target.Define(name, new Accessor(Function($"get {Runtime.KeyText(name)}", 0, code), null), P.Configurable | P.Accessor);

    private NativeFunction Constructor(string name, int length, JsObject prototype, NativeCode? call, NativeConstruct construct)
    {
        var type = new NativeFunction(this, name, length, call ?? ((_, _) => throw Runtime.TypeError($"Constructor {name} requires 'new'")), construct);
        type.SetPrototype(prototype, P.None);
        prototype.Define("constructor", type, P.Hidden);
        Global.Define(name, type, P.Hidden);
        return type;
    }

    private JsArray Array(IEnumerable<object?> items) => new(ArrayPrototype, [.. items]);

    private JsArray Array(params ReadOnlySpan<object?> items) => new(ArrayPrototype, items.ToArray());

    private JsSteps Steps(IEnumerable<object?> values) => new(IteratorPrototype, new ListSteps(values.GetEnumerator()));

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

    /// <summary>What a property descriptor says. What it doesn't say is as before.</summary>
    internal static (object? Value, P Flags) ReadDescriptor(JsObject descriptor, object? value, P flags)
    {
        void Read(string name, P flag)
        {
            if (descriptor.Has(name))
            {
                flags = Runtime.Truthy(descriptor.Get(name)) ? flags | flag : flags & ~flag;
            }
        }

        Read("enumerable", P.Enumerable);
        Read("configurable", P.Configurable);
        var (hasGet, hasSet) = (descriptor.Has("get"), descriptor.Has("set"));
        if (hasGet || hasSet)
        {
            var before = value as Accessor;
            return (new Accessor(hasGet ? descriptor.Get("get") : before?.Get, hasSet ? descriptor.Get("set") : before?.Set), (flags | P.Accessor) & ~P.Writable);
        }

        if (descriptor.Has("value") || descriptor.Has("writable"))
        {
            flags &= ~P.Accessor;
            value = descriptor.Has("value") ? descriptor.Get("value") : value is Accessor ? null : value;
        }

        Read("writable", P.Writable);
        return (value, flags);
    }

    private JsObject? DescriptorOf(JsObject o, object key)
    {
        if (!o.TryGetOwn(key, out var value, out var flags))
        {
            return null;
        }

        var descriptor = new JsObject(ObjectPrototype);
        if ((flags & P.Accessor) != 0)
        {
            descriptor.Add("get", ((Accessor)value!).Get, P.All);
            descriptor.Add("set", ((Accessor)value).Set, P.All);
        }
        else
        {
            descriptor.Add("value", value, P.All);
            descriptor.Add("writable", Runtime.Box((flags & P.Writable) != 0), P.All);
        }

        descriptor.Add("enumerable", Runtime.Box((flags & P.Enumerable) != 0), P.All);
        descriptor.Add("configurable", Runtime.Box((flags & P.Configurable) != 0), P.All);
        return descriptor;
    }

    private static void DefineProperty(JsObject o, object key, object? descriptor)
    {
        if (descriptor is not JsObject from)
        {
            throw Runtime.TypeError($"Property description must be an object: {Runtime.ToStr(descriptor)}");
        }

        var exists = o.TryGetOwn(key, out var value, out var flags);
        if (exists && (flags & P.Configurable) == 0 && ((flags & P.Writable) == 0 || from.Has("get") || from.Has("set")) || !exists && o.IsFixed)
        {
            throw Runtime.TypeError($"Cannot redefine property: {Runtime.KeyText(key)}");
        }

        (value, flags) = ReadDescriptor(from, value, flags);
        o.Define(key, value, flags);
    }

    private static object? Lock(object? value, bool isFrozen)
    {
        if (value is not JsObject o)
        {
            return value;
        }

        foreach (var key in o is JsArray ? [] : o.OwnKeys())
        {
            o.TryGetOwn(key, out var current, out var flags);
            o.Define(key, current, flags & ~(P.Configurable | (isFrozen ? P.Writable : P.None)));
        }

        o.IsFixed = true;
        return value;
    }

    private void AddObject()
    {
        var type = Constructor("Object", 1, ObjectPrototype, (_, a) => a[0] is null or Null ? new JsObject(ObjectPrototype) : Runtime.ToObject(a[0]),
            (_, a) => a[0] is null or Null ? new JsObject(ObjectPrototype) : Runtime.ToObject(a[0]));
        static IEnumerable<object> KeysOf(object? value)
        {
            var o = Runtime.ToObject(value);
            return o.OwnKeys().Where(k => k is string && o.IsEnumerable(k));
        }

        Method(type, "keys", 1, (_, a) => Array(KeysOf(a[0])));
        Method(type, "values", 1, (_, a) => Array(KeysOf(a[0]).Select(k => Runtime.ToObject(a[0]).Get(k))));
        Method(type, "entries", 1, (_, a) => Array(KeysOf(a[0]).Select(k => Array(k, Runtime.ToObject(a[0]).Get(k)))));
        Method(type, "assign", 2, (_, a) =>
        {
            var target = Runtime.ToObject(a[0]);
            for (var i = 1; i < a.Count; i++)
            {
                if (a[i] is not (null or Null) && Runtime.ToObject(a[i]) is var from)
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
        Method(type, "create", 2, (_, a) =>
        {
            var o = new JsObject(a[0] is JsObject or Null ? a[0] as JsObject : throw Runtime.TypeError($"Object prototype may only be an Object or null: {Runtime.ToStr(a[0])}"));
            return a[1] is JsObject properties ? DefineAll(o, properties) : o;
        });
        static object? DefineAll(JsObject o, JsObject properties)
        {
            foreach (var key in properties.OwnKeys().Where(properties.IsEnumerable))
            {
                DefineProperty(o, key, properties.Get(key));
            }

            return o;
        }

        Method(type, "getPrototypeOf", 1, (_, a) => Runtime.ToObject(a[0]).Proto ?? (object)Null.Value);
        Method(type, "setPrototypeOf", 2, (_, a) =>
        {
            if (a[0] is JsObject o)
            {
                o.Proto = a[1] as JsObject;
            }

            return a[0];
        });
        Method(type, "defineProperty", 3, (_, a) =>
        {
            DefineProperty(a[0] as JsObject ?? throw Runtime.TypeError("Object.defineProperty called on non-object"), Runtime.ToKey(a[1]), a[2]);
            return a[0];
        });
        Method(type, "defineProperties", 2, (_, a) => DefineAll((JsObject)a[0]!, Runtime.ToObject(a[1])));
        Method(type, "getOwnPropertyNames", 1, (_, a) =>
        {
            var o = Runtime.ToObject(a[0]);
            return Array(o is JsArray or JsWrapper { Value: string } ? o.OwnKeys().Where(k => k is string).Append("length") : o.OwnKeys().Where(k => k is string));
        });
        Method(type, "getOwnPropertySymbols", 1, (_, a) => Array(Runtime.ToObject(a[0]).OwnKeys().Where(k => k is JsSymbol)));
        Method(type, "getOwnPropertyDescriptor", 2, (_, a) => DescriptorOf(Runtime.ToObject(a[0]), Runtime.ToKey(a[1])));
        Method(type, "getOwnPropertyDescriptors", 1, (_, a) =>
        {
            var (from, all) = (Runtime.ToObject(a[0]), new JsObject(ObjectPrototype));
            foreach (var key in from.OwnKeys())
            {
                all.Define(key, DescriptorOf(from, key));
            }

            return all;
        });
        Method(type, "hasOwn", 2, (_, a) => Runtime.Box(Runtime.ToObject(a[0]).TryGetOwn(Runtime.ToKey(a[1]), out object? _, out P _)));
        Method(type, "is", 2, (_, a) => Runtime.Box(Runtime.SameValueZero(a[0], a[1]) && !(a[0] is 0.0 && double.IsNegative((double)a[0]!) != double.IsNegative((double)a[1]!))));
        Method(type, "freeze", 1, (_, a) => Lock(a[0], isFrozen: true));
        Method(type, "seal", 1, (_, a) => Lock(a[0], isFrozen: false));
        Method(type, "preventExtensions", 1, (_, a) =>
        {
            if (a[0] is JsObject o)
            {
                o.IsFixed = true;
            }

            return a[0];
        });
        Method(type, "isExtensible", 1, (_, a) => Runtime.Box(a[0] is JsObject { IsFixed: false }));
        Method(type, "isFrozen", 1, (_, a) => Runtime.Box(IsLocked(a[0], P.Configurable | P.Writable)));
        Method(type, "isSealed", 1, (_, a) => Runtime.Box(IsLocked(a[0], P.Configurable)));
        static bool IsLocked(object? value, P flags) => value is not JsObject o || o.IsFixed && o.OwnKeys().TrueForAll(k => o.TryGetOwn(k, out object? _, out P f) && (f & flags) == 0);
        Method(type, "fromEntries", 1, (_, a) =>
        {
            var o = new JsObject(ObjectPrototype);
            for (var steps = Runtime.Iterate(a[0]); steps.MoveNext();)
            {
                o.Define(Runtime.ToKey(Runtime.GetIndex(steps.Current, 0)), Runtime.GetIndex(steps.Current, 1));
            }

            return o;
        });
        Method(type, "groupBy", 2, (_, a) =>
        {
            var groups = new JsObject(null);
            var i = 0;
            for (var steps = Runtime.Iterate(a[0]); steps.MoveNext();)
            {
                var key = Runtime.ToKey(Runtime.Call(a[1], null, steps.Current, Runtime.Box(i++)));
                if (groups.Get(key) is not JsArray group)
                {
                    groups.Define(key, group = Array());
                }

                group.Push(steps.Current);
            }

            return groups;
        });

        Method(ObjectPrototype, "hasOwnProperty", 1, (self, a) => Runtime.Box(Runtime.ToObject(self).TryGetOwn(Runtime.ToKey(a[0]), out _, out _)));
        Method(ObjectPrototype, "isPrototypeOf", 1, (self, a) =>
        {
            for (var o = (a[0] as JsObject)?.Proto; o is not null; o = o.Proto)
            {
                if (ReferenceEquals(o, self))
                {
                    return Runtime.True;
                }
            }

            return Runtime.False;
        });
        Method(ObjectPrototype, "propertyIsEnumerable", 1, (self, a) => Runtime.Box(Runtime.ToObject(self).IsEnumerable(Runtime.ToKey(a[0]))));
        Method(ObjectPrototype, "valueOf", 0, (self, _) => Runtime.ToObject(self));
        Method(ObjectPrototype, "toLocaleString", 0, (self, _) => Runtime.ToStr(self));
        Method(ObjectPrototype, "toString", 0, (self, _) => self switch
        {
            null => "[object Undefined]",
            Null => "[object Null]",
            _ => $"[object {(Runtime.Get(self, JsSymbol.ToStringTag) as string ?? Runtime.ToObject(self).Class)}]",
        });
        ObjectPrototype.Define("__proto__", new Accessor(
            Function("get __proto__", 0, (self, _) => Runtime.ToObject(self).Proto ?? (object)Null.Value),
            Function("set __proto__", 1, (self, a) =>
            {
                if (self is JsObject o && a[0] is JsObject or Null)
                {
                    ((JsObject)self!).Proto = a[0] as JsObject;
                }

                return null;
            })), P.Configurable | P.Accessor);
    }

    // Function

    private unsafe void AddFunction()
    {
        Constructor("Function", 1, FunctionPrototype, (_, _) => Runtime.NotSupported("Making functions of text"), (_, _) => (JsObject)Runtime.NotSupported("Making functions of text")!);
        FunctionPrototype.Define("call", new CallFunction(this, isApply: false), P.Hidden);
        FunctionPrototype.Define("apply", new CallFunction(this, isApply: true), P.Hidden);
        Method(FunctionPrototype, "bind", 1, (self, a) =>
        {
            var target = self as JsFunction ?? (self as BoundFunction)?.Target ?? throw Runtime.TypeError("Bind must be called on a function");
            return self is BoundFunction before ? new BoundFunction(this, target, before.Self, [.. before.First, .. a.ToArray(1)]) : new BoundFunction(this, target, a[0], a.ToArray(1));
        });
        Method(FunctionPrototype, "toString", 0, (self, _) => $"function {(self as JsFunction)?.Info.Name}() {{ [native code] }}");
        Method(FunctionPrototype, JsSymbol.HasInstance, "[Symbol.hasInstance]", 1, (self, a) =>
        {
            var prototype = Runtime.Get(self is BoundFunction bound ? bound.Target : self, "prototype");
            for (var o = (a[0] as JsObject)?.Proto; o is not null; o = o.Proto)
            {
                if (ReferenceEquals(o, prototype))
                {
                    return Runtime.True;
                }
            }

            return Runtime.False;
        });
    }

    /// <summary>Whether a class says itself what belongs to it.</summary>
    internal bool HasOwnInstanceCheck(JsObject type) => !ReferenceEquals(type.Get(JsSymbol.HasInstance), FunctionPrototype.Get(JsSymbol.HasInstance));

    // Errors

    private void AddErrors()
    {
        NativeFunction Add(string name, JsObject prototype, JsObject? parent = null)
        {
            JsObject Make(Args a)
            {
                object? errors = null;
                if (prototype == AggregateErrorPrototype)
                {
                    errors = Array(ToList(a[0]));
                    a = new(2, a[1], a[2], null, null);
                }

                var error = new JsError(prototype);
                var message = a[0] is null ? "" : Runtime.ToStr(a[0]);
                error.Add("stack", message.Length == 0 ? $"{name}\n    at the server" : $"{name}: {message}\n    at the server", P.Hidden);
                if (a[0] is not null)
                {
                    error.Add("message", message, P.Hidden);
                }

                if (a[1] is JsObject options && options.Has("cause"))
                {
                    error.Add("cause", options.Get("cause"), P.Hidden);
                }

                if (errors is not null)
                {
                    error.Add("errors", errors, P.Hidden);
                }

                return error;
            }

            var type = Constructor(name, 1, prototype, (_, a) => Make(a), (_, a) => Make(a));
            type.Proto = parent ?? type.Proto;
            prototype.Define("name", name, P.Hidden);
            prototype.Define("message", "", P.Hidden);
            return type;
        }

        var error = Add("Error", ErrorPrototype);
        Method(error, "captureStackTrace", 1, (_, _) => null);
        Method(ErrorPrototype, "toString", 0, (self, _) =>
        {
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
    }

    // Symbol

    private void AddSymbol()
    {
        var known = new Dictionary<string, JsSymbol>();
        var type = Constructor("Symbol", 0, SymbolPrototype, (_, a) => new JsSymbol(a[0] is null ? null : Runtime.ToStr(a[0])), (_, _) => throw Runtime.TypeError("Symbol is not a constructor"));
        Method(type, "for", 1, (_, a) => known.TryGetValue(Runtime.ToStr(a[0]), out var symbol) ? symbol : known[Runtime.ToStr(a[0])] = new(Runtime.ToStr(a[0])));
        Method(type, "keyFor", 1, (_, a) => a[0] is JsSymbol { Description: { } name } symbol && known.TryGetValue(name, out var other) && other == symbol ? name : null);
        foreach (var symbol in (ReadOnlySpan<JsSymbol>)[JsSymbol.Iterator, JsSymbol.AsyncIterator, JsSymbol.HasInstance, JsSymbol.ToPrimitive, JsSymbol.ToStringTag, JsSymbol.Species,
            JsSymbol.IsConcatSpreadable, JsSymbol.Unscopables, JsSymbol.Match, JsSymbol.MatchAll, JsSymbol.Replace, JsSymbol.Search, JsSymbol.Split])
        {
            type.Define(symbol.Description!["Symbol.".Length..], symbol, P.None);
        }

        Method(SymbolPrototype, "toString", 0, (self, _) => ((JsSymbol)Unwrap(self)!).ToString());
        Method(SymbolPrototype, "valueOf", 0, (self, _) => Unwrap(self));
        Getter(SymbolPrototype, "description", (self, _) => ((JsSymbol)Unwrap(self)!).Description);
        SymbolPrototype.Define(JsSymbol.ToStringTag, "Symbol", P.Configurable);
        Method(BigIntPrototype, "toString", 0, (self, _) => Runtime.ToStr(Unwrap(self)));
        Constructor("BigInt", 1, BigIntPrototype, (_, a) => new System.Numerics.BigInteger(Runtime.ToNumber(a[0])), (_, _) => throw Runtime.TypeError("BigInt is not a constructor"));
    }

    private static object? Unwrap(object? value) => value is JsWrapper wrapper ? wrapper.Value : value;

    // Numbers

    private void AddNumbers()
    {
        static double Convert(Args a) => a.Count == 0 ? 0 : a[0] is System.Numerics.BigInteger big ? (double)big : Runtime.ToNumber(a[0]);
        var number = Constructor("Number", 1, NumberPrototype, (_, a) => Runtime.Box(Convert(a)), (_, a) => new JsWrapper(NumberPrototype, Convert(a)));
        foreach (var (name, value) in (ReadOnlySpan<(string, double)>)[("MAX_SAFE_INTEGER", 9007199254740991), ("MIN_SAFE_INTEGER", -9007199254740991), ("MAX_VALUE", double.MaxValue),
            ("MIN_VALUE", double.Epsilon), ("EPSILON", Math.Pow(2, -52)), ("POSITIVE_INFINITY", double.PositiveInfinity), ("NEGATIVE_INFINITY", double.NegativeInfinity), ("NaN", double.NaN)])
        {
            number.Define(name, Runtime.Box(value), P.None);
        }

        Method(number, "isFinite", 1, (_, a) => Runtime.Box(a[0] is double d && double.IsFinite(d)));
        Method(number, "isNaN", 1, (_, a) => Runtime.Box(a[0] is double d && double.IsNaN(d)));
        Method(number, "isInteger", 1, (_, a) => Runtime.Box(a[0] is double d && double.IsInteger(d)));
        Method(number, "isSafeInteger", 1, (_, a) => Runtime.Box(a[0] is double d && double.IsInteger(d) && Math.Abs(d) <= 9007199254740991));
        static double Self(object? self) => Unwrap(self) is double d ? d : throw Runtime.TypeError("This method requires that 'this' be a Number");
        Method(NumberPrototype, "valueOf", 0, (self, _) => Self(self));
        Method(NumberPrototype, "toString", 1, (self, a) => a[0] is null ? Runtime.ToStr(Self(self)) : ToRadix(Self(self), (int)Runtime.ToInteger(a[0])));
        Method(NumberPrototype, "toLocaleString", 0, (self, a) => Self(self).ToString("#,##0.###", CultureOf(a[0])));
        Method(NumberPrototype, "toFixed", 1, (self, a) =>
        {
            var (value, digits) = (Self(self), Runtime.ToInteger(a[0]));
            return digits is < 0 or > 100 ? throw Runtime.RangeError("toFixed() digits argument must be between 0 and 100")
                : !double.IsFinite(value) || Math.Abs(value) >= 1e21 ? Runtime.ToStr(value)
                : ToFixed(value, (int)digits);
        });
        Method(NumberPrototype, "toPrecision", 1, (self, a) =>
        {
            if (a[0] is null || !double.IsFinite(Self(self)))
            {
                return Runtime.ToStr(Self(self));
            }

            var precision = (int)Runtime.ToInteger(a[0]);
            var text = Self(self).ToString($"E{precision - 1}", CultureInfo.InvariantCulture);
            var e = int.Parse(text[(text.IndexOf('E') + 1)..], CultureInfo.InvariantCulture);
            return e < -6 || e >= precision ? $"{text[..text.IndexOf('E')]}e{(e < 0 ? "-" : "+")}{Math.Abs(e)}" : Self(self).ToString($"F{Math.Max(0, precision - 1 - e)}", CultureInfo.InvariantCulture);
        });

        var boolean = Constructor("Boolean", 1, BooleanPrototype, (_, a) => Runtime.Box(Runtime.Truthy(a[0])), (_, a) => new JsWrapper(BooleanPrototype, Runtime.Box(Runtime.Truthy(a[0]))));
        Method(BooleanPrototype, "valueOf", 0, (self, _) => Unwrap(self));
        Method(BooleanPrototype, "toString", 0, (self, _) => Runtime.ToStr(Unwrap(self)));

        Method(Global, "isNaN", 1, (_, a) => Runtime.Box(double.IsNaN(Runtime.ToNumber(a[0]))));
        Method(Global, "isFinite", 1, (_, a) => Runtime.Box(double.IsFinite(Runtime.ToNumber(a[0]))));
        Method(Global, "parseFloat", 1, (_, a) => Runtime.Box(ParseFloat(Runtime.ToStr(a[0]))));
        Method(Global, "parseInt", 2, (_, a) => Runtime.Box(ParseInt(Runtime.ToStr(a[0]), Runtime.ToInt32(a[1]))));
        number.Define("parseFloat", Global.Get("parseFloat"), P.Hidden);
        number.Define("parseInt", Global.Get("parseInt"), P.Hidden);
        foreach (var (name, value) in (ReadOnlySpan<(string, object?)>)[("undefined", null), ("NaN", double.NaN), ("Infinity", double.PositiveInfinity)])
        {
            Global.Define(name, value, P.None);
        }

        var math = new JsObject(ObjectPrototype);
        Global.Define("Math", math, P.Hidden);
        math.Define(JsSymbol.ToStringTag, "Math", P.Configurable);
        foreach (var (name, value) in (ReadOnlySpan<(string, double)>)[("PI", Math.PI), ("E", Math.E), ("LN2", Math.Log(2)), ("LN10", Math.Log(10)), ("LOG2E", 1 / Math.Log(2)), ("LOG10E", 1 / Math.Log(10)),
            ("SQRT2", Math.Sqrt(2)), ("SQRT1_2", Math.Sqrt(0.5))])
        {
            math.Define(name, value, P.None);
        }

        foreach (var (name, code) in (ReadOnlySpan<(string, Func<double, double>)>)[("abs", Math.Abs), ("ceil", Math.Ceiling), ("floor", Math.Floor), ("trunc", Math.Truncate), ("sqrt", Math.Sqrt), ("cbrt", Math.Cbrt),
            ("exp", Math.Exp), ("expm1", x => Math.Abs(x) < 1e-5 ? x + x * x / 2 : Math.Exp(x) - 1), ("log", Math.Log), ("log2", Math.Log2), ("log10", Math.Log10), ("log1p", x => Math.Abs(x) < 1e-5 ? x - x * x / 2 : Math.Log(1 + x)),
            ("sin", Math.Sin), ("cos", Math.Cos), ("tan", Math.Tan), ("asin", Math.Asin), ("acos", Math.Acos), ("atan", Math.Atan), ("sinh", Math.Sinh), ("cosh", Math.Cosh), ("tanh", Math.Tanh),
            ("sign", x => double.IsNaN(x) ? x : x == 0 ? x : Math.Sign(x)), ("fround", x => (float)x), ("clz32", x => System.Numerics.BitOperations.LeadingZeroCount((uint)Runtime.ToInt32(x))),
            ("round", x => double.IsInteger(x) || !double.IsFinite(x) ? x : Math.Floor(x + 0.5) is var r && r == 0 && x < 0 ? -0.0 : r)])
        {
            Method(math, name, 1, (_, a) => Runtime.Box(code(Runtime.ToNumber(a[0]))));
        }

        Method(math, "atan2", 2, (_, a) => Runtime.Box(Math.Atan2(Runtime.ToNumber(a[0]), Runtime.ToNumber(a[1]))));
        Method(math, "pow", 2, (_, a) => Runtime.Box(Runtime.Power(Runtime.ToNumber(a[0]), Runtime.ToNumber(a[1]))));
        Method(math, "imul", 2, (_, a) => Runtime.Box(Runtime.ToInt32(a[0]) * Runtime.ToInt32(a[1])));
        Method(math, "random", 0, (_, _) => Random.Shared.NextDouble());
        Method(math, "hypot", 2, (_, a) => Runtime.Box(Math.Sqrt(a.ToArray().Sum(v => Runtime.ToNumber(v) * Runtime.ToNumber(v)))));
        Method(math, "max", 2, (_, a) => Best(a, double.NegativeInfinity, Math.Max));
        Method(math, "min", 2, (_, a) => Best(a, double.PositiveInfinity, Math.Min));
        static object? Best(Args a, double best, Func<double, double, double> choose)
        {
            for (var i = 0; i < a.Count; i++)
            {
                best = choose(best, Runtime.ToNumber(a[i]));
            }

            return Runtime.Box(best);
        }
    }

    // Halves go up, but most numbers that look like halves are a little more or less, so it has to be exact.
    private static string ToFixed(double value, int digits)
    {
        var bits = BitConverter.DoubleToInt64Bits(Math.Abs(value));
        var exponent = (int)(bits >> 52);
        var whole = new System.Numerics.BigInteger((bits & 0xfffffffffffff) | (exponent == 0 ? 0 : 1L << 52)) * System.Numerics.BigInteger.Pow(10, digits);
        exponent = Math.Max(1, exponent) - 1075;
        whole = exponent >= 0 ? whole << exponent : ((whole << 1) + (System.Numerics.BigInteger.One << -exponent)) >> (1 - exponent);
        var text = whole.ToString(CultureInfo.InvariantCulture).PadLeft(digits + 1, '0');
        return (value < 0 ? "-" : "") + (digits == 0 ? text : $"{text[..^digits]}.{text[^digits..]}");
    }

    private static string ToRadix(double value, int radix)
    {
        if (radix is < 2 or > 36)
        {
            throw Runtime.RangeError("toString() radix must be between 2 and 36");
        }

        if (radix == 10 || !double.IsFinite(value))
        {
            return Runtime.ToStr(value);
        }

        const string Digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        var (whole, part) = (Math.Truncate(Math.Abs(value)), Math.Abs(value) % 1);
        var text = new StringBuilder();
        do
        {
            text.Insert(0, Digits[(int)(whole % radix)]);
            whole = Math.Floor(whole / radix);
        }
        while (whole > 0);

        if (part > 0)
        {
            text.Append('.');
            var delta = Math.Max(0.5 * (Math.BitIncrement(Math.Abs(value)) - Math.Abs(value)), double.Epsilon);
            do
            {
                part *= radix;
                delta *= radix;
                var digit = (int)part;
                part -= digit;
                if (part > 0.5 && part + delta > 1)
                {
                    digit++;
                    part = 0;
                }

                text.Append(Digits[Math.Min(digit, radix - 1)]);
            }
            while (part >= delta);
        }

        return (value < 0 ? "-" : "") + text;
    }

    private static double ParseFloat(string text)
    {
        text = text.TrimStart(Runtime.Whitespace.ToCharArray());
        var end = 0;
        if (end < text.Length && text[end] is '+' or '-')
        {
            end++;
        }

        if (text.AsSpan(end).StartsWith("Infinity"))
        {
            return text[0] == '-' ? double.NegativeInfinity : double.PositiveInfinity;
        }

        bool Digits()
        {
            var from = end;
            while (end < text.Length && char.IsAsciiDigit(text[end]))
            {
                end++;
            }

            return end > from;
        }

        var hasDigits = Digits();
        if (end < text.Length && text[end] == '.')
        {
            end++;
            hasDigits |= Digits();
        }

        if (!hasDigits)
        {
            return double.NaN;
        }

        var last = end;
        if (end < text.Length && text[end] is 'e' or 'E')
        {
            end++;
            if (end < text.Length && text[end] is '+' or '-')
            {
                end++;
            }

            last = Digits() ? end : last;
        }

        return Runtime.ParseNumber(text[..last]);
    }

    private static double ParseInt(string text, int radix)
    {
        var rest = text.AsSpan().TrimStart(Runtime.Whitespace);
        var isNegative = rest.StartsWith("-");
        if (isNegative || rest.StartsWith("+"))
        {
            rest = rest[1..];
        }

        if (radix is 0 or 16 && rest.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            rest = rest[2..];
            radix = 16;
        }

        radix = radix == 0 ? 10 : radix;
        double value = 0;
        var count = 0;
        foreach (var c in rest)
        {
            var digit = Runtime.DigitOf(c);
            if (digit >= radix)
            {
                break;
            }

            value = value * radix + digit;
            count++;
        }

        return count == 0 || radix is < 2 or > 36 ? double.NaN : isNegative ? -value : value;
    }

    private static CultureInfo CultureOf(object? language)
    {
        try
        {
            return language is string { Length: > 0 } name ? CultureInfo.GetCultureInfo(name) : CultureInfo.GetCultureInfo("en-US");
        }
        catch (CultureNotFoundException)
        {
            throw Runtime.RangeError($"Incorrect locale information provided");
        }
    }

    // Reflect and Proxy

    private void AddReflect()
    {
        var reflect = new JsObject(ObjectPrototype);
        Global.Define("Reflect", reflect, P.Hidden);
        Method(reflect, "get", 2, (_, a) => ((JsObject)a[0]!).Get(Runtime.ToKey(a[1]), a.Count > 2 ? a[2] : a[0]));
        Method(reflect, "set", 3, (_, a) => Runtime.Box(((JsObject)a[0]!).TrySet(Runtime.ToKey(a[1]), a[2])));
        Method(reflect, "has", 2, (_, a) => Runtime.Box(((JsObject)a[0]!).Has(Runtime.ToKey(a[1]))));
        Method(reflect, "ownKeys", 1, (_, a) => Array(((JsObject)a[0]!).OwnKeys()));
        Method(reflect, "getPrototypeOf", 1, (_, a) => ((JsObject)a[0]!).Proto ?? (object)Null.Value);
        Method(reflect, "setPrototypeOf", 2, (_, a) =>
        {
            ((JsObject)a[0]!).Proto = a[1] as JsObject;
            return Runtime.True;
        });
        Method(reflect, "deleteProperty", 2, (_, a) => Runtime.Box(((JsObject)a[0]!).Delete(Runtime.ToKey(a[1]))));
        Method(reflect, "getOwnPropertyDescriptor", 2, (_, a) => DescriptorOf((JsObject)a[0]!, Runtime.ToKey(a[1])));
        Method(reflect, "defineProperty", 3, (_, a) =>
        {
            DefineProperty((JsObject)a[0]!, Runtime.ToKey(a[1]), a[2]);
            return Runtime.True;
        });
        Method(reflect, "apply", 3, (_, a) => Runtime.CallWith(a[0], a[1], ListOf(a[2])));
        Method(reflect, "construct", 2, (_, a) => Runtime.Construct(a[0], (a.Count > 2 ? a[2] : a[0]) as JsFunction, ListOf(a[1])));
        Constructor("Proxy", 2, new(ObjectPrototype), null, (_, a) =>
            a[0] is JsObject target && a[1] is JsObject handler ? new JsProxy(target, handler) : throw Runtime.TypeError("Cannot create proxy with a non-object as target or handler"));
    }

    /// <summary>The values of an array, or of something that looks like one.</summary>
    internal static object?[] ListOf(object? value)
    {
        switch (value)
        {
            case null or Null:
                return [];
            case JsArray array:
                return array.Values.ToArray();
            case string text:
                return [.. text.Select(Runtime.CharText)];
        }

        var o = Runtime.ToObject(value);
        var list = new object?[Runtime.ToLength(Runtime.Box(Math.Max(0, Runtime.ToInteger(o.Get("length")))), "Invalid array length")];
        for (var i = 0; i < list.Length; i++)
        {
            list[i] = o.Get(Runtime.ToStr(i));
        }

        return list;
    }

    // Uint8Array, as far as text needs it

    private void AddBytes()
    {
        var type = Constructor("Uint8Array", 1, BytesPrototype, null, (_, a) => new JsBytes(BytesPrototype,
            a[0] is JsObject from ? [.. ListOf(from).Select(v => (byte)Runtime.ToInt32(v))] : new byte[Runtime.ToLength(a[0] ?? 0.0, "Invalid typed array length")]));
        Method(type, "from", 1, (_, a) => new JsBytes(BytesPrototype,
            [.. (a[0] is JsObject o && o.Get(JsSymbol.Iterator) is null ? ListOf(o).ToList() : ToList(a[0])).Select((v, i) => (byte)Runtime.ToInt32(a[1] is null ? v : Runtime.Call(a[1], null, v, Runtime.Box(i))))]));
        Method(BytesPrototype, JsSymbol.Iterator, "values", 0, (self, _) => Steps(((JsBytes)self!).Bytes.Select(b => Runtime.Box(b))));
        Constructor("ArrayBuffer", 1, new(ObjectPrototype), null, (_, _) => (JsObject)Runtime.NotSupported("ArrayBuffer")!);
    }

    internal static List<object?> ToList(object? values)
    {
        var list = new List<object?>();
        for (var steps = Runtime.Iterate(values); steps.MoveNext();)
        {
            list.Add(steps.Current);
        }

        return list;
    }
}

/// <summary>f.call and f.apply, which are used so often that they go straight to the function.</summary>
internal sealed unsafe class CallFunction(Realm realm, bool isApply)
    : JsFunction(realm, new(isApply ? "apply" : "call", isApply ? 2 : 1, FunctionFlags.None), null, isApply
        ? (nint)(delegate*<JsFunction, object?, int, object?, object?, object?, object?[]?, object?>)&Apply
        : (nint)(delegate*<JsFunction, object?, int, object?, object?, object?, object?[]?, object?>)&Call)
{
    private static object? Call(JsFunction self, object? function, int count, object? a, object? b, object? c, object?[]? more) =>
        Runtime.Call(function, a, Math.Max(0, count - 1), b, c, more is null ? null : more[0], more is { Length: > 1 } ? more[1..] : null);

    private static object? Apply(JsFunction self, object? function, int count, object? a, object? b, object? c, object?[]? more) =>
        Runtime.CallWith(function, a, Realm.ListOf(b));
}
