using System.Collections.Concurrent;
using System.Numerics;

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
        MatchAll = new("Symbol.matchAll"), Replace = new("Symbol.replace"), Search = new("Symbol.search"), Split = new("Symbol.split"),
        Dispose = new("Symbol.dispose"), AsyncDispose = new("Symbol.asyncDispose");

    private static int s_count;

    /// <summary>To find it in a table.</summary>
    internal int Number { get; } = Interlocked.Increment(ref s_count);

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
    /// <summary>What is added to something shorter is copied into a string at once, and for a variable only when it is shorter than the other.</summary>
    private const int MinLength = 256, MinGrowing = 64;

    /// <summary>What is longer isn't copied into a buffer.</summary>
    private const int MaxCopied = 1024;

    // What is there never changes, but there can come more. It is in pieces, so that nothing has to be moved when it grows.
    private sealed class Buffer
    {
        private const int MinPiece = 128, MaxPiece = 16 * 1024, MaxFree = 8;

        // Most texts are made into a string soon, and then the next one can have the buffer.
        [ThreadStatic]
        private static Stack<Buffer>? t_free;

        private readonly List<char[]> _full = [];
        private char[] _last = [];
        private int _used;

        public int Length { get; private set; }

        /// <summary>Whether more than one text has it.</summary>
        public bool IsShared { get; set; }

        public static Buffer For(ReadOnlySpan<char> text, int added)
        {
            var (buffer, room) = (t_free?.TryPop(out var free) is true ? free : new(), text.Length + added * 2);
            if (buffer._last.Length < room)
            {
                buffer._last = GC.AllocateUninitializedArray<char>(Math.Clamp(text.Length + room, MinPiece, MaxPiece));
            }

            buffer.Add(text);
            return buffer;
        }

        /// <summary>Lets somebody else have it, when nobody has anything in it any more.</summary>
        public void Free()
        {
            _full.Clear();
            (_used, Length) = (0, 0);
            t_free ??= new(MaxFree);
            if (t_free.Count < MaxFree)
            {
                t_free.Push(this);
            }
        }

        public void Add(ReadOnlySpan<char> text)
        {
            Length += text.Length;
            while (text.Length > _last.Length - _used)
            {
                var part = _last.Length - _used;
                text[..part].CopyTo(_last.AsSpan(_used));
                text = text[part..];
                _full.Add(_last);
                (_last, _used) = (GC.AllocateUninitializedArray<char>(Math.Min(MaxPiece, _last.Length * 2)), 0);
            }

            text.CopyTo(_last.AsSpan(_used));
            _used += text.Length;
        }

        /// <summary>Copies the first characters, as many as there is room for.</summary>
        public void CopyTo(Span<char> to)
        {
            foreach (var piece in _full)
            {
                if (to.Length <= piece.Length)
                {
                    piece.AsSpan(0, to.Length).CopyTo(to);
                    return;
                }

                piece.CopyTo(to);
                to = to[piece.Length..];
            }

            _last.AsSpan(0, to.Length).CopyTo(to);
        }
    }

    // Two parts that are strings or ropes, or a single string or buffer.
    private object _left;
    private object? _right;

    private Rope(object left, object? right, int length) => (_left, _right, Length) = (left, right, length);

    public int Length { get; private set; }

    /// <summary>Whether nobody has it but a single variable, so that it can grow when more is added to that. Whoever reads the variable changes this.</summary>
    internal bool IsOwn { get; set; }

    /// <summary>The length of something that is a string or a rope.</summary>
    private static int LengthOf(object text) => text is string known ? known.Length : ((Rope)text).Length;

    /// <summary>Whether what is added to a text should be copied at once.</summary>
    internal static bool AreShort(string text, int added) => text.Length < MinLength && (uint)added <= MaxCopied;

    /// <summary>Puts two together. Each is a string or a rope, and so is the answer.</summary>
    internal static object Join(object a, object b) =>
        a is string { Length: < MinLength } x && b is string { Length: <= MaxCopied } y ? string.Concat(x, y) : Join(a, new ReadOnlySpan<object>(ref b));

    /// <summary>Puts many together.</summary>
    internal static object Join(object first, ReadOnlySpan<object> parts)
    {
        var text = Grow(first, LengthOf(first), parts, isVariable: false);
        if (text is Rope rope)
        {
            rope.IsOwn = false;
        }

        return text;
    }

    /// <summary>Adds to what a variable has. When nobody else has that, it grows instead of becoming a new one.</summary>
    /// <param name="length">How long it was when the variable was read. It can have grown since then.</param>
    internal static object Grow(object text, int length, ReadOnlySpan<object> parts) => Grow(text, length, parts, isVariable: true);

    private static object Grow(object text, int length, ReadOnlySpan<object> parts, bool isVariable)
    {
        if (text is Rope before && before.Length != length)
        {
            text = before.First(length);
        }

        var total = (long)LengthOf(text);
        var areShort = text is string { Length: < MinLength };
        foreach (var part in parts)
        {
            total += LengthOf(part);
            areShort &= LengthOf(part) <= MaxCopied;
        }

        // When little is added to what a variable already has, there is often more to come.
        areShort &= !isVariable || LengthOf(text) < MinGrowing && total - LengthOf(text) > LengthOf(text) / 4;

        if (total >= Runtime.MaxText)
        {
            throw Runtime.RangeError("Invalid string length");
        }

        if (areShort)
        {
            return string.Create((int)total, new Parts((string)text, parts), static (to, parts) => parts.CopyTo(to));
        }

        var added = (int)total - LengthOf(text);
        foreach (var part in parts)
        {
            if (LengthOf(part) == 0)
            {
                continue;
            }

            if (LengthOf(text) == 0)
            {
                text = part;
                continue;
            }

            if (text is not Rope { IsOwn: true } own)
            {
                text = own = Copy(text, Math.Min(added, MaxCopied));
            }

            own.Add(part);
        }

        return text;
    }

    private readonly ref struct Parts(string first, ReadOnlySpan<object> others)
    {
        private readonly ReadOnlySpan<object> _others = others;

        public void CopyTo(Span<char> to)
        {
            first.CopyTo(to);
            to = to[first.Length..];
            foreach (var part in _others)
            {
                part.ToString()!.CopyTo(to);
                to = to[LengthOf(part)..];
            }
        }
    }

    // One that can grow, with the same text.
    private static Rope Copy(object text, int added)
    {
        if (text is Rope { _right: not null } rope)
        {
            if (rope._right is Rope right)
            {
                right.IsOwn = false;
            }

            return new(rope._left, rope._right, rope.Length) { IsOwn = true };
        }

        if (text is Rope { _left: Buffer buffer })
        {
            buffer.IsShared = true;
            return new(buffer, null, LengthOf(text)) { IsOwn = true };
        }

        var known = text.ToString()!;
        return new(known.Length <= MaxCopied ? Buffer.For(known, added) : known, null, known.Length) { IsOwn = true };
    }

    private void Add(object part)
    {
        var (before, isShort) = (Length, LengthOf(part) <= MaxCopied);
        Length += LengthOf(part);
        if (isShort && _right is null && _left is string { Length: <= MaxCopied } text)
        {
            _left = Buffer.For(text, LengthOf(part));
        }

        if (_right is null && _left is string)
        {
            _right = part;
        }
        else if (isShort && _right is null && _left is Buffer buffer && buffer.Length == before)
        {
            buffer.Add(part.ToString());
        }
        else if (isShort && _right is string or Rope { _right: null } or Rope { IsOwn: true })
        {
            // After what was too long to copy, there is a buffer again.
            _right = Grow(_right, LengthOf(_right), new ReadOnlySpan<object>(ref part));
        }
        else
        {
            // It is too long to copy, something else was added to the buffer already, or the end is in many parts itself.
            (_left, _right) = (new Rope(_left, _right, before), part);
        }
    }

    // What there was before it grew.
    private object First(int length)
    {
        if (_right is not null || _left is not Buffer buffer)
        {
            return ToString()[..length];
        }

        buffer.IsShared = true;
        return new Rope(buffer, null, length);
    }

    public override string ToString()
    {
        if (_right is null && _left is string done)
        {
            return done;
        }

        if (_right is null)
        {
            var whole = (Buffer)_left;
            _left = done = string.Create(Length, whole, static (to, buffer) => buffer.CopyTo(to));
            if (!whole.IsShared)
            {
                whole.Free();
            }

            return done;
        }

        var text = string.Create(Length, this, static (to, rope) =>
        {
            var rest = new Stack<object>();
            rest.Push(rope);
            while (rest.TryPop(out var part))
            {
                if (part is Rope { _right: { } right } inner)
                {
                    rest.Push(inner._left);
                    rest.Push(right);
                    continue;
                }

                // The last part comes first.
                var length = LengthOf(part);
                var place = to[(to.Length - length)..];
                switch (part is Rope whole ? whole._left : part)
                {
                    case Buffer buffer:
                        buffer.CopyTo(place);
                        break;
                    case string text:
                        text.CopyTo(place);
                        break;
                }

                to = to[..^length];
            }
        });
        (_left, _right) = (text, null);
        return text;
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
    /// <summary>Only for the values in arguments, when they follow the parameters.</summary>
    Mapped = 16,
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
    private const int MaxShared = 128, MinRoom = 16;

    private sealed class Table
    {
        public object?[] Keys = [];
        public P[] Flags = [];
        public Names? Places;
        public bool HasIndexes;
    }

    /// <summary>
    /// Where each name is. The names in scripts are nearly always the same strings, so for a few of them it is enough to read some of their characters.
    /// Where there are many, as in an object that is used as a dictionary, all characters are read, so that nobody can choose names that end up in the same place.
    /// </summary>
    private sealed class Names
    {
        private const int MaxShort = 128;

        // One more than the place, or 0 where there is none. At least half of them are 0.
        private int[] _places = [];
        private int _used, _shift;
        private bool _readsAll;

        public Names(object?[] keys, int count) => Fill(keys, count);

        private Names(Names other) => (_places, _used, _shift, _readsAll) = ([.. other._places], other._used, other._shift, other._readsAll);

        public Names Copy() => new(this);

        private void Fill(object?[] keys, int count)
        {
            (_places, _used) = (new int[BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, count * 2 + 2))], 0);
            (_shift, _readsAll) = (32 - BitOperations.Log2((uint)_places.Length), count > MaxShort);
            for (var i = 0; i < count; i++)
            {
                if (keys[i] is { } key)
                {
                    Put(key, i);
                }
            }
        }

        private void Put(object key, int place)
        {
            var at = StartOf(key);
            while (_places[at] != 0)
            {
                at = at + 1 & _places.Length - 1;
            }

            _places[at] = place + 1;
            _used++;
        }

        // The highest bits are the ones that all of the number has a part in.
        private int StartOf(object key) => (int)((uint)NumberOf(key) * 2654435769 >> _shift);

        private int NumberOf(object key)
        {
            if (key is not string name)
            {
                return ((JsSymbol)key).Number;
            }

            return _readsAll ? name.GetHashCode() : Shape.NumberOf(name);
        }

        /// <summary>Adds the last of the keys.</summary>
        public void Add(object?[] keys, int place)
        {
            if ((_used + 1) * 2 > _places.Length || !_readsAll && place >= MaxShort)
            {
                Fill(keys, place + 1);
            }
            else
            {
                Put(keys[place]!, place);
            }
        }

        public int Find(object?[] keys, int count, object key)
        {
            var places = _places;
            for (var at = StartOf(key); places[at] is var found and not 0; at = at + 1 & places.Length - 1)
            {
                // The key is gone if the property was taken away.
                var place = found - 1;
                if (place < count && (ReferenceEquals(keys[place], key) || key is string name && keys[place] is string other && name == other))
                {
                    return place;
                }
            }

            return -1;
        }
    }

    private enum Answer : byte { Unknown, No, Yes }

    private readonly Shape? _parent;
    private readonly object? _key;
    private readonly P _flags;
    private static uint s_count;
    private Table? _table;
    private Shape? _next;

    // Objects that are used as dictionaries can have new names all the time, so these are here only as long as somebody has them.
    private volatile ConcurrentDictionary<(object, P), WeakReference<Shape>>? _others;
    private int _added, _room = MinRoom;
    private WeakReference<Shape>? _fixed;

    private object[]? _shown;
    private Answer _isPlain;

    private Shape(Shape? parent, object? key, P flags, int count, bool isOwned)
    {
        (_parent, _key, _flags, Count, IsOwned) = (parent, key, flags, count, isOwned);
        _bits = isOwned ? ulong.MaxValue : parent is null ? 0 : parent._bits | (key is string name ? BitOf(name) : 0);
    }

    // The bits of all its names. Several names have the same bit. An owned shape has all bits, because its table can get more names.
    private readonly ulong _bits;

    private static int NumberOf(string name)
    {
        var length = name.Length;
        return length == 0 ? 0 : (((name[0] * 31 + name[length - 1]) * 31 + name[length >> 1]) * 31 + name[length * 3 >> 2]) * 31 + length;
    }

    /// <summary>The bit of a name, for <see cref="Lacks"/>.</summary>
    internal static ulong BitOf(string name) => 1UL << (int)((uint)NumberOf(name) * 2654435769 >> 26);

    /// <summary>Whether it certainly doesn't have a name with this bit. That is much quicker to see than to look for the name.</summary>
    internal bool Lacks(ulong bit) => (_bits & bit) == 0;

    public static Shape NewRoot() => new(null, null, P.None, 0, false);

    public static readonly Shape Empty = NewRoot();

    public int Count { get; }

    /// <summary>To find it in a table. Now and then two have the same.</summary>
    internal uint Number { get; } = s_count++;

    /// <summary>Whether it belongs to a single object, such as one that is used as a dictionary.</summary>
    public bool IsOwned { get; }

    /// <summary>Whether objects with it can't get more properties.</summary>
    public bool IsFixed { get; private init; }

    private Table All => _table ?? MakeTable();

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

    private static Names Index(Table table, int count) => new(table.Keys, count);

    public object? KeyAt(int place) => All.Keys[place];

    public P FlagsAt(int place) => All.Flags[place];

    public bool HasIndexes => All.HasIndexes;

    /// <summary>Whether all names are texts that got their values with =, so that the values can be copied without looking at how they are.</summary>
    internal bool IsPlain
    {
        get
        {
            if (_isPlain == Answer.Unknown)
            {
                var isPlain = !IsFixed;
                for (var i = 0; i < Count; i++)
                {
                    isPlain &= FlagsAt(i) == P.All && KeyAt(i) is string;
                }

                _isPlain = isPlain ? Answer.Yes : Answer.No;
            }

            return _isPlain == Answer.Yes;
        }
    }

    /// <summary>The names that for in goes through, in the order that it does. Nobody may change the array.</summary>
    public object[] Shown => _shown ??= [.. JsObject.InOrder(this).Where(k => k is string && (FlagsAt(Find(k)) & P.Enumerable) != 0)];

    public int Find(object key)
    {
        if (Count == 0)
        {
            return -1;
        }

        var table = All;
        if (table.Places is { } places)
        {
            return places.Find(table.Keys, Count, key);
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
                table.Places.Add(table.Keys, from);
            }
            else if (from >= 8)
            {
                table.Places = Index(table, from + 1);
            }

            return new(null, null, P.None, from + 1, true) { _table = table, IsFixed = IsFixed };
        }

        if (_next is { } next && next._flags == flags && Equals(next._key, key))
        {
            return next;
        }

        if (Known(key, flags) is { } known)
        {
            return known;
        }

        lock (this)
        {
            if (_next is null)
            {
                return _next = new(this, key, flags, Count + 1, false) { IsFixed = IsFixed };
            }

            if (Known(key, flags) is { } other)
            {
                return other;
            }

            _others ??= new(concurrencyLevel: 1, capacity: 1);
            if (++_added > _room)
            {
                foreach (var (name, shape) in _others)
                {
                    if (!shape.TryGetTarget(out _))
                    {
                        _others.TryRemove(name, out _);
                    }
                }

                _added = _others.Count + 1;
                _room = Math.Max(MinRoom, _added * 2);
            }

            other = new(this, key, flags, Count + 1, false) { IsFixed = IsFixed };
            _others[(key, flags)] = new(other);
            return other;
        }
    }

    private Shape? Known(object key, P flags) => _others is { } others && others.TryGetValue((key, flags), out var shape) && shape.TryGetTarget(out var other) ? other : null;

    /// <summary>The same names, where one allows something else.</summary>
    public Shape With(int place, P flags)
    {
        var table = Own();
        table.Flags[place] = flags;
        return new(null, null, P.None, Count, true) { _table = table, IsFixed = IsFixed };
    }

    /// <summary>The same names in the same places, without one.</summary>
    public Shape Without(int place)
    {
        var table = Own();
        table.Keys[place] = null;
        return new(null, null, P.None, Count, true) { _table = table, IsFixed = IsFixed };
    }

    /// <summary>The same names, for an object that can't get more.</summary>
    public Shape Fix()
    {
        if (IsFixed)
        {
            return this;
        }

        if (IsOwned)
        {
            return new(null, null, P.None, Count, true) { _table = Own(), IsFixed = true };
        }

        if (_fixed is { } known && known.TryGetTarget(out var shape))
        {
            return shape;
        }

        shape = new(_parent, _key, _flags, Count, false) { _table = All, IsFixed = true };
        _fixed = new(shape);
        return shape;
    }

    /// <summary>The same names in the same places, for an object of its own.</summary>
    public Shape Copy() => new(null, null, P.None, Count, true) { _table = CopyTable(), IsFixed = IsFixed };

    // The table of an owned shape moves on to the next one. Nobody has the shape before any more.
    private Table Own() => IsOwned ? All : CopyTable();

    private Table CopyTable()
    {
        var table = All;
        return new()
        {
            Keys = table.Keys.AsSpan(0, Count).ToArray(), Flags = table.Flags.AsSpan(0, Count).ToArray(), HasIndexes = table.HasIndexes,
            Places = table.Places?.Copy(),
        };
    }
}

/// <summary>Something that was thrown in JavaScript.</summary>
public sealed class JsException(object? value) : Exception
{
    public object? Value { get; } = value;

    public override string Message => Value is JsObject error && error.Get("message") is { } message ? $"{Runtime.ToStr(error.Get("name"))}: {Runtime.ToStr(message)}" : Runtime.ToStr(Value);

    /// <summary>The message, and after it where in the scripts it happened, with a line for each function.</summary>
    public string Details => Value is JsError error && error.Get("stack") is string { Length: > 0 } stack ? stack : Message;
}
