namespace Pageside.Engine;

/// <summary>What the arguments of a call are for a function in C#.</summary>
public readonly struct Args(int count, object? a, object? b, object? c, object?[]? more)
{
    internal readonly object? A = a, B = b, C = c;
    internal readonly object?[]? More = more;

    public int Count { get; } = count;

    public object? this[int index]
    {
        get
        {
            var value = index switch { 0 => A, 1 => B, 2 => C, _ => More is not null && index - 3 < More.Length ? More[index - 3] : null };
            return value is Rope rope ? rope.ToString() : value;
        }
    }

    public object?[] ToArray(int from = 0)
    {
        var all = Count > from ? new object?[Count - from] : [];
        for (var i = 0; i < all.Length; i++)
        {
            all[i] = this[i + from];
        }

        return all;
    }
}

public delegate object? NativeCode(object? self, Args args);

public delegate JsObject NativeConstruct(JsObject target, Args args);

[Flags]
public enum FunctionFlags
{
    None = 0,
    Arrow = 1,
    Method = 2,
    ClassConstructor = 4,
    Derived = 8,
    UsesNewTarget = 16,
    CanConstruct = 32,
    Async = 64,
    Generator = 128,
    UsesSuper = 256,
}

/// <summary>What all the functions from one place in the code have in common.</summary>
/// <param name="script">The number of the script that has the code.</param>
/// <param name="index">Which of the functions there it is. Nothing is the first.</param>
public sealed class FunctionInfo(string name, int length, FunctionFlags flags, int script = 0, int index = 0)
{
    /// <summary>How many bits the flags need.</summary>
    internal const int FlagBits = 9;

    public string Name { get; } = name;
    public int Length { get; } = length;
    public FunctionFlags Flags { get; } = flags;

    /// <summary>The script that has the code, if that leaves the memory when nobody has anything from it.</summary>
    internal Script? Script;

    /// <summary>What toString gives, when somebody has asked.</summary>
    internal string Text => field ??= Traces.TextOf(script, index) ?? Native;

    // It has to be right as code, which not all names are.
    private string Native => $"function {(Name.AsSpan().ContainsAny("#&`'+") ? "" : Name)}() {{ [native code] }}";
}

public unsafe class JsFunction : JsObject
{
    private static readonly Shape s_root = Shape.NewRoot();

    public readonly Realm Realm;
    public readonly FunctionInfo Info;

    /// <summary>The variables around it. The first is the variables around them.</summary>
    public readonly object?[]? Env;

    /// <summary>A method that is given the function, this, the number of arguments, the first three and the rest.</summary>
    public delegate*<JsFunction, object?, int, object?, object?, object?, object?[]?, object?> Code { get; internal set; }

    // What only classes and methods with super have. There are very many functions, so this isn't in all of them.
    private sealed class Parts
    {
        public JsObject? Home;
        public JsFunction? Fields;
        public List<(JsSymbol Key, JsFunction Method, int Kind)>? PrivateMethods;
    }

    private Parts? _parts;

    /// <summary>What super is for a method. Only one that uses it is told.</summary>
    public JsObject? Home
    {
        get => _parts?.Home;
        set
        {
            if ((Info.Flags & FunctionFlags.UsesSuper) != 0)
            {
                (_parts ??= new()).Home = value;
            }
        }
    }

    /// <summary>Gives a new object the fields of its class.</summary>
    public JsFunction? Fields
    {
        get => _parts?.Fields;
        set => (_parts ??= new()).Fields = value;
    }

    /// <summary>The methods of a class that are called with #.</summary>
    public List<(JsSymbol Key, JsFunction Method, int Kind)>? PrivateMethods
    {
        get => _parts?.PrivateMethods;
        set => (_parts ??= new()).PrivateMethods = value;
    }

    private bool _hasNames, _hasPrototype;

    public override bool TryDefine(object key, in Descriptor wanted)
    {
        PrepareFor(key);
        return base.TryDefine(key, wanted);
    }

    public JsFunction(Realm realm, FunctionInfo info, object?[]? env, nint code)
        : base(realm.PrototypeOf(info.Flags), s_root)
    {
        (Realm, Info, Env) = (realm, info, env);
        Code = (delegate*<JsFunction, object?, int, object?, object?, object?, object?[]?, object?>)code;
        _hasPrototype = (info.Flags & (FunctionFlags.CanConstruct | FunctionFlags.Generator)) == 0;
    }

    public override string Class => "Function";

    public virtual bool IsConstructor => (Info.Flags & FunctionFlags.CanConstruct) != 0;

    // These are only made when somebody asks for them, because most functions are only called.
    private void Prepare(object key)
    {
        if (!_hasNames && key is "name" or "length")
        {
            _hasNames = true;
            Add("length", Runtime.Box(Info.Length), P.Configurable);
            Add("name", Info.Name, P.Configurable);
        }
        else if (!_hasPrototype && key is "prototype")
        {
            _hasPrototype = true;
            if ((Info.Flags & FunctionFlags.Generator) != 0)
            {
                Add("prototype", new JsObject((Info.Flags & FunctionFlags.Async) != 0 ? Realm.AsyncGeneratorPrototype : Realm.GeneratorPrototype), P.Writable);
                return;
            }

            var prototype = new JsObject(Realm.ObjectPrototype);
            prototype.Add("constructor", this, P.Hidden);
            Add("prototype", prototype, P.Writable);
        }
    }

    // They come before what others add.
    private void PrepareFor(object key)
    {
        if ((!_hasNames || !_hasPrototype) && Shape.Find(key) < 0)
        {
            Prepare("name");
            Prepare("prototype");
        }
    }

    public void SetPrototype(JsObject prototype, P flags)
    {
        _hasPrototype = true;
        Define("prototype", prototype, flags);
    }

    public override bool TryGetOwn(object key, out object? value, out P flags)
    {
        Prepare(key);
        return base.TryGetOwn(key, out value, out flags);
    }

    public override bool TrySet(object key, object? value)
    {
        PrepareFor(key);
        return base.TrySet(key, value);
    }

    public override void Define(object key, object? value, P flags = P.All)
    {
        PrepareFor(key);
        base.Define(key, value, flags);
    }

    public override bool Delete(object key)
    {
        Prepare(key);
        return base.Delete(key);
    }

    public override List<object> OwnKeys()
    {
        Prepare("name");
        Prepare("prototype");
        return base.OwnKeys();
    }
}

/// <summary>A function that is written in C#.</summary>
public sealed unsafe class NativeFunction(Realm realm, string name, int length, NativeCode code, NativeConstruct? construct = null)
    : JsFunction(realm, new(name, length, FunctionFlags.None), null, (nint)(delegate*<JsFunction, object?, int, object?, object?, object?, object?[]?, object?>)&Run)
{
    public NativeCode Native { get; } = code;
    public NativeConstruct? Construct { get; } = construct;

    /// <summary>Whether it is push of an array.</summary>
    public bool IsPush { get; internal set; }

    /// <summary>Whether it is charCodeAt of a text.</summary>
    public bool IsCharCodeAt { get; internal set; }

    /// <summary>Whether the constructor itself finds the prototype when a class extends the type. Otherwise it is set afterwards.</summary>
    public bool FindsPrototype { get; init; }

    public override bool IsConstructor => Construct is not null;

    internal static object? Run(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more)
    {
        // What is written in C# can come back to itself without any script in between.
        Runtime.EnsureStackFor(self);
        return ((NativeFunction)self).Native(@this is Rope rope ? rope.ToString() : @this, new(count, a, b, c, more));
    }
}

/// <summary>What bind gives.</summary>
public sealed unsafe class BoundFunction : JsFunction
{
    public BoundFunction(Realm realm, JsObject target, object? self, object?[] first, string name, double length)
        : base(realm, new(name, 0, FunctionFlags.None), null, (nint)(delegate*<JsFunction, object?, int, object?, object?, object?, object?[]?, object?>)&Run)
    {
        (Target, Self, First, Proto) = (target, self, first, target.GetProto());
        Define("length", Runtime.Box(length), P.Configurable);
    }

    public JsObject Target { get; }
    public object? Self { get; }
    public object?[] First { get; }

    public override bool IsConstructor => Runtime.IsConstructor(Target);

    private static object? Run(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more)
    {
        Runtime.EnsureStack();
        var bound = (BoundFunction)self;
        return bound.First.Length == 0
            ? Runtime.Call(bound.Target, bound.Self, count, a, b, c, more)
            : Runtime.CallWith(bound.Target, bound.Self, [.. bound.First, .. new Args(count, a, b, c, more).ToArray()]);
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
