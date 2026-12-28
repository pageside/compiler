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

/// <summary>
/// Text that was put together, but isn't one string yet. Without it, adding a little at a time would copy everything each time. What is added
/// at the end goes into a buffer that the text before has too, and each of them knows how much of it is its own.
/// </summary>
public sealed class Rope
{
    /// <summary>What is shorter is copied into a string at once.</summary>
    private const int MinLength = 256;

    /// <summary>What is longer isn't copied into a buffer.</summary>
    private const int MaxCopied = 1024;

    private const int MaxBuffer = 16 * 1024;

    private sealed class Buffer(int size)
    {
        public readonly char[] Chars = GC.AllocateUninitializedArray<char>(size);
        public int Used;

        public void Add(ReadOnlySpan<char> text)
        {
            text.CopyTo(Chars.AsSpan(Used));
            Used += text.Length;
        }
    }

    // Two parts that are strings or ropes, or a buffer and nothing.
    private object? _left, _right;
    private string? _text;

    private Rope(object left, object? right, int length) => (_left, _right, Length) = (left, right, length);

    public int Length { get; }

    /// <summary>Puts two together. Each is a string or a rope, and so is the answer.</summary>
    internal static object Join(object a, object b)
    {
        var (x, y) = (a as string, b as string);
        var (left, right) = (x?.Length ?? ((Rope)a).Length, y?.Length ?? ((Rope)b).Length);
        if (left == 0 || right == 0)
        {
            return left == 0 ? b : a;
        }

        if ((long)left + right >= Runtime.MaxText)
        {
            throw Runtime.RangeError("Invalid string length");
        }

        var length = left + right;
        if (y is null || right > MaxCopied)
        {
            return new Rope(a, b, length);
        }

        return x is null ? ((Rope)a).Add(y, length)
            : length < MinLength ? string.Concat(x, y)
            : left <= MaxCopied ? Copy(x, y)
            : new Rope(x, y, length);
    }

    private Rope Add(string text, int length)
    {
        if (_left is Buffer buffer)
        {
            if (buffer.Used != Length || length > MaxBuffer)
            {
                // Something else was added to this already, or there is no more room.
                return new(this, text, length);
            }

            if (length > buffer.Chars.Length)
            {
                return Copy(buffer.Chars.AsSpan(0, Length), text);
            }

            buffer.Add(text);
            return new(buffer, null, length);
        }

        var last = _right switch { string part => part.Length, Rope { _left: Buffer } part => part.Length, _ => MaxBuffer };
        return last + text.Length <= MaxBuffer ? new(_left!, Join(_right!, text), length) : new(this, text, length);
    }

    private static Rope Copy(ReadOnlySpan<char> a, string b)
    {
        var length = a.Length + b.Length;
        var buffer = new Buffer(Math.Min(MaxBuffer, length * 2));
        buffer.Add(a);
        buffer.Add(b);
        return new(buffer, null, length);
    }

    public override string ToString()
    {
        if (_text is null)
        {
            _text = _left is Buffer whole ? new(whole.Chars, 0, Length) : string.Create(Length, this, static (to, rope) =>
            {
                var rest = new Stack<object>();
                rest.Push(rope);
                while (rest.TryPop(out var part))
                {
                    if (part is Rope { _text: null, _left: not Buffer } inner)
                    {
                        rest.Push(inner._left!);
                        rest.Push(inner._right!);
                        continue;
                    }

                    var text = part is Rope { _text: null, _left: Buffer buffer } some ? buffer.Chars.AsSpan(0, some.Length) : (part as string ?? ((Rope)part)._text).AsSpan();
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
    public object? Get { get; } = get;
    public object? Set { get; } = set;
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

/// <summary>Something that was thrown in JavaScript.</summary>
public sealed class JsException(object? value) : Exception
{
    public object? Value { get; } = value;

    public override string Message => Value is JsObject error && error.Get("message") is { } message ? $"{Runtime.ToStr(error.Get("name"))}: {Runtime.ToStr(message)}" : Runtime.ToStr(Value);
}
