namespace Pageside.Engine;

/// <summary>An object that asks a handler what to do. What the handler answers has to make sense, so that others can trust what they know about objects.</summary>
public sealed class JsProxy : JsObject
{
    private static readonly Shape s_root = Shape.NewRoot();

    private JsObject? _target, _handler;

    public JsProxy(JsObject target, JsObject handler)
        : base(null, s_root)
    {
        (_target, _handler) = (target, handler);
        IsCallable = Runtime.IsCallable(target);
        IsConstructor = Runtime.IsConstructor(target);
    }

    public JsObject Target => _target ?? throw Runtime.TypeError("Cannot perform an operation on a proxy that has been revoked");

    public bool IsCallable { get; }

    public bool IsConstructor { get; }

    internal override bool IsSpecial => true;

    public override string Class => Runtime.IsArray(this) ? "Array" : IsCallable ? "Function" : "Object";

    internal void Revoke() => (_target, _handler) = (null, null);

    private object? Trap(string name)
    {
        Runtime.EnsureStack();
        var trap = (_handler ?? throw Runtime.TypeError($"Cannot perform '{name}' on a proxy that has been revoked")).Get(name);
        return Runtime.IsNullish(trap) ? null : Runtime.IsCallable(trap) ? trap : throw Runtime.TypeError($"{Runtime.Describe(trap)} returned for property '{name}' of object '#<Object>' is not a function");
    }

    private static JsException Wrong(string name, object? key = null) =>
        Runtime.TypeError($"'{name}' on proxy: trap returned something that the target doesn't allow{(key is null ? "" : $" for property '{Runtime.KeyText(key)}'")}");

    private object? Ask(object trap, params ReadOnlySpan<object?> arguments) => Runtime.CallWith(trap, _handler, arguments);

    private static bool IsPrivate(object key) => key is JsSymbol { IsPrivate: true };

    public override JsObject? GetProto()
    {
        var target = Target;
        if (Trap("getPrototypeOf") is not { } trap)
        {
            return target.GetProto();
        }

        var answer = Ask(trap, target);
        if (answer is not (JsObject or Null) || !target.IsExtensible && !ReferenceEquals(answer as JsObject, target.GetProto()))
        {
            throw Wrong("getPrototypeOf");
        }

        return answer as JsObject;
    }

    public override bool SetProto(JsObject? proto)
    {
        var target = Target;
        if (Trap("setPrototypeOf") is not { } trap)
        {
            return target.SetProto(proto);
        }

        if (!Runtime.Truthy(Ask(trap, target, proto ?? (object)Null.Value)))
        {
            return false;
        }

        return target.IsExtensible || ReferenceEquals(proto, target.GetProto()) ? true : throw Wrong("setPrototypeOf");
    }

    public override bool IsExtensible
    {
        get
        {
            if (Trap("isExtensible") is not { } trap)
            {
                return Target.IsExtensible;
            }

            var answer = Runtime.Truthy(Ask(trap, Target));
            return answer == Target.IsExtensible ? answer : throw Wrong("isExtensible");
        }
    }

    public override bool PreventExtensions()
    {
        var target = Target;
        if (Trap("preventExtensions") is not { } trap)
        {
            return target.PreventExtensions();
        }

        var answer = Runtime.Truthy(Ask(trap, target));
        return answer && target.IsExtensible ? throw Wrong("preventExtensions") : answer;
    }

    public override bool TryGetOwn(object key, out object? value, out P flags)
    {
        if (IsPrivate(key))
        {
            return base.TryGetOwn(key, out value, out flags);
        }

        var target = Target;
        if (Trap("getOwnPropertyDescriptor") is not { } trap)
        {
            return target.TryGetOwn(key, out value, out flags);
        }

        var answer = Ask(trap, target, key);
        var exists = target.TryGetOwn(key, out var targetValue, out var targetFlags);
        if (answer is null)
        {
            (value, flags) = (null, P.None);
            return exists && ((targetFlags & P.Configurable) == 0 || !target.IsExtensible) ? throw Wrong("getOwnPropertyDescriptor", key) : false;
        }

        if (answer is not JsObject from)
        {
            throw Wrong("getOwnPropertyDescriptor", key);
        }

        var isExtensible = target.IsExtensible;
        var (made, become) = Merge(null, P.None, Realm.ReadDescriptor(from));
        var wanted = (become & P.Accessor) != 0
            ? new Descriptor { Get = ((Accessor)made!).Get, Set = ((Accessor)made).Set, HasGet = true, HasSet = true, Flags = become, Given = P.Enumerable | P.Configurable }
            : Descriptor.Of(made, become);
        if (!CanDefine(exists, targetValue, targetFlags, wanted, isExtensible)
            || (become & P.Configurable) == 0 && (!exists || (targetFlags & P.Configurable) != 0 || (become & (P.Writable | P.Accessor)) == 0 && (targetFlags & P.Writable) != 0))
        {
            throw Wrong("getOwnPropertyDescriptor", key);
        }

        (value, flags) = (made, become);
        return true;
    }

    public override bool TryDefine(object key, in Descriptor wanted)
    {
        if (IsPrivate(key))
        {
            return base.TryDefine(key, wanted);
        }

        var target = Target;
        if (Trap("defineProperty") is not { } trap)
        {
            return target.TryDefine(key, wanted);
        }

        if (!Runtime.Truthy(Ask(trap, target, key, Realm.Current.DescriptorOf(wanted))))
        {
            return false;
        }

        var exists = target.TryGetOwn(key, out var value, out var flags);
        var isFixed = (wanted.Given & P.Configurable) != 0 && (wanted.Flags & P.Configurable) == 0;
        if (!exists ? !target.IsExtensible || isFixed
            : !CanDefine(true, value, flags, wanted, true) || isFixed && (flags & P.Configurable) != 0
                || (flags & (P.Accessor | P.Configurable | P.Writable)) == P.Writable && (wanted.Given & P.Writable) != 0 && (wanted.Flags & P.Writable) == 0)
        {
            throw Wrong("defineProperty", key);
        }

        return true;
    }

    public override void Define(object key, object? value, P flags = P.All)
    {
        if (IsPrivate(key))
        {
            base.Define(key, value, flags);
        }
        else if (!TryDefine(key, Descriptor.Of(value, flags)))
        {
            throw Runtime.TypeError($"'defineProperty' on proxy: trap returned falsish for property '{Runtime.KeyText(key)}'");
        }
    }

    public override bool Has(object key)
    {
        var target = Target;
        if (Trap("has") is not { } trap)
        {
            return target.Has(key);
        }

        var answer = Runtime.Truthy(Ask(trap, target, key));
        if (!answer && target.TryGetOwn(key, out _, out var flags) && ((flags & P.Configurable) == 0 || !target.IsExtensible))
        {
            throw Wrong("has", key);
        }

        return answer;
    }

    public override object? Get(object key, object? receiver)
    {
        var target = Target;
        if (Trap("get") is not { } trap)
        {
            return target.Get(key, receiver);
        }

        var answer = Ask(trap, target, key, receiver);
        if (target.TryGetOwn(key, out var value, out var flags) && (flags & P.Configurable) == 0
            && ((flags & P.Accessor) != 0 ? ((Accessor)value!).Get is null && answer is not null : (flags & P.Writable) == 0 && !Runtime.SameValue(answer, value)))
        {
            throw Wrong("get", key);
        }

        return answer;
    }

    public override bool TrySet(object key, object? value) => TrySet(key, value, this);

    public override bool TrySet(object key, object? value, object? receiver)
    {
        var target = Target;
        if (Trap("set") is not { } trap)
        {
            return target.TrySet(key, value, receiver);
        }

        if (!Runtime.Truthy(Ask(trap, target, key, value, receiver)))
        {
            return false;
        }

        if (target.TryGetOwn(key, out var current, out var flags) && (flags & P.Configurable) == 0
            && ((flags & P.Accessor) != 0 ? ((Accessor)current!).Set is null : (flags & P.Writable) == 0 && !Runtime.SameValue(value, current)))
        {
            throw Wrong("set", key);
        }

        return true;
    }

    public override bool Delete(object key)
    {
        var target = Target;
        if (Trap("deleteProperty") is not { } trap)
        {
            return target.Delete(key);
        }

        if (!Runtime.Truthy(Ask(trap, target, key)))
        {
            return false;
        }

        return target.TryGetOwn(key, out _, out var flags) && ((flags & P.Configurable) == 0 || !target.IsExtensible) ? throw Wrong("deleteProperty", key) : true;
    }

    public override List<object> OwnKeys()
    {
        var target = Target;
        if (Trap("ownKeys") is not { } trap)
        {
            return target.OwnKeys();
        }

        var answer = Ask(trap, target) as JsObject ?? throw Runtime.TypeError("CreateListFromArrayLike called on non-object");
        var keys = new List<object>();
        var seen = new HashSet<object>();
        foreach (var key in Realm.ListOf(answer))
        {
            keys.Add(key is string or JsSymbol && seen.Add(key) ? key : throw Wrong("ownKeys"));
        }

        var isExtensible = target.IsExtensible;
        foreach (var key in target.OwnKeys())
        {
            target.TryGetOwn(key, out _, out var flags);
            if (((flags & P.Configurable) == 0 || !isExtensible) && !seen.Remove(key))
            {
                throw Wrong("ownKeys", key);
            }
        }

        return isExtensible || seen.Count == 0 ? keys : throw Wrong("ownKeys");
    }

    internal object? Call(object? self, Args arguments) => Trap("apply") is { } trap
        ? Ask(trap, Target, self, Realm.Current.Array(arguments.ToArray()))
        : Runtime.CallWith(Target, self, arguments.ToArray());

    internal JsObject Construct(JsObject target, Args arguments) => Trap("construct") is { } trap
        ? Ask(trap, Target, Realm.Current.Array(arguments.ToArray()), target) as JsObject ?? throw Runtime.TypeError("proxy [[Construct]] must return an object")
        : Runtime.Construct(Target, ReferenceEquals(target, this) ? Target : target, arguments.ToArray());
}

public sealed partial class Realm
{
    private static JsObject ObjectIn(object? value, string method) => value as JsObject ?? throw Runtime.TypeError($"Reflect.{method} called on non-object");

    private void AddReflect()
    {
        var reflect = new JsObject(ObjectPrototype);
        Global.Define("Reflect", reflect, P.Hidden);
        Tag(reflect, "Reflect");
        void Add(string name, int length, Func<JsObject, Args, object?> code) => Method(reflect, name, length, (_, a) => code(ObjectIn(a[0], name), a));
        Add("get", 2, (o, a) => o.Get(Runtime.ToKey(a[1]), a.Count > 2 ? a[2] : o));
        Add("set", 3, (o, a) => Runtime.Box(o.TrySet(Runtime.ToKey(a[1]), a[2], a.Count > 3 ? a[3] : o)));
        Add("has", 2, (o, a) => Runtime.Box(o.Has(Runtime.ToKey(a[1]))));
        Add("ownKeys", 1, (o, _) => Array(o.OwnKeys()));
        Add("getPrototypeOf", 1, (o, _) => o.GetProto() ?? (object)Null.Value);
        Add("setPrototypeOf", 2, (o, a) => a[1] is JsObject or Null ? Runtime.Box(o.SetProto(a[1] as JsObject)) : throw Runtime.TypeError("Object prototype may only be an Object or null"));
        Add("isExtensible", 1, (o, _) => Runtime.Box(o.IsExtensible));
        Add("preventExtensions", 1, (o, _) => Runtime.Box(o.PreventExtensions()));
        Add("deleteProperty", 2, (o, a) => Runtime.Box(o.Delete(Runtime.ToKey(a[1]))));
        Add("getOwnPropertyDescriptor", 2, (o, a) => DescriptorOf(o, Runtime.ToKey(a[1])));
        Add("defineProperty", 3, (o, a) =>
        {
            var key = Runtime.ToKey(a[1]);
            return Runtime.Box(o.TryDefine(key, ReadDescriptor(a[2])));
        });
        Method(reflect, "apply", 3, (_, a) => Runtime.IsCallable(a[0])
            ? Runtime.CallWith(a[0], a[1], ListOf(a[2] as JsObject ?? throw Runtime.TypeError("CreateListFromArrayLike called on non-object")))
            : throw Runtime.TypeError($"{Runtime.Describe(a[0])} is not a function"));
        Method(reflect, "construct", 2, (_, a) =>
        {
            var target = a.Count > 2 ? a[2] : a[0];
            if (!Runtime.IsConstructor(a[0]) || !Runtime.IsConstructor(target))
            {
                throw Runtime.TypeError($"{Runtime.Describe(Runtime.IsConstructor(a[0]) ? target : a[0])} is not a constructor");
            }

            return Runtime.Construct(a[0], (JsObject)target!, ListOf(a[1] as JsObject ?? throw Runtime.TypeError("CreateListFromArrayLike called on non-object")));
        });

        static JsProxy Make(Args a) => a[0] is JsObject target && a[1] is JsObject handler
            ? new JsProxy(target, handler)
            : throw Runtime.TypeError("Cannot create proxy with a non-object as target or handler");
        var type = new NativeFunction(this, "Proxy", 2, (_, _) => throw Runtime.TypeError("Constructor Proxy requires 'new'"), (_, a) => Make(a));
        Global.Define("Proxy", type, P.Hidden);
        Method(type, "revocable", 2, (_, a) =>
        {
            var (proxy, result) = (Make(a), Runtime.NewObject(this));
            result.Add("proxy", proxy, P.All);
            result.Add("revoke", Function("", 0, (_, _) =>
            {
                proxy.Revoke();
                return null;
            }), P.All);
            return result;
        });
    }
}
