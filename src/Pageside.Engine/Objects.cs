using System.Runtime.CompilerServices;

namespace Pageside.Engine;

/// <summary>What a property is to become. What isn't given stays as it was.</summary>
public struct Descriptor
{
    public object? Value, Get, Set;
    public bool HasValue, HasGet, HasSet;

    /// <summary>What it lets others do, and which of these that are given.</summary>
    public P Flags, Given;

    public static Descriptor Of(object? value, P flags) => new() { Value = value, HasValue = true, Flags = flags, Given = P.All };

    public readonly bool IsAccessor => HasGet || HasSet;

    public readonly bool IsData => HasValue || (Given & P.Writable) != 0;
}

public class JsObject
{
    public Shape Shape;
    public object?[] Slots;
    public JsObject? Proto;

    /// <summary>Whether it can't get more properties.</summary>
    public bool IsFixed => Shape.IsFixed;

    public JsObject(JsObject? proto)
        : this(proto, Shape.Empty)
    {
    }

    protected JsObject(JsObject? proto, Shape shape) => (Proto, Shape, Slots) = (proto, shape, []);

    public JsObject(JsObject? proto, Shape shape, object?[] slots) => (Proto, Shape, Slots) = (proto, shape, slots);

    /// <summary>What Object.prototype.toString calls it.</summary>
    public virtual string Class => "Object";

    /// <summary>Whether a key is a place that an array has room for.</summary>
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

    /// <summary>Whether a key is a place in an array according to the standard, which allows more than there is room for.</summary>
    public static bool IsArrayIndex(string key, out uint index)
    {
        if (IsIndex(key, out var small))
        {
            index = (uint)small;
            return true;
        }

        index = 0;
        return key.Length == 10 && key[0] is >= '1' and <= '4' && !key.AsSpan().ContainsAnyExceptInRange('0', '9') && uint.TryParse(key, out index) && index != uint.MaxValue;
    }

    // The methods that every object has according to the standard. Others see the object only through these.

    public virtual JsObject? GetProto() => Proto;

    /// <summary>Answers no when it can't be changed.</summary>
    public virtual bool SetProto(JsObject? proto)
    {
        if (ReferenceEquals(proto, Proto))
        {
            return true;
        }

        if (IsFixed)
        {
            return false;
        }

        for (var o = proto; o is not null and not JsProxy; o = o.Proto)
        {
            if (ReferenceEquals(o, this))
            {
                return false;
            }
        }

        Proto = proto;
        return true;
    }

    public virtual bool IsExtensible => !IsFixed;

    public virtual bool PreventExtensions()
    {
        Shape = Shape.Fix();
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
            if (o.IsSpecial && !ReferenceEquals(o, this))
            {
                return o.Get(key, receiver);
            }

            if (o.TryGetOwn(key, out var value, out var flags))
            {
                return (flags & P.Accessor) == 0 ? value : Runtime.CallGetter(value, receiver);
            }
        }

        return null;
    }

    /// <summary>Whether it answers in its own way about properties that it doesn't have.</summary>
    internal virtual bool IsSpecial => false;

    public virtual bool Has(object key)
    {
        for (var o = this; o is not null; o = o.Proto)
        {
            if (o.IsSpecial && !ReferenceEquals(o, this))
            {
                return o.Has(key);
            }

            if (o.TryGetOwn(key, out _, out _))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Sets a property as = does in strict code.</summary>
    public void Set(object key, object? value)
    {
        if (!TrySet(key, value))
        {
            throw Runtime.CannotSet(this, key);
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
                return Runtime.CallSetter(Slots[place], this, value);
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
            if (o.IsSpecial)
            {
                return o.TrySet(key, value, this);
            }

            if (o.TryGetOwn(key, out var inherited, out var flags))
            {
                if ((flags & P.Accessor) != 0)
                {
                    return Runtime.CallSetter(inherited, this, value);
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

    /// <summary>Sets a property on another object that has this one as prototype, or with super or Reflect.</summary>
    public virtual bool TrySet(object key, object? value, object? receiver)
    {
        if (ReferenceEquals(receiver, this))
        {
            return TrySet(key, value);
        }

        for (var o = this; o is not null; o = o.Proto)
        {
            if (o.IsSpecial && !ReferenceEquals(o, this))
            {
                return o.TrySet(key, value, receiver);
            }

            if (!o.TryGetOwn(key, out var inherited, out var flags))
            {
                continue;
            }

            if ((flags & P.Accessor) != 0)
            {
                return Runtime.CallSetter(inherited, receiver, value);
            }

            if ((flags & P.Writable) == 0)
            {
                return false;
            }

            break;
        }

        return SetOn(receiver, key, value);
    }

    /// <summary>The last step of setting something, when nothing on the way there had anything to say about it.</summary>
    protected static bool SetOn(object? receiver, object key, object? value)
    {
        if (receiver is not JsObject target)
        {
            return false;
        }

        if (!target.TryGetOwn(key, out _, out var flags))
        {
            return target.TryDefine(key, Descriptor.Of(value, P.All));
        }

        return (flags & P.Accessor) == 0 && (flags & P.Writable) != 0 && target.TryDefine(key, new() { Value = value, HasValue = true });
    }

    internal void Add(object key, object? value, P flags)
    {
        var place = Shape.Count;
        Shape = Shape.Add(key, flags);
        SetNew(place, value);
    }

    /// <summary>Gives an object that has nothing yet all that another has, when that is only values. Answers no if it has to be done in another way.</summary>
    /// <param name="room">How many more there may come.</param>
    internal bool TryCopy(JsObject from, int room = 0)
    {
        var shape = from.Shape;
        if (Shape.Count > 0 || Shape.IsFixed || GetType() != typeof(JsObject) || from.GetType() != typeof(JsObject) || !shape.IsPlain)
        {
            return false;
        }

        Slots = new object?[shape.Count + room];
        from.Slots.AsSpan(0, shape.Count).CopyTo(Slots);
        Shape = shape.IsOwned ? shape.Copy() : shape;
        return true;
    }

    /// <summary>Puts a value in the place after the others, and makes room for it if there isn't any.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetNew(int place, object? value)
    {
        if (place >= Slots.Length)
        {
            MakeRoom(place);
        }

        Slots[place] = value;
    }

    private void MakeRoom(int place) => Array.Resize(ref Slots, place < 4 ? 4 : place * 2);

    /// <summary>Makes a property, or makes it into something else, without asking if that is allowed.</summary>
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

    /// <summary>Makes or changes a property as Object.defineProperty does. Answers no when it isn't allowed.</summary>
    public virtual bool TryDefine(object key, in Descriptor wanted)
    {
        var exists = TryGetOwn(key, out var value, out var flags);
        if (!CanDefine(exists, value, flags, wanted, IsExtensible))
        {
            return false;
        }

        var (made, become) = Merge(value, flags, wanted);
        Define(key, made, become);
        return true;
    }

    internal static (object? Value, P Flags) Merge(object? value, P flags, in Descriptor wanted)
    {
        var become = flags & ~wanted.Given | wanted.Flags & wanted.Given;
        if (wanted.IsAccessor)
        {
            var before = value as Accessor;
            return (new Accessor(wanted.HasGet ? wanted.Get : before?.Get, wanted.HasSet ? wanted.Set : before?.Set), (become | P.Accessor) & ~P.Writable);
        }

        if (wanted.IsData && (flags & P.Accessor) != 0)
        {
            value = null;
            become &= ~P.Accessor;
        }

        return (wanted.HasValue ? wanted.Value : value, become);
    }

    internal static bool CanDefine(bool exists, object? value, P flags, in Descriptor wanted, bool isExtensible)
    {
        if (!exists)
        {
            return isExtensible;
        }

        if ((flags & P.Configurable) != 0)
        {
            return true;
        }

        if ((wanted.Flags & wanted.Given & P.Configurable) != 0 || (wanted.Given & P.Enumerable) != 0 && ((wanted.Flags ^ flags) & P.Enumerable) != 0)
        {
            return false;
        }

        if ((flags & P.Accessor) != 0)
        {
            var accessor = (Accessor)value!;
            return !wanted.IsData && (!wanted.HasGet || ReferenceEquals(wanted.Get, accessor.Get)) && (!wanted.HasSet || ReferenceEquals(wanted.Set, accessor.Set));
        }

        return !wanted.IsAccessor && ((flags & P.Writable) != 0
            || (wanted.Flags & wanted.Given & P.Writable) == 0 && (!wanted.HasValue || Runtime.SameValue(wanted.Value, value)));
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
            var sorted = keys.Skip(from).Select((key, i) => key is string name ? IsArrayIndex(name, out var index) ? (0, (long)index, key) : (1, i, key) : (2, i, key))
                .OrderBy(k => (k.Item1, k.Item2)).Select(k => k.key).ToList();
            keys.RemoveRange(from, keys.Count - from);
            keys.AddRange(sorted);
        }
    }

    public bool IsEnumerable(object key) => TryGetOwn(key, out _, out var flags) && (flags & P.Enumerable) != 0;
}

/// <summary>An object that is built in, and that gets what it has the first time that a script looks. Most scripts never do, and there is much in it.</summary>
internal sealed class JsLate(JsObject proto, Action<JsObject> fill) : JsObject(proto, s_root)
{
    // No other object has this shape, so nothing that is known about others is used for it.
    private static readonly Shape s_root = Shape.NewRoot();

    private Action<JsObject>? _fill = fill;

    internal override bool IsSpecial => _fill is not null;

    /// <summary>Makes what is in it, if nobody has looked yet.</summary>
    public void Fill()
    {
        if (_fill is { } fill)
        {
            (_fill, Shape) = (null, Shape.Empty);
            fill(this);
        }
    }

    public override bool TryGetOwn(object key, out object? value, out P flags)
    {
        Fill();
        return base.TryGetOwn(key, out value, out flags);
    }

    public override bool TrySet(object key, object? value)
    {
        Fill();
        return base.TrySet(key, value);
    }

    public override void Define(object key, object? value, P flags = P.All)
    {
        Fill();
        base.Define(key, value, flags);
    }

    public override bool Delete(object key)
    {
        Fill();
        return base.Delete(key);
    }

    public override List<object> OwnKeys()
    {
        Fill();
        return base.OwnKeys();
    }

    public override bool PreventExtensions()
    {
        Fill();
        return base.PreventExtensions();
    }
}

/// <summary>Object.prototype, which nothing can be put above.</summary>
internal sealed class JsRoot() : JsObject(null)
{
    public override bool SetProto(JsObject? proto) => proto is null;
}

/// <summary>
/// An array, or the arguments of a function. Most have their values one after another. One that has far between them, or properties that aren't ordinary,
/// is slow, and has them as another object has its properties.
/// </summary>
public sealed partial class JsArray : JsObject
{
    private static readonly Shape s_root = Shape.NewRoot();

    /// <summary>What is at a place in Items that has no value. It is never seen by scripts.</summary>
    public static readonly object Hole = new();

    /// <summary>So many places can be empty in an array that isn't slow.</summary>
    private const int MaxGap = 1 << 20, MaxEmpty = 1 << 25;

    public object?[] Items;
    public int Count;
    private uint _length;
    private bool _isLengthFixed;

    /// <summary>What can be done with the values. Freezing the array changes it for all of them at once.</summary>
    internal P ItemFlags = P.All;

    public JsArray(JsObject? proto, object?[] items)
        : this(proto, items, items.Length)
    {
    }

    public JsArray(JsObject? proto, object?[] items, int count, bool isArguments = false, bool hasHoles = false)
        : base(proto, s_root) => (Items, Count, IsArguments, HasHoles) = (items, count, isArguments, hasHoles);

    public bool IsArguments { get; }

    public bool IsSlow { get; private set; }

    /// <summary>Whether some places may be without a value.</summary>
    public bool HasHoles { get; private set; }

    /// <summary>Whether values can be added and removed as in any array.</summary>
    internal bool IsPlain => !IsSlow && ItemFlags == P.All && !IsFixed && !_isLengthFixed && !IsArguments;

    /// <summary>Whether it is plain, and has a value everywhere. Then the values can be moved without looking at them.</summary>
    internal bool IsFull
    {
        get
        {
            if (HasHoles && !IsSlow)
            {
                HasHoles = Items.AsSpan(0, Count).Contains(Hole);
            }

            return IsPlain && !HasHoles;
        }
    }

    public override string Class => IsArguments ? "Arguments" : "Array";

    public uint Length => IsSlow ? _length : (uint)Count;

    /// <summary>The values, when the array isn't slow. Those that are missing are undefined.</summary>
    public ReadOnlySpan<object?> Values => IsSlow || HasHoles ? Filled() : Items.AsSpan(0, Count);

    private object?[] Filled()
    {
        var values = new object?[Runtime.ToLength((double)Length, "Invalid array length")];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = At(i);
        }

        return values;
    }

    /// <summary>The value at a place. If it is missing, a prototype can have it.</summary>
    public object? At(int index)
    {
        if ((uint)index < (uint)Count && Items[index] is var value && !ReferenceEquals(value, Hole))
        {
            return value;
        }

        return Get(Runtime.ToStr(index), this);
    }

    /// <summary>Adds a place that has no value.</summary>
    internal void PushHole() => SetCount(Count + 1);

    public void Push(object? value)
    {
        if (Count == Items.Length)
        {
            Array.Resize(ref Items, Math.Max(4, Count * 2));
        }

        Items[Count++] = value;
    }

    internal void AppendAll(ReadOnlySpan<object?> values)
    {
        if (Count + values.Length > Items.Length)
        {
            Array.Resize(ref Items, Math.Max(Count + values.Length, Math.Min(Items.Length * 2, Count + MaxGap)));
        }

        values.CopyTo(Items.AsSpan(Count));
        Count += values.Length;
    }

    /// <summary>Replaces some values with others, in an array that is full.</summary>
    internal void Replace(int start, int count, ReadOnlySpan<object?> with)
    {
        var (before, after) = (Count, Count - count + with.Length);
        if (after > Items.Length)
        {
            Array.Resize(ref Items, Math.Max(after, Math.Min(Items.Length * 2, after + MaxGap)));
        }

        if (with.Length != count)
        {
            Items.AsSpan(start + count, before - start - count).CopyTo(Items.AsSpan(start + with.Length));
        }

        with.CopyTo(Items.AsSpan(start));
        if (after < before)
        {
            Array.Clear(Items, after, before - after);
        }

        Count = after;
    }

    /// <summary>Changes the number of values, when the array isn't slow. New places have no values.</summary>
    internal void SetCount(int count)
    {
        if (count > Items.Length)
        {
            Array.Resize(ref Items, Math.Max(count, Math.Min(Items.Length * 2, count + MaxGap)));
        }

        if (count < Count)
        {
            Array.Clear(Items, count, Count - count);
        }
        else if (count > Count)
        {
            Items.AsSpan(Count, count - Count).Fill(Hole);
            HasHoles = true;
        }

        Count = count;
    }

    /// <summary>An array with this length, and no values.</summary>
    internal static JsArray OfLength(JsObject? proto, uint length)
    {
        var array = new JsArray(proto, []);
        array.TrySetLength(length);
        return array;
    }

    // Moves the values to where other objects have theirs.
    private void MakeSlow()
    {
        if (IsSlow)
        {
            return;
        }

        (IsSlow, _length) = (true, (uint)Count);
        // Other properties come after the values.
        var (others, isFixed) = (OwnSlots(), IsFixed);
        (Shape, Slots) = (s_root, []);
        for (var i = 0; i < Count; i++)
        {
            if (!ReferenceEquals(Items[i], Hole))
            {
                Add(Runtime.ToStr(i), Items[i], FlagsOfItems);
            }
        }

        foreach (var (key, value, flags) in others)
        {
            Add(key, value, flags);
        }

        if (isFixed)
        {
            Shape = Shape.Fix();
        }

        (Items, Count) = ([], 0);
    }

    private List<(object Key, object? Value, P Flags)> OwnSlots()
    {
        var all = new List<(object, object?, P)>();
        for (var i = 0; i < Shape.Count; i++)
        {
            if (Shape.KeyAt(i) is { } key)
            {
                all.Add((key, Slots[i], Shape.FlagsAt(i)));
            }
        }

        return all;
    }

    private P LengthFlags => (_isLengthFixed ? P.None : P.Writable) | (IsArguments ? P.Configurable : P.None);

    /// <summary>Answers no if something can't be removed.</summary>
    private bool TrySetLength(uint length)
    {
        if (length == Length)
        {
            return true;
        }

        if (_isLengthFixed)
        {
            return false;
        }

        if (!IsSlow && (length < Count ? (ItemFlags & P.Configurable) != 0 : length - Count <= MaxEmpty))
        {
            SetCount((int)length);
            return true;
        }

        return TrySetLengthSlowly(length);
    }

    private bool TrySetLengthSlowly(uint length)
    {
        MakeSlow();
        if (length < _length)
        {
            var gone = OwnSlots().Where(p => p.Key is string name && IsArrayIndex(name, out var index) && index >= length).OrderByDescending(p => uint.Parse((string)p.Key)).ToList();
            foreach (var (key, _, _) in gone)
            {
                if (!base.Delete(key))
                {
                    _length = uint.Parse((string)key) + 1;
                    return false;
                }
            }
        }

        _length = length;
        if (length == 0 && ItemFlags == P.All)
        {
            IsSlow = false;
        }

        return true;
    }

    public override bool TryGetOwn(object key, out object? value, out P flags)
    {
        if (key is string name)
        {
            if (name == "length" && !IsArguments)
            {
                (value, flags) = (Runtime.Box((double)Length), LengthFlags);
                return true;
            }

            if (!IsSlow && IsIndex(name, out var index))
            {
                if (index < Count && !ReferenceEquals(Items[index], Hole))
                {
                    (value, flags) = (Items[index], FlagsOfItems);
                    return true;
                }

                (value, flags) = (null, P.None);
                return false;
            }
        }

        return base.TryGetOwn(key, out value, out flags);
    }

    public override bool TrySet(object key, object? value)
    {
        if (key is string name)
        {
            if (name == "length" && !IsArguments)
            {
                var length = Runtime.ToArrayLength(value);
                return !_isLengthFixed && TrySetLength(length);
            }

            if (IsArrayIndex(name, out var index))
            {
                var isSet = TrySetAt(index, value) ?? TrySetNew(key, value, index);
                if (isSet && IsMapped)
                {
                    TellParameter(index, value);
                }

                return isSet;
            }
        }

        return base.TrySet(key, value);
    }

    /// <summary>Sets a value where there already is one. Answers nothing if there isn't.</summary>
    private bool? TrySetAt(uint index, object? value)
    {
        if (IsSlow || index >= (uint)Count || ReferenceEquals(Items[index], Hole))
        {
            return null;
        }

        if ((ItemFlags & P.Writable) == 0)
        {
            return false;
        }

        Items[index] = value;
        return true;
    }

    // A new value, unless a prototype has something there.
    private bool TrySetNew(object key, object? value, uint index)
    {
        if (IsSlow && Shape.Find(key) >= 0)
        {
            return base.TrySet(key, value);
        }

        for (var o = Proto; o is not null; o = o.Proto)
        {
            if (o.IsSpecial)
            {
                return o.TrySet(key, value, this);
            }

            if (o.Shape.HasIndexes && o.TryGetOwn(key, out var inherited, out var flags))
            {
                if ((flags & P.Accessor) != 0)
                {
                    return Runtime.CallSetter(inherited, this, value);
                }

                if ((flags & P.Writable) == 0)
                {
                    return false;
                }

                break;
            }
        }

        return TryAddAt(index, value, P.All);
    }

    private bool TryAddAt(uint index, object? value, P flags, bool isAlways = false)
    {
        if (IsFixed && !isAlways || _isLengthFixed && index >= Length)
        {
            return false;
        }

        if (!IsSlow && flags == FlagsOfItems && (index <= (uint)Count + MaxGap))
        {
            if (index == Count)
            {
                Push(value);
                return true;
            }

            if (index > Count)
            {
                SetCount((int)index + 1);
            }

            Items[index] = value;
            return true;
        }

        MakeSlow();
        base.Define(index.ToString(System.Globalization.CultureInfo.InvariantCulture), value, flags);
        _length = Math.Max(_length, index + 1);
        return true;
    }

    public override void Define(object key, object? value, P flags = P.All)
    {
        if (key is not string name || !IsArrayIndex(name, out var index))
        {
            base.Define(key, value, flags);
        }
        else if (!IsSlow && flags == FlagsOfItems && index < (uint)Count)
        {
            Items[index] = value;
        }
        else
        {
            if (!IsSlow && index < (uint)Count)
            {
                MakeSlow();
            }

            TryAddAt(index, value, flags, isAlways: true);
        }
    }

    public override bool TryDefine(object key, in Descriptor wanted)
    {
        if (key is string name)
        {
            if (name == "length" && !IsArguments)
            {
                var length = wanted.HasValue ? Runtime.ToArrayLength(wanted.Value) : Length;
                if (!CanDefine(true, Runtime.Box((double)Length), LengthFlags, wanted.HasValue ? wanted with { Value = Runtime.Box((double)length) } : wanted, true))
                {
                    return false;
                }

                var isDone = TrySetLength(length);
                _isLengthFixed |= (wanted.Given & P.Writable) != 0 && (wanted.Flags & P.Writable) == 0;
                return isDone;
            }

            if (IsArrayIndex(name, out var index))
            {
                if (index >= Length && _isLengthFixed)
                {
                    return false;
                }

                if (IsMapped)
                {
                    return TryDefineMapped(index, key, wanted);
                }
            }
        }

        return base.TryDefine(key, wanted);
    }

    public override bool Delete(object key)
    {
        if (key is string name)
        {
            if (name == "length" && !IsArguments)
            {
                return false;
            }

            if (!IsSlow && IsIndex(name, out var index))
            {
                if (index >= Count || ReferenceEquals(Items[index], Hole))
                {
                    return true;
                }

                if ((ItemFlags & P.Configurable) == 0)
                {
                    return false;
                }

                Items[index] = Hole;
                HasHoles = true;
                if (IsMapped)
                {
                    Parameters.LetGo((uint)index);
                }

                return true;
            }

            if (IsMapped && IsIndex(name, out index))
            {
                if (!base.Delete(key))
                {
                    return false;
                }

                Parameters.LetGo((uint)index);
                return true;
            }
        }

        return base.Delete(key);
    }

    /// <summary>Makes all values as they are, or makes them impossible to remove.</summary>
    internal void Lock(bool isFrozen)
    {
        ItemFlags &= isFrozen ? P.Enumerable : ~P.Configurable;
        _isLengthFixed |= isFrozen;
        Shape = Shape.Fix();
    }

    public override List<object> OwnKeys()
    {
        var keys = new List<object>(Count + Shape.Count + 1);
        for (var i = 0; i < Count; i++)
        {
            if (!ReferenceEquals(Items[i], Hole))
            {
                keys.Add(Runtime.ToStr(i));
            }
        }

        AddKeys(keys);
        if (!IsArguments)
        {
            var place = keys.FindIndex(k => k is JsSymbol || k is string name && !IsArrayIndex(name, out _));
            keys.Insert(place < 0 ? keys.Count : place, "length");
        }

        return keys;
    }
}

/// <summary>A number, text or truth value that is used as an object.</summary>
public sealed class JsWrapper(JsObject proto, object value) : JsObject(proto, s_root)
{
    private static readonly Shape s_root = Shape.NewRoot();

    public object Value { get; } = value;

    public override string Class => Value switch { string => "String", double => "Number", bool => "Boolean", JsSymbol => "Symbol", _ => "BigInt" };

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

    private bool IsOfText(object key) => Value is string text && key is string name && (name == "length" || IsIndex(name, out var index) && index < text.Length);

    public override bool TrySet(object key, object? value) => !IsOfText(key) && base.TrySet(key, value);

    public override bool TryDefine(object key, in Descriptor wanted) =>
        IsOfText(key) ? TryGetOwn(key, out var value, out var flags) && CanDefine(true, value, flags, wanted, IsExtensible) : base.TryDefine(key, wanted);

    public override bool Delete(object key) => !IsOfText(key) && base.Delete(key);

    public override List<object> OwnKeys()
    {
        var keys = Value is string text ? Enumerable.Range(0, text.Length).Select(i => (object)Runtime.ToStr(i)).ToList() : [];
        AddKeys(keys);
        if (Value is string)
        {
            var place = keys.FindIndex(k => k is JsSymbol || k is string name && !IsArrayIndex(name, out _));
            keys.Insert(place < 0 ? keys.Count : place, "length");
        }

        return keys;
    }
}

public sealed class JsError(JsObject proto) : JsObject(proto)
{
    public override string Class => "Error";
}

public sealed class JsDate(JsObject proto, double time) : JsObject(proto)
{
    public double Time { get; set; } = time;

    public override string Class => "Date";
}
