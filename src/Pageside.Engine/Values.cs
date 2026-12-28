namespace Pageside.Engine;

// Values are ordinary .NET objects: undefined is null, numbers are boxed doubles, true and false are always the same two boxes,
// and text is string, or Rope while it grows.

/// <summary>The value null. Undefined is null in C#.</summary>
public sealed class Null
{
    public static readonly Null Value = new();

    private Null()
    {
    }

    public override string ToString() => "null";
}

public sealed class JsSymbol(string? description, bool isPrivate = false)
{
    public static readonly JsSymbol
        Iterator = new("Symbol.iterator"), AsyncIterator = new("Symbol.asyncIterator"), HasInstance = new("Symbol.hasInstance"),
        ToPrimitive = new("Symbol.toPrimitive"), ToStringTag = new("Symbol.toStringTag"), Species = new("Symbol.species"),
        IsConcatSpreadable = new("Symbol.isConcatSpreadable"), Unscopables = new("Symbol.unscopables"), Match = new("Symbol.match"),
        MatchAll = new("Symbol.matchAll"), Replace = new("Symbol.replace"), Search = new("Symbol.search"), Split = new("Symbol.split");

    public string? Description { get; } = description;

    /// <summary>Whether it is the key of a #field, which nobody can see.</summary>
    public bool IsPrivate { get; } = isPrivate;

    public override string ToString() => $"Symbol({Description})";
}

/// <summary>Text that was put together, but not copied yet. Without it, adding a little at a time would copy everything each time.</summary>
public sealed class Rope(object left, object right, int length)
{
    private object? _left = left, _right = right;
    private string? _text;

    public int Length { get; } = length;

    public override string ToString()
    {
        if (_text is null)
        {
            _text = string.Create(Length, this, static (to, rope) =>
            {
                var rest = new Stack<object>();
                rest.Push(rope);
                while (rest.TryPop(out var part))
                {
                    if (part is Rope { _text: null } inner)
                    {
                        rest.Push(inner._left!);
                        rest.Push(inner._right!);
                        continue;
                    }

                    var text = part as string ?? ((Rope)part)._text!;
                    text.CopyTo(to[(to.Length - text.Length)..]);
                    to = to[..^text.Length];
                }
            });
            _left = _right = null;
        }

        return _text;
    }
}

/// <summary>What a property lets others do.</summary>
[Flags]
public enum P : byte
{
    None = 0,
    Writable = 1,
    Enumerable = 2,
    Configurable = 4,
    Accessor = 8,
    Hidden = Writable | Configurable,
    All = Writable | Enumerable | Configurable,
}

public sealed class Accessor(object? get, object? set)
{
    public JsFunction? Get { get; } = get as JsFunction;
    public JsFunction? Set { get; } = set as JsFunction;
}

/// <summary>
/// The names of the properties of an object, and where their values are. Objects that got the same properties in the same order share it,
/// so code that has seen it once knows where to look the next time. It never changes: another set of names is another shape.
/// </summary>
public sealed class Shape
{
    private const int MaxShared = 128;

    private sealed class Table
    {
        public object?[] Keys = [];
        public P[] Flags = [];
        public Dictionary<object, int>? Places;
        public bool HasIndexes;
    }

    private readonly Shape? _parent;
    private readonly object? _key;
    private readonly P _flags;
    private Table? _table;
    private Shape? _next;
    private volatile Dictionary<(object, P), Shape>? _others;
    private object[]? _shown;

    private Shape(Shape? parent, object? key, P flags, int count, bool isOwned)
    {
        (_parent, _key, _flags, Count, IsOwned) = (parent, key, flags, count, isOwned);
    }

    public static Shape NewRoot() => new(null, null, P.None, 0, false);

    public static readonly Shape Empty = NewRoot();

    public int Count { get; }

    /// <summary>Whether it belongs to a single object, such as one that is used as a dictionary.</summary>
    public bool IsOwned { get; }

    private Table Names => _table ?? MakeTable();

    private Table MakeTable()
    {
        var table = new Table { Keys = new object?[Count], Flags = new P[Count] };
        for (var shape = this; shape._parent is not null; shape = shape._parent)
        {
            table.Keys[shape.Count - 1] = shape._key;
            table.Flags[shape.Count - 1] = shape._flags;
            table.HasIndexes |= shape._key is string name && JsObject.IsIndex(name, out _);
        }

        if (Count > 8)
        {
            table.Places = Index(table, Count);
        }

        Volatile.Write(ref _table, table);
        return table;
    }

    private static Dictionary<object, int> Index(Table table, int count)
    {
        var places = new Dictionary<object, int>(count);
        for (var i = 0; i < count; i++)
        {
            if (table.Keys[i] is { } key)
            {
                places[key] = i;
            }
        }

        return places;
    }

    public object? KeyAt(int place) => Names.Keys[place];

    public P FlagsAt(int place) => Names.Flags[place];

    public bool HasIndexes => Names.HasIndexes;

    /// <summary>The names that for in goes through, in the order that it does. Nobody may change the array.</summary>
    public object[] Shown => _shown ??= [.. JsObject.InOrder(this).Where(k => k is string && (FlagsAt(Find(k)) & P.Enumerable) != 0)];

    public int Find(object key)
    {
        if (Count == 0)
        {
            return -1;
        }

        var table = Names;
        if (table.Places is { } places)
        {
            return places.TryGetValue(key, out var place) ? place : -1;
        }

        var keys = table.Keys.AsSpan(0, Count);
        for (var i = 0; i < keys.Length; i++)
        {
            if (ReferenceEquals(keys[i], key))
            {
                return i;
            }
        }

        if (key is string name)
        {
            for (var i = 0; i < keys.Length; i++)
            {
                if (keys[i] is string other && other.Length == name.Length && other == name)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    public Shape Add(object key, P flags)
    {
        if (IsOwned || Count >= MaxShared)
        {
            var (from, table) = (Count, Own());
            if (from == table.Keys.Length)
            {
                Array.Resize(ref table.Keys, Math.Max(8, from * 2));
                Array.Resize(ref table.Flags, table.Keys.Length);
            }

            (table.Keys[from], table.Flags[from]) = (key, flags);
            table.HasIndexes |= key is string name && JsObject.IsIndex(name, out _);
            if (table.Places is not null)
            {
                table.Places[key] = from;
            }
            else if (from >= 8)
            {
                table.Places = Index(table, from + 1);
            }

            return new(null, null, P.None, from + 1, true) { _table = table };
        }

        if (_next is { } next && next._flags == flags && Equals(next._key, key))
        {
            return next;
        }

        if (_others is { } known && known.TryGetValue((key, flags), out var other))
        {
            return other;
        }

        lock (this)
        {
            if (_next is null)
            {
                return _next = new(this, key, flags, Count + 1, false);
            }

            // Others read it without a lock, so it is never changed.
            if (_others is null || !_others.TryGetValue((key, flags), out other))
            {
                other = new(this, key, flags, Count + 1, false);
                _others = new(_others ?? []) { [(key, flags)] = other };
            }

            return other;
        }
    }

    /// <summary>The same names, where one allows something else.</summary>
    public Shape With(int place, P flags)
    {
        var table = Own();
        table.Flags[place] = flags;
        return new(null, null, P.None, Count, true) { _table = table };
    }

    /// <summary>The same names in the same places, without one.</summary>
    public Shape Without(int place)
    {
        var table = Own();
        table.Places?.Remove(table.Keys[place]!);
        table.Keys[place] = null;
        return new(null, null, P.None, Count, true) { _table = table };
    }

    // The table of an owned shape moves on to the next one. Nobody has the shape before any more.
    private Table Own()
    {
        var table = Names;
        return IsOwned ? table : new()
        {
            Keys = table.Keys.AsSpan(0, Count).ToArray(), Flags = table.Flags.AsSpan(0, Count).ToArray(), HasIndexes = table.HasIndexes,
            Places = table.Places is null ? null : new(table.Places),
        };
    }
}

public class JsObject
{
    public Shape Shape;
    public object?[] Slots;
    public JsObject? Proto;
    public bool IsFixed;

    public JsObject(JsObject? proto)
        : this(proto, Shape.Empty)
    {
    }

    protected JsObject(JsObject? proto, Shape shape) => (Proto, Shape, Slots) = (proto, shape, []);

    public JsObject(JsObject? proto, Shape shape, object?[] slots) => (Proto, Shape, Slots) = (proto, shape, slots);

    public virtual string Class => "Object";

    /// <summary>Whether a key is the place in an array.</summary>
    public static bool IsIndex(string key, out int index)
    {
        index = 0;
        if (key.Length is 0 or > 9 || key[0] == '0' && key.Length > 1)
        {
            return false;
        }

        foreach (var c in key)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }

            index = index * 10 + c - '0';
        }

        return true;
    }

    public virtual bool TryGetOwn(object key, out object? value, out P flags)
    {
        var place = Shape.Find(key);
        if (place < 0)
        {
            (value, flags) = (null, P.None);
            return false;
        }

        (value, flags) = (Slots[place], Shape.FlagsAt(place));
        return true;
    }

    public object? Get(object key) => Get(key, this);

    public virtual object? Get(object key, object? receiver)
    {
        for (var o = this; o is not null; o = o.Proto)
        {
            if (o.TryGetOwn(key, out var value, out var flags))
            {
                return (flags & P.Accessor) == 0 ? value : ((Accessor)value!).Get is { } get ? Runtime.Call(get, receiver) : null;
            }

            if (o is JsProxy proxy)
            {
                return proxy.Get(key, receiver);
            }
        }

        return null;
    }

    public virtual bool Has(object key)
    {
        for (var o = this; o is not null; o = o.Proto)
        {
            if (o.TryGetOwn(key, out _, out _))
            {
                return true;
            }
        }

        return false;
    }

    public void Set(object key, object? value)
    {
        if (!TrySet(key, value))
        {
            throw Runtime.TypeError($"Cannot assign to read only property '{Runtime.KeyText(key)}' of object");
        }
    }

    /// <summary>Sets a property as = does. Answers no when it can't be changed.</summary>
    public virtual bool TrySet(object key, object? value)
    {
        var place = Shape.Find(key);
        if (place >= 0)
        {
            var flags = Shape.FlagsAt(place);
            if ((flags & P.Accessor) != 0)
            {
                return CallSetter(Slots[place], value);
            }

            if ((flags & P.Writable) == 0)
            {
                return false;
            }

            Slots[place] = value;
            return true;
        }

        for (var o = Proto; o is not null; o = o.Proto)
        {
            if (o.TryGetOwn(key, out var inherited, out var flags))
            {
                if ((flags & P.Accessor) != 0)
                {
                    return CallSetter(inherited, value);
                }

                if ((flags & P.Writable) == 0)
                {
                    return false;
                }

                break;
            }
        }

        if (IsFixed)
        {
            return false;
        }

        Add(key, value, P.All);
        return true;
    }

    private bool CallSetter(object? accessor, object? value)
    {
        Runtime.EnsureStack();
        if (((Accessor)accessor!).Set is not { } set)
        {
            return false;
        }

        Runtime.Call(set, this, value);
        return true;
    }

    public void Add(object key, object? value, P flags)
    {
        var place = Shape.Count;
        Shape = Shape.Add(key, flags);
        if (place >= Slots.Length)
        {
            Array.Resize(ref Slots, place < 4 ? 4 : place * 2);
        }

        Slots[place] = value;
    }

    /// <summary>Makes a property, or makes it into something else.</summary>
    public virtual void Define(object key, object? value, P flags = P.All)
    {
        var place = Shape.Find(key);
        if (place < 0)
        {
            Add(key, value, flags);
            return;
        }

        if (Shape.FlagsAt(place) != flags)
        {
            Shape = Shape.With(place, flags);
        }

        Slots[place] = value;
    }

    public virtual bool Delete(object key)
    {
        var place = Shape.Find(key);
        if (place < 0)
        {
            return true;
        }

        if ((Shape.FlagsAt(place) & P.Configurable) == 0)
        {
            return false;
        }

        Shape = Shape.Without(place);
        Slots[place] = null;
        return true;
    }

    /// <summary>The names of its own properties: numbers first, then in the order they came, and symbols last.</summary>
    public virtual List<object> OwnKeys()
    {
        var keys = new List<object>(Shape.Count);
        AddKeys(keys);
        return keys;
    }

    protected void AddKeys(List<object> keys) => AddKeys(Shape, keys);

    internal static List<object> InOrder(Shape shape)
    {
        var keys = new List<object>(shape.Count);
        AddKeys(shape, keys);
        return keys;
    }

    private static void AddKeys(Shape shape, List<object> keys)
    {
        var from = keys.Count;
        var hasSymbols = false;
        for (var i = 0; i < shape.Count; i++)
        {
            if (shape.KeyAt(i) is { } key and not JsSymbol { IsPrivate: true })
            {
                keys.Add(key);
                hasSymbols |= key is JsSymbol;
            }
        }

        if (hasSymbols || shape.HasIndexes)
        {
            var sorted = keys.Skip(from).Select((key, i) => key is string name ? IsIndex(name, out var index) ? (0, index, key) : (1, i, key) : (2, i, key))
                .OrderBy(k => (k.Item1, k.Item2)).Select(k => k.key).ToList();
            keys.RemoveRange(from, keys.Count - from);
            keys.AddRange(sorted);
        }
    }

    public bool IsEnumerable(object key) => TryGetOwn(key, out _, out var flags) && (flags & P.Enumerable) != 0;
}

public sealed class JsArray : JsObject
{
    private static readonly Shape s_root = Shape.NewRoot();

    public object?[] Items;
    public int Count;

    public JsArray(JsObject? proto, object?[] items)
        : this(proto, items, items.Length)
    {
    }

    public JsArray(JsObject? proto, object?[] items, int count)
        : base(proto, s_root) => (Items, Count) = (items, count);

    public override string Class => "Array";

    public ReadOnlySpan<object?> Values => Items.AsSpan(0, Count);

    public void Push(object? value)
    {
        if (Count == Items.Length)
        {
            Array.Resize(ref Items, Math.Max(4, Count * 2));
        }

        Items[Count++] = value;
    }

    public void SetAt(int index, object? value)
    {
        if (index >= Count)
        {
            if (IsFixed)
            {
                throw Runtime.TypeError("Cannot add property to an array that is not extensible");
            }

            SetCount(index + 1);
        }

        Items[index] = value;
    }

    public void SetCount(int count)
    {
        if (count > Items.Length)
        {
            Array.Resize(ref Items, Math.Max(count, Math.Min(Items.Length * 2, count + 1024 * 1024)));
        }
        else if (count < Count)
        {
            Array.Clear(Items, count, Count - count);
        }

        Count = count;
    }

    public override bool TryGetOwn(object key, out object? value, out P flags)
    {
        if (key is string name)
        {
            if (name == "length")
            {
                (value, flags) = (Runtime.Box(Count), P.Writable);
                return true;
            }

            if (IsIndex(name, out var index))
            {
                (value, flags) = index < Count ? (Items[index], P.All) : (null, P.None);
                return index < Count;
            }
        }

        return base.TryGetOwn(key, out value, out flags);
    }

    public override bool TrySet(object key, object? value)
    {
        if (key is string name)
        {
            if (name == "length")
            {
                SetCount(Runtime.ToLength(value, "Invalid array length"));
                return true;
            }

            if (IsIndex(name, out var index))
            {
                SetAt(index, value);
                return true;
            }
        }

        return base.TrySet(key, value);
    }

    public override void Define(object key, object? value, P flags = P.All)
    {
        if (key is not string name || name != "length" && !IsIndex(name, out _))
        {
            base.Define(key, value, flags);
        }
        else if ((flags & P.Accessor) != 0)
        {
            throw Runtime.TypeError("Accessors in arrays aren't supported");
        }
        else
        {
            TrySet(key, value);
        }
    }

    public override bool Delete(object key)
    {
        if (key is string name && IsIndex(name, out var index))
        {
            if (index < Count)
            {
                Items[index] = null;
            }

            return true;
        }

        return base.Delete(key);
    }

    public override List<object> OwnKeys()
    {
        var keys = new List<object>(Count + Shape.Count);
        for (var i = 0; i < Count; i++)
        {
            keys.Add(Runtime.ToStr(i));
        }

        AddKeys(keys);
        return keys;
    }
}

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

public delegate JsObject NativeConstruct(JsFunction target, Args args);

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
}

/// <summary>What all the functions from one place in the code have in common.</summary>
public sealed class FunctionInfo(string name, int length, FunctionFlags flags)
{
    public string Name { get; } = name;
    public int Length { get; } = length;
    public FunctionFlags Flags { get; } = flags;
}

public unsafe class JsFunction : JsObject
{
    private static readonly Shape s_root = Shape.NewRoot();

    public readonly Realm Realm;
    public readonly FunctionInfo Info;

    /// <summary>The variables around it. The first is the variables around them.</summary>
    public readonly object?[]? Env;

    /// <summary>A method that is given the function, this, the number of arguments, the first three and the rest.</summary>
    public readonly delegate*<JsFunction, object?, int, object?, object?, object?, object?[]?, object?> Code;

    /// <summary>What super is for a method.</summary>
    public JsObject? Home;

    /// <summary>Gives a new object the fields of its class.</summary>
    public JsFunction? Fields;

    /// <summary>The methods of a class that are called with #.</summary>
    public List<(JsSymbol Key, JsFunction Method, int Kind)>? PrivateMethods;

    private bool _hasNames, _hasPrototype;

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
        Prepare(key);
        return base.TrySet(key, value);
    }

    public override void Define(object key, object? value, P flags = P.All)
    {
        Prepare(key);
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

    public override bool IsConstructor => Construct is not null;

    private static object? Run(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more)
    {
        // What is written in C# can come back to itself without any script in between.
        Runtime.EnsureStack();
        return ((NativeFunction)self).Native(@this is Rope rope ? rope.ToString() : @this, new(count, a, b, c, more));
    }
}

public sealed class BoundFunction(Realm realm, JsFunction target, object? self, object?[] first)
    : JsObject(realm.FunctionPrototype, s_root)
{
    private static readonly Shape s_root = Shape.NewRoot();
    private bool _hasNames;

    public JsFunction Target { get; } = target;
    public object? Self { get; } = self;
    public object?[] First { get; } = first;

    public override bool TryGetOwn(object key, out object? value, out P flags)
    {
        if (!_hasNames && key is "name" or "length")
        {
            _hasNames = true;
            Add("length", Runtime.Box(Math.Max(0, Runtime.ToInt32(Target.Get("length")) - First.Length)), P.Configurable);
            Add("name", $"bound {Runtime.ToStr(Target.Get("name"))}", P.Configurable);
        }

        return base.TryGetOwn(key, out value, out flags);
    }
}

/// <summary>A number, text or truth value that is used as an object.</summary>
public sealed class JsWrapper(JsObject proto, object value) : JsObject(proto, s_root)
{
    private static readonly Shape s_root = Shape.NewRoot();

    public object Value { get; } = value;

    public override string Class => Value switch { string => "String", double => "Number", bool => "Boolean", _ => "Object" };

    public override bool TryGetOwn(object key, out object? value, out P flags)
    {
        if (Value is string text && key is string name)
        {
            if (name == "length")
            {
                (value, flags) = (Runtime.Box(text.Length), P.None);
                return true;
            }

            if (IsIndex(name, out var index) && index < text.Length)
            {
                (value, flags) = (Runtime.CharText(text[index]), P.Enumerable);
                return true;
            }
        }

        return base.TryGetOwn(key, out value, out flags);
    }

    public override List<object> OwnKeys()
    {
        var keys = Value is string text ? Enumerable.Range(0, text.Length).Select(i => (object)Runtime.ToStr(i)).ToList() : [];
        AddKeys(keys);
        return keys;
    }
}

public sealed class JsError(JsObject proto) : JsObject(proto)
{
    public override string Class => "Error";
}

public sealed class JsDate(JsObject proto, double time) : JsObject(proto)
{
    /// <summary>Milliseconds since 1970, or not a number.</summary>
    public double Time { get; set; } = time;

    public override string Class => "Date";
}

/// <summary>The bytes of a Uint8Array.</summary>
public sealed class JsBytes(JsObject proto, byte[] bytes) : JsObject(proto, s_root)
{
    private static readonly Shape s_root = Shape.NewRoot();

    public byte[] Bytes { get; } = bytes;

    public override bool TryGetOwn(object key, out object? value, out P flags)
    {
        if (key is string name)
        {
            if (name is "length" or "byteLength")
            {
                (value, flags) = (Runtime.Box(Bytes.Length), P.None);
                return true;
            }

            if (IsIndex(name, out var index))
            {
                (value, flags) = index < Bytes.Length ? (Runtime.Box(Bytes[index]), P.All) : (null, P.None);
                return index < Bytes.Length;
            }
        }

        return base.TryGetOwn(key, out value, out flags);
    }

    public override bool TrySet(object key, object? value)
    {
        if (key is string name && IsIndex(name, out var index))
        {
            if (index < Bytes.Length)
            {
                Bytes[index] = (byte)Runtime.ToInt32(value);
            }

            return true;
        }

        return base.TrySet(key, value);
    }
}

/// <summary>An object that asks a handler what to do. Only what the handler can answer about reading is done here.</summary>
public sealed class JsProxy(JsObject target, JsObject handler) : JsObject(target.Proto, s_root)
{
    private static readonly Shape s_root = Shape.NewRoot();

    public JsObject Target { get; } = target;

    private JsFunction? Trap(string name)
    {
        Runtime.EnsureStack();
        return handler.Get(name) as JsFunction;
    }

    public override object? Get(object key, object? receiver) =>
        Trap("get") is { } trap ? Runtime.Call(trap, handler, Target, key, receiver) : Target.Get(key, receiver);

    public override bool Has(object key) =>
        Trap("has") is { } trap ? Runtime.Truthy(Runtime.Call(trap, handler, Target, key)) : Target.Has(key);

    public override bool TryGetOwn(object key, out object? value, out P flags)
    {
        if (Trap("getOwnPropertyDescriptor") is { } trap)
        {
            if (Runtime.Call(trap, handler, Target, key) is JsObject descriptor)
            {
                (value, flags) = Realm.ReadDescriptor(descriptor, null, P.None);
                return true;
            }

            (value, flags) = (null, P.None);
            return false;
        }

        if (!Target.TryGetOwn(key, out value, out flags))
        {
            return false;
        }

        value = Get(key, this);
        flags &= ~P.Accessor;
        return true;
    }

    public override bool TrySet(object key, object? value) =>
        Trap("set") is { } trap ? Runtime.Truthy(Runtime.Call(trap, handler, 4, Target, key, value, [this])) : Target.TrySet(key, value);

    public override void Define(object key, object? value, P flags = P.All) => Target.Define(key, value, flags);

    public override bool Delete(object key) =>
        Trap("deleteProperty") is { } trap ? Runtime.Truthy(Runtime.Call(trap, handler, Target, key)) : Target.Delete(key);

    public override List<object> OwnKeys() =>
        Trap("ownKeys") is { } trap ? [.. ((JsArray)Runtime.Call(trap, handler, Target)!).Values.ToArray().Select(k => k!)] : Target.OwnKeys();
}

/// <summary>Something that was thrown in JavaScript.</summary>
public sealed class JsException(object? value) : Exception
{
    public object? Value { get; } = value;

    public override string Message => Value is JsObject error && error.Get("message") is { } message ? $"{Runtime.ToStr(error.Get("name"))}: {Runtime.ToStr(message)}" : Runtime.ToStr(Value);
}
