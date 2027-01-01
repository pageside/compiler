using System.Buffers.Binary;
using System.Numerics;

namespace Pageside.Engine;

/// <summary>How numbers are kept in a buffer.</summary>
internal enum NumberKind { Int8, Uint8, Uint8Clamped, Int16, Uint16, Int32, Uint32, Float16, Float32, Float64, BigInt64, BigUint64 }

internal static class Numbers
{
    public static int SizeOf(NumberKind kind) => kind switch
    {
        NumberKind.Int8 or NumberKind.Uint8 or NumberKind.Uint8Clamped => 1,
        NumberKind.Int16 or NumberKind.Uint16 or NumberKind.Float16 => 2,
        NumberKind.Int32 or NumberKind.Uint32 or NumberKind.Float32 => 4,
        _ => 8,
    };

    public static bool IsBig(NumberKind kind) => kind >= NumberKind.BigInt64;

    public static object Read(ReadOnlySpan<byte> from, NumberKind kind, bool isLittle = true)
    {
        switch (kind)
        {
            case NumberKind.Int8: return Runtime.Box((int)(sbyte)from[0]);
            case NumberKind.Uint8 or NumberKind.Uint8Clamped: return Runtime.Box((int)from[0]);
            case NumberKind.Int16: return Runtime.Box((int)(isLittle ? BinaryPrimitives.ReadInt16LittleEndian(from) : BinaryPrimitives.ReadInt16BigEndian(from)));
            case NumberKind.Uint16: return Runtime.Box((int)(isLittle ? BinaryPrimitives.ReadUInt16LittleEndian(from) : BinaryPrimitives.ReadUInt16BigEndian(from)));
            case NumberKind.Int32: return Runtime.Box(isLittle ? BinaryPrimitives.ReadInt32LittleEndian(from) : BinaryPrimitives.ReadInt32BigEndian(from));
            case NumberKind.Uint32: return Runtime.Box((double)(isLittle ? BinaryPrimitives.ReadUInt32LittleEndian(from) : BinaryPrimitives.ReadUInt32BigEndian(from)));
            case NumberKind.Float16: return Runtime.Box((double)(isLittle ? BinaryPrimitives.ReadHalfLittleEndian(from) : BinaryPrimitives.ReadHalfBigEndian(from)));
            case NumberKind.Float32: return Runtime.Box((double)(isLittle ? BinaryPrimitives.ReadSingleLittleEndian(from) : BinaryPrimitives.ReadSingleBigEndian(from)));
            case NumberKind.Float64: return Runtime.Box(isLittle ? BinaryPrimitives.ReadDoubleLittleEndian(from) : BinaryPrimitives.ReadDoubleBigEndian(from));
            case NumberKind.BigInt64: return (BigInteger)(isLittle ? BinaryPrimitives.ReadInt64LittleEndian(from) : BinaryPrimitives.ReadInt64BigEndian(from));
            default: return (BigInteger)(isLittle ? BinaryPrimitives.ReadUInt64LittleEndian(from) : BinaryPrimitives.ReadUInt64BigEndian(from));
        }
    }

    /// <summary>The number that a value is, before it is made to fit.</summary>
    public static object Convert(object? value, NumberKind kind) => IsBig(kind) ? Runtime.ToBigInt(value) : Runtime.Box(Runtime.ToNumber(value));

    public static void Write(Span<byte> to, NumberKind kind, object number, bool isLittle = true)
    {
        if (number is BigInteger big)
        {
            var bits = (ulong)(big & ulong.MaxValue);
            if (isLittle)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(to, bits);
            }
            else
            {
                BinaryPrimitives.WriteUInt64BigEndian(to, bits);
            }

            return;
        }

        var value = (double)number;
        switch (kind)
        {
            case NumberKind.Int8 or NumberKind.Uint8:
                to[0] = (byte)Runtime.ToInt32(value);
                break;
            case NumberKind.Uint8Clamped:
                to[0] = double.IsNaN(value) ? (byte)0 : (byte)Math.Round(Math.Clamp(value, 0, 255), MidpointRounding.ToEven);
                break;
            case NumberKind.Int16 or NumberKind.Uint16:
                Write16(to, (ushort)Runtime.ToInt32(value), isLittle);
                break;
            case NumberKind.Float16:
                Write16(to, BitConverter.HalfToUInt16Bits((Half)value), isLittle);
                break;
            case NumberKind.Int32 or NumberKind.Uint32:
                Write32(to, (uint)Runtime.ToInt32(value), isLittle);
                break;
            case NumberKind.Float32:
                Write32(to, BitConverter.SingleToUInt32Bits((float)value), isLittle);
                break;
            case NumberKind.Float64 when isLittle:
                BinaryPrimitives.WriteDoubleLittleEndian(to, value);
                break;
            default:
                BinaryPrimitives.WriteDoubleBigEndian(to, value);
                break;
        }
    }

    private static void Write16(Span<byte> to, ushort bits, bool isLittle)
    {
        if (isLittle)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(to, bits);
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(to, bits);
        }
    }

    private static void Write32(Span<byte> to, uint bits, bool isLittle)
    {
        if (isLittle)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(to, bits);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(to, bits);
        }
    }
}

/// <summary>An ArrayBuffer, or a SharedArrayBuffer.</summary>
internal sealed class JsBuffer(JsObject proto, byte[] bytes, int? most = null, bool isShared = false) : JsObject(proto)
{
    /// <summary>More than this isn't given to one script.</summary>
    private const double MaxLength = 1 << 30;

    private byte[]? _bytes = bytes;

    public override string Class => IsShared ? "SharedArrayBuffer" : "ArrayBuffer";

    /// <summary>Whether it is a SharedArrayBuffer, which can't be taken away or become shorter.</summary>
    public bool IsShared => isShared;

    /// <summary>How long it can become, if it can change.</summary>
    public int? Most { get; } = most;

    /// <summary>Whether its bytes were given to another one.</summary>
    public bool IsDetached => _bytes is null;

    public int Length => _bytes?.Length ?? 0;

    public Span<byte> Bytes => _bytes ?? throw Runtime.TypeError("Cannot perform the operation on a detached ArrayBuffer");

    public static byte[] New(double length) => length <= MaxLength ? new byte[(int)length] : throw Runtime.RangeError("Array buffer allocation failed");

    public static JsBuffer New(JsObject proto, double length, double? most, bool isShared = false)
    {
        if (most is { } max && (length > max || max > MaxLength))
        {
            throw Runtime.RangeError("Invalid array buffer max length");
        }

        return new(proto, New(length), (int?)most, isShared);
    }

    public void Resize(int length) => Array.Resize(ref _bytes, length);

    public void Detach() => _bytes = null;
}

/// <summary>Any of the typed arrays, such as Uint8Array.</summary>
internal sealed class JsTyped : JsObject
{
    private static readonly Shape s_root = Shape.NewRoot();

    /// <summary>The length, or -1 if it follows the length of the buffer.</summary>
    private readonly int _length;

    public JsTyped(JsObject proto, JsBuffer buffer, NumberKind kind, int offset, int length)
        : base(proto, s_root) => (Buffer, Kind, Offset, _length, Size) = (buffer, kind, offset, length, Numbers.SizeOf(kind));

    public JsBuffer Buffer { get; }
    public NumberKind Kind { get; }
    public int Offset { get; }

    /// <summary>The bytes for each number.</summary>
    public int Size { get; }

    public bool IsFollowing => _length < 0;

    /// <summary>Whether the buffer has become too short.</summary>
    public bool IsOutside => Buffer.IsDetached || Offset > Buffer.Length || _length >= 0 && Offset + (long)_length * Size > Buffer.Length;

    public int Length => IsOutside ? 0 : _length >= 0 ? _length : (Buffer.Length - Offset) / Size;

    public string Name => $"{Kind}Array";

    /// <summary>The bytes from the first number to the last.</summary>
    public Span<byte> Bytes => Buffer.Bytes.Slice(Offset, Length * Size);

    internal override bool IsSpecial => true;

    public object? At(int index) => (uint)index < (uint)Length ? Numbers.Read(Buffer.Bytes[(Offset + index * Size)..], Kind) : null;

    public void SetAt(int index, object? value) => Write(index, Numbers.Convert(value, Kind));

    /// <summary>Writes a number that is of the right type. Outside there is nothing to write to, and that is no error.</summary>
    public void Write(int index, object number)
    {
        if ((uint)index < (uint)Length)
        {
            Numbers.Write(Buffer.Bytes[(Offset + index * Size)..], Kind, number);
        }
    }

    // Every text that is a number is a place, and never an ordinary property. Those that no array can have are -1.
    private static bool IsPlace(object key, out int index)
    {
        index = -1;
        if (key is not string { Length: > 0 } name || name[0] is not (>= '0' and <= '9' or '-' or 'I' or 'N'))
        {
            return false;
        }

        if (IsIndex(name, out index))
        {
            return true;
        }

        index = -1;
        return name == "-0" || Runtime.ToStr(Runtime.ToNumber(name)) == name;
    }

    private bool IsInside(int index) => (uint)index < (uint)Length;

    public override bool PreventExtensions() => !IsFollowing && (Buffer.Most is null || Buffer.IsShared) && base.PreventExtensions();

    public override bool TryGetOwn(object key, out object? value, out P flags)
    {
        if (!IsPlace(key, out var index))
        {
            return base.TryGetOwn(key, out value, out flags);
        }

        (value, flags) = (At(index), P.All);
        return IsInside(index);
    }

    public override object? Get(object key, object? receiver) => IsPlace(key, out var index) ? At(index) : base.Get(key, receiver);

    public override bool Has(object key) => IsPlace(key, out var index) ? IsInside(index) : base.Has(key);

    public override bool TrySet(object key, object? value)
    {
        if (!IsPlace(key, out var index))
        {
            return base.TrySet(key, value);
        }

        SetAt(index, value);
        return true;
    }

    public override bool TrySet(object key, object? value, object? receiver) =>
        IsPlace(key, out var index) && !ReferenceEquals(receiver, this) ? !IsInside(index) || SetOn(receiver, key, value) : base.TrySet(key, value, receiver);

    public override void Define(object key, object? value, P flags = P.All)
    {
        if (IsPlace(key, out var index))
        {
            SetAt(index, value);
        }
        else
        {
            base.Define(key, value, flags);
        }
    }

    public override bool TryDefine(object key, in Descriptor wanted)
    {
        if (!IsPlace(key, out var index))
        {
            return base.TryDefine(key, wanted);
        }

        if (!IsInside(index) || wanted.IsAccessor || (wanted.Flags & wanted.Given & P.All) != (wanted.Given & P.All))
        {
            return false;
        }

        if (wanted.HasValue)
        {
            SetAt(index, wanted.Value);
        }

        return true;
    }

    public override bool Delete(object key) => IsPlace(key, out var index) ? !IsInside(index) : base.Delete(key);

    public override List<object> OwnKeys()
    {
        var keys = Enumerable.Range(0, Length).Select(i => (object)Runtime.ToStr(i)).ToList();
        AddKeys(keys);
        return keys;
    }
}

/// <summary>A DataView.</summary>
internal sealed class JsView(JsObject proto, JsBuffer buffer, int offset, int length) : JsObject(proto)
{
    public JsBuffer Buffer => buffer;

    public int Offset => offset;

    public override string Class => "DataView";

    public bool IsOutside => buffer.IsDetached || offset > buffer.Length || length >= 0 && (long)offset + length > buffer.Length;

    public int Length => IsOutside ? 0 : length >= 0 ? length : buffer.Length - offset;
}

public sealed partial class Realm
{
    private JsObject BufferPrototype { get; } = new(null);

    private JsFunction _bufferType = null!;

    private readonly Dictionary<NumberKind, JsFunction> _typedTypes = [];

    private JsBuffer NewBuffer(double length) => new(BufferPrototype, JsBuffer.New(length));

    /// <summary>A new typed array of a kind, as this realm makes it.</summary>
    private JsTyped NewTyped(NumberKind kind, double length) =>
        new((JsObject)_typedTypes[kind].Get("prototype")!, NewBuffer(length * Numbers.SizeOf(kind)), kind, 0, (int)length);

    private void AddBuffer(bool isShared)
    {
        var p = isShared ? new(ObjectPrototype) : BufferPrototype;
        p.SetProto(ObjectPrototype);
        var name = isShared ? "SharedArrayBuffer" : "ArrayBuffer";
        static double? MostOf(object? options) => options is JsObject o && o.Get("maxByteLength") is { } most ? Runtime.ToIndex(most, "Invalid array buffer max length") : null;
        var type = Constructor(name, 1, p, null, (target, a) =>
        {
            var length = Runtime.ToIndex(a[0], "Array buffer allocation failed");
            var most = MostOf(a[1]);
            return length > most ? throw Runtime.RangeError("Invalid array buffer max length") : JsBuffer.New(PrototypeFor(target, p), length, most, isShared);
        }, findsPrototype: true);
        Getter(type, JsSymbol.Species, (self, _) => self);
        Tag(p, name);

        JsBuffer Self(object? self) => self is JsBuffer buffer && buffer.IsShared == isShared ? buffer : throw Runtime.TypeError($"Method called on incompatible receiver {Runtime.Describe(self)}");
        static JsBuffer Attached(JsBuffer buffer) => buffer.IsDetached ? throw Runtime.TypeError("Cannot perform the operation on a detached ArrayBuffer") : buffer;
        Getter(p, "byteLength", (self, _) => Runtime.Box(Self(self).Length));
        Getter(p, "maxByteLength", (self, _) => Runtime.Box(Self(self).IsDetached ? 0 : Self(self).Most ?? Self(self).Length));
        Getter(p, isShared ? "growable" : "resizable", (self, _) => Runtime.Box(Self(self).Most is not null));
        Method(p, isShared ? "grow" : "resize", 1, (self, a) =>
        {
            var buffer = Self(self);
            var most = buffer.Most ?? throw Runtime.TypeError($"The {name} can't change its length");
            var length = Runtime.ToIndex(a[0], "Invalid array buffer length");
            Attached(buffer).Resize(length <= most && (!isShared || length >= buffer.Length) ? (int)length : throw Runtime.RangeError("Invalid array buffer length"));
            return null;
        });
        Method(p, "slice", 2, (self, a) =>
        {
            var from = Attached(Self(self));
            var (start, end) = (Clamp(a[0], from.Length, 0), Clamp(a[1], from.Length, from.Length));
            var length = Math.Max(0, end - start);
            var species = SpeciesOf(from, type);
            var made = Runtime.Construct(species, null, [Runtime.Box(length)]) is JsBuffer buffer && buffer.IsShared == isShared ? buffer
                : throw Runtime.TypeError($"The species constructor did not give {(isShared ? "a" : "an")} {name}");
            if (Attached(made) == from || made.Length < length)
            {
                throw Runtime.TypeError($"The species constructor gave {(isShared ? "a" : "an")} {name} that can't be used");
            }

            Attached(from);
            if (start < from.Length)
            {
                from.Bytes[(int)start..(int)Math.Min(start + length, from.Length)].CopyTo(made.Bytes);
            }

            return made;
        });
        if (isShared)
        {
            return;
        }

        _bufferType = type;
        Method(type, "isView", 1, (_, a) => Runtime.Box(a[0] is JsTyped or JsView));
        Getter(p, "detached", (self, _) => Runtime.Box(Self(self).IsDetached));
        foreach (var isFixed in (ReadOnlySpan<bool>)[false, true])
        {
            Method(p, isFixed ? "transferToFixedLength" : "transfer", 0, (self, a) =>
            {
                var from = Self(self);
                var length = a[0] is null ? from.Length : Runtime.ToIndex(a[0], "Invalid array buffer length");
                Attached(from);
                var made = JsBuffer.New(p, length, isFixed ? null : from.Most);
                from.Bytes[..Math.Min(from.Length, made.Length)].CopyTo(made.Bytes);
                from.Detach();
                return made;
            });
        }
    }

    private void AddView()
    {
        var p = new JsObject(ObjectPrototype);
        Constructor("DataView", 1, p, null, (target, a) =>
        {
            var buffer = a[0] as JsBuffer ?? throw Runtime.TypeError("First argument to DataView constructor must be an ArrayBuffer");
            var offset = Runtime.ToIndex(a[1], "Start offset is outside the bounds of the buffer");
            if (buffer.IsDetached)
            {
                throw Runtime.TypeError("Cannot perform DataView on a detached ArrayBuffer");
            }

            if (offset > buffer.Length)
            {
                throw Runtime.RangeError($"Start offset {offset} is outside the bounds of the buffer");
            }

            var length = a[2] is null ? buffer.Most is null ? buffer.Length - offset : -1 : Runtime.ToIndex(a[2], "Invalid DataView length");
            if (offset + length > buffer.Length)
            {
                throw Runtime.RangeError($"Invalid DataView length {length}");
            }

            // Finding the prototype can change the buffer.
            var made = new JsView(PrototypeFor(target, p), buffer, (int)offset, (int)length);
            return !made.IsOutside ? made : throw (buffer.IsDetached ? Runtime.TypeError("Cannot perform DataView on a detached ArrayBuffer") : Runtime.RangeError("The DataView is outside the bounds of the buffer"));
        }, findsPrototype: true);
        Tag(p, "DataView");
        static JsView Self(object? self) => self as JsView ?? throw Runtime.TypeError($"Method called on incompatible receiver {Runtime.Describe(self)}");
        Getter(p, "buffer", (self, _) => Self(self).Buffer);
        Getter(p, "byteLength", (self, _) => Runtime.Box(Self(self).Length));
        Getter(p, "byteOffset", (self, _) => Runtime.Box(Self(self).IsOutside ? 0 : Self(self).Offset));
        static int LengthOf(JsView view) => view.IsOutside ? throw Runtime.TypeError("The DataView is outside of its buffer") : view.Length;
        foreach (var kind in Enum.GetValues<NumberKind>())
        {
            if (kind == NumberKind.Uint8Clamped)
            {
                continue;
            }

            var size = Numbers.SizeOf(kind);
            Method(p, $"get{kind}", 1, (self, a) =>
            {
                var view = Self(self);
                var place = Runtime.ToIndex(a[0], "Offset is outside the bounds of the DataView");
                var isLittle = Runtime.Truthy(a[1]);
                return place + size > LengthOf(view) ? throw Runtime.RangeError("Offset is outside the bounds of the DataView")
                    : Numbers.Read(view.Buffer.Bytes[(view.Offset + (int)place)..], kind, isLittle);
            });
            Method(p, $"set{kind}", 2, (self, a) =>
            {
                var view = Self(self);
                var place = Runtime.ToIndex(a[0], "Offset is outside the bounds of the DataView");
                var number = Numbers.Convert(a[1], kind);
                var isLittle = Runtime.Truthy(a[2]);
                Numbers.Write(place + size > LengthOf(view) ? throw Runtime.RangeError("Offset is outside the bounds of the DataView") : view.Buffer.Bytes[(view.Offset + (int)place)..], kind, number, isLittle);
                return null;
            });
        }
    }

    // The typed arrays

    private static JsTyped TypedIn(object? self) => self as JsTyped ?? throw Runtime.TypeError("this is not a typed array.");

    /// <summary>A typed array whose buffer still has all that it needs.</summary>
    private static JsTyped Usable(object? value) => TypedIn(value) is { IsOutside: false } typed ? typed : throw Runtime.TypeError("Cannot perform the operation on a detached ArrayBuffer");

    private static JsTyped MakeTyped(object? type, ReadOnlySpan<object?> arguments)
    {
        var made = Usable(Runtime.Construct(type, null, arguments));
        return arguments is [double length] && made.Length < length ? throw Runtime.TypeError("The constructor gave a typed array that is too short") : made;
    }

    private JsTyped TypedLike(JsTyped from, params ReadOnlySpan<object?> arguments)
    {
        var usual = _typedTypes[from.Kind];
        var species = SpeciesOf(from, usual);
        var made = MakeTyped(species ?? usual, arguments);
        return Numbers.IsBig(made.Kind) == Numbers.IsBig(from.Kind) ? made : throw Runtime.TypeError("Cannot mix BigInt and other types, use explicit conversions");
    }

    private void AddTyped()
    {
        AddBuffer(isShared: false);
        AddBuffer(isShared: true);
        AddView();
        var p = new JsObject(ObjectPrototype);
        var type = new NativeFunction(this, "TypedArray", 0, (_, _) => throw Runtime.TypeError("Abstract class TypedArray not directly constructable"),
            (_, _) => throw Runtime.TypeError("Abstract class TypedArray not directly constructable"));
        type.SetPrototype(p, P.None);
        p.Define("constructor", type, P.Hidden);
        Getter(type, JsSymbol.Species, (self, _) => self);
        Method(type, "of", 0, (self, a) =>
        {
            var made = MakeTyped(Runtime.IsConstructor(self) ? self : throw Runtime.TypeError($"{Runtime.Describe(self)} is not a constructor"), [Runtime.Box(a.Count)]);
            for (var i = 0; i < a.Count; i++)
            {
                made.SetAt(i, a[i]);
            }

            return made;
        });
        Method(type, "from", 1, (self, a) =>
        {
            var constructor = Runtime.IsConstructor(self) ? self : throw Runtime.TypeError($"{Runtime.Describe(self)} is not a constructor");
            var convert = a[1] is null ? null : CheckFunction(a[1]);
            var values = Runtime.GetMethod(a[0], JsSymbol.Iterator) is { } method ? ToList(a[0], method) : null;
            var list = values is null ? Runtime.ToObject(a[0]) : null;
            var length = values?.Count ?? Runtime.LengthOf(list!);
            var made = MakeTyped(constructor, [Runtime.Box(length)]);
            for (var i = 0; i < length; i++)
            {
                var value = values is null ? At(list!, i) : values[i];
                made.SetAt(i, convert is null ? value : Runtime.Call(convert, a[2], value, Runtime.Box(i)));
            }

            return made;
        });

        Getter(p, "buffer", (self, _) => TypedIn(self).Buffer);
        Getter(p, "byteLength", (self, _) => TypedIn(self) is var typed ? Runtime.Box(typed.Length * typed.Size) : null);
        Getter(p, "byteOffset", (self, _) => Runtime.Box(TypedIn(self).IsOutside ? 0 : TypedIn(self).Offset));
        Getter(p, "length", (self, _) => Runtime.Box(TypedIn(self).Length));
        Getter(p, JsSymbol.ToStringTag, (self, _) => (self as JsTyped)?.Name);
        AddListMethods(p, Usable, o => ((JsTyped)o).Length, isTyped: true);
        AddTypedChanges(p);
        AddTypedCopies(p);
        p.Define("toString", ArrayPrototype.Get("toString"), P.Hidden);

        foreach (var kind in Enum.GetValues<NumberKind>())
        {
            var prototype = new JsObject(p);
            var size = Runtime.Box(Numbers.SizeOf(kind));
            var made = Constructor($"{kind}Array", 3, prototype, null, (target, a) => MakeTyped(kind, PrototypeFor(target, prototype), a), findsPrototype: true);
            made.SetProto(type);
            made.Define("BYTES_PER_ELEMENT", size, P.None);
            prototype.Define("BYTES_PER_ELEMENT", size, P.None);
            _typedTypes[kind] = made;
        }

        AddByteText();
        AddAtomics();
    }

    private JsTyped MakeTyped(NumberKind kind, JsObject prototype, Args a)
    {
        var size = Numbers.SizeOf(kind);
        JsTyped Empty(double length) => new(prototype, NewBuffer(length * size), kind, 0, (int)length);
        switch (a[0])
        {
            case JsBuffer buffer:
                var offset = Runtime.ToIndex(a[1], "Start offset is too large");
                if (offset % size != 0)
                {
                    throw Runtime.RangeError($"start offset of {kind}Array should be a multiple of {size}");
                }

                var length = a[2] is null ? -1 : Runtime.ToIndex(a[2], $"Invalid typed array length: {Runtime.ToStr(a[2])}");
                if (buffer.IsDetached)
                {
                    throw Runtime.TypeError("Cannot perform Construct on a detached ArrayBuffer");
                }

                if (length < 0 && buffer.Most is not null)
                {
                    return offset > buffer.Length ? throw Runtime.RangeError($"Start offset {offset} is outside the bounds of the buffer") : new(prototype, buffer, kind, (int)offset, -1);
                }

                if (length < 0)
                {
                    if (buffer.Length % size != 0)
                    {
                        throw Runtime.RangeError($"byte length of {kind}Array should be a multiple of {size}");
                    }

                    length = (buffer.Length - offset) / size;
                }

                return length < 0 || offset + length * size > buffer.Length ? throw Runtime.RangeError($"Invalid typed array length: {length}") : new(prototype, buffer, kind, (int)offset, (int)length);

            case JsTyped from:
                var copy = Empty(Usable(from).Length);
                if (Numbers.IsBig(kind) != Numbers.IsBig(from.Kind))
                {
                    throw Runtime.TypeError("Cannot mix BigInt and other types, use explicit conversions");
                }

                Copy(from, copy, 0);
                return copy;

            case JsObject list:
                var values = Runtime.GetMethod(list, JsSymbol.Iterator) is { } method ? ToList(list, method) : null;
                var filled = Empty(values?.Count ?? Runtime.LengthOf(list));
                for (var i = 0; i < filled.Length; i++)
                {
                    filled.SetAt(i, values is null ? At(list, i) : values[i]);
                }

                return filled;

            default:
                return Empty(Runtime.ToIndex(a[0], $"Invalid typed array length: {(a[0] is JsSymbol ? "" : Runtime.ToStr(a[0]))}"));
        }
    }

    private static void Copy(JsTyped from, JsTyped to, int at)
    {
        if (from.Kind == to.Kind)
        {
            from.Bytes.CopyTo(to.Bytes[(at * to.Size)..]);
            return;
        }

        // They can be the same bytes, so everything is read before anything is written.
        var numbers = new object[from.Length];
        for (var i = 0; i < numbers.Length; i++)
        {
            numbers[i] = from.At(i)!;
        }

        for (var i = 0; i < numbers.Length; i++)
        {
            to.Write(at + i, numbers[i]);
        }
    }

    private void AddTypedChanges(JsObject p)
    {
        Method(p, "set", 1, (self, a) =>
        {
            var to = TypedIn(self);
            var offset = Runtime.ToInteger(a[1]);
            if (offset < 0)
            {
                throw Runtime.RangeError("offset is out of bounds");
            }

            if (a[0] is JsTyped from)
            {
                if (Usable(from).Length + offset > Usable(to).Length)
                {
                    throw Runtime.RangeError("offset is out of bounds");
                }

                if (Numbers.IsBig(from.Kind) != Numbers.IsBig(to.Kind))
                {
                    throw Runtime.TypeError("Cannot mix BigInt and other types, use explicit conversions");
                }

                Copy(from, to, (int)offset);
                return null;
            }

            var room = Usable(to).Length;
            var list = Runtime.ToObject(a[0]);
            var length = Runtime.LengthOf(list);
            if (length + offset > room)
            {
                throw Runtime.RangeError("offset is out of bounds");
            }

            for (var i = 0; i < length; i++)
            {
                to.SetAt((int)offset + i, At(list, i));
            }

            return null;
        });
        Method(p, "fill", 1, (self, a) =>
        {
            var typed = Usable(self);
            var length = typed.Length;
            var number = Numbers.Convert(a[0], typed.Kind);
            var (start, end) = (Clamp(a[1], length, 0), Clamp(a[2], length, length));
            end = Math.Min(end, Usable(typed).Length);
            for (var i = (int)start; i < end; i++)
            {
                typed.Write(i, number);
            }

            return typed;
        });
        Method(p, "copyWithin", 2, (self, a) =>
        {
            var typed = Usable(self);
            var length = typed.Length;
            var (to, from, end) = ((int)Clamp(a[0], length, 0), (int)Clamp(a[1], length, 0), (int)Clamp(a[2], length, length));
            var count = Math.Min(end - from, length - to);
            if (count > 0)
            {
                length = Usable(typed).Length;
                count = Math.Min(count, length - Math.Max(from, to));
                if (count > 0)
                {
                    typed.Bytes.Slice(from * typed.Size, count * typed.Size).CopyTo(typed.Bytes[(to * typed.Size)..]);
                }
            }

            return typed;
        });
        Method(p, "reverse", 0, (self, _) =>
        {
            var typed = Usable(self);
            for (var (low, high) = (0, typed.Length - 1); low < high; low++, high--)
            {
                var (first, last) = (typed.At(low)!, typed.At(high)!);
                typed.Write(low, last);
                typed.Write(high, first);
            }

            return typed;
        });
        Method(p, "sort", 1, (self, a) =>
        {
            var compare = a[0] is null ? null : CheckFunction(a[0]);
            var typed = Usable(self);
            var numbers = SortNumbers(typed, compare);
            for (var i = 0; i < numbers.Length; i++)
            {
                typed.Write(i, numbers[i]!);
            }

            return typed;
        });
    }

    private static object?[] SortNumbers(JsTyped typed, object? compare)
    {
        var numbers = NumbersOf(typed);
        Merge(numbers, compare is not null ? (a, b) => Runtime.ToNumber(Runtime.Call(compare, null, a, b))
            : Numbers.IsBig(typed.Kind) ? (a, b) => ((BigInteger)a!).CompareTo((BigInteger)b!)
            : (a, b) => Order((double)a!, (double)b!));
        return numbers;

        // -0 comes before 0, and what isn't a number comes last.
        static double Order(double a, double b) => a < b ? -1 : a > b ? 1 : a == b ? a == 0 ? double.IsNegative(b).CompareTo(double.IsNegative(a)) : 0 : double.IsNaN(a).CompareTo(double.IsNaN(b));
    }

    private static object?[] NumbersOf(JsTyped typed)
    {
        var numbers = new object?[typed.Length];
        for (var i = 0; i < numbers.Length; i++)
        {
            numbers[i] = typed.At(i);
        }

        return numbers;
    }

    private void AddTypedCopies(JsObject p)
    {
        Method(p, "subarray", 2, (self, a) =>
        {
            var typed = TypedIn(self);
            var length = typed.Length;
            var start = Clamp(a[0], length, 0);
            var offset = Runtime.Box((double)typed.Offset + start * typed.Size);
            if (typed.IsFollowing && a[1] is null)
            {
                return TypedLike(typed, typed.Buffer, offset);
            }

            var end = Clamp(a[1], length, length);
            return TypedLike(typed, typed.Buffer, offset, Runtime.Box(Math.Max(0, end - start)));
        });
        Method(p, "slice", 2, (self, a) =>
        {
            var typed = Usable(self);
            var length = typed.Length;
            var (start, end) = ((int)Clamp(a[0], length, 0), (int)Clamp(a[1], length, length));
            var count = Math.Max(0, end - start);
            var made = TypedLike(typed, Runtime.Box(count));
            if (count == 0)
            {
                return made;
            }

            end = Math.Min(end, Usable(typed).Length);
            if (made.Kind == typed.Kind)
            {
                // One byte at a time, because both can be in the same buffer.
                for (var i = 0; i < Math.Min((end - start) * typed.Size, made.Bytes.Length); i++)
                {
                    made.Bytes[i] = typed.Bytes[start * typed.Size + i];
                }

                return made;
            }

            for (var i = 0; start + i < end; i++)
            {
                made.SetAt(i, typed.At(start + i));
            }

            return made;
        });
        Method(p, "map", 1, (self, a) =>
        {
            var typed = Usable(self);
            var length = typed.Length;
            var function = CheckFunction(a[0]);
            var made = TypedLike(typed, Runtime.Box(length));
            for (var i = 0; i < length; i++)
            {
                made.SetAt(i, Runtime.Call(function, a[1], typed.At(i), Runtime.Box(i), typed));
            }

            return made;
        });
        Method(p, "filter", 1, (self, a) =>
        {
            var typed = Usable(self);
            var length = typed.Length;
            var function = CheckFunction(a[0]);
            var kept = new List<object?>();
            for (var i = 0; i < length; i++)
            {
                var number = typed.At(i);
                if (Runtime.Truthy(Runtime.Call(function, a[1], number, Runtime.Box(i), typed)))
                {
                    kept.Add(number);
                }
            }

            var made = TypedLike(typed, Runtime.Box(kept.Count));
            for (var i = 0; i < kept.Count; i++)
            {
                made.SetAt(i, kept[i]);
            }

            return made;
        });

        JsTyped Filled(NumberKind kind, object?[] numbers)
        {
            var made = NewTyped(kind, numbers.Length);
            for (var i = 0; i < numbers.Length; i++)
            {
                made.Write(i, numbers[i]!);
            }

            return made;
        }

        Method(p, "toReversed", 0, (self, _) =>
        {
            var typed = Usable(self);
            var numbers = NumbersOf(typed);
            System.Array.Reverse(numbers);
            return Filled(typed.Kind, numbers);
        });
        Method(p, "toSorted", 1, (self, a) =>
        {
            var compare = a[0] is null ? null : CheckFunction(a[0]);
            var typed = Usable(self);
            return Filled(typed.Kind, SortNumbers(typed, compare));
        });
        Method(p, "with", 2, (self, a) =>
        {
            var typed = Usable(self);
            var length = typed.Length;
            var index = Runtime.ToInteger(a[0]);
            index = index < 0 ? length + index : index;
            var number = Numbers.Convert(a[1], typed.Kind);
            if (index < 0 || index >= typed.Length)
            {
                throw Runtime.RangeError("Invalid typed array index");
            }

            var made = NewTyped(typed.Kind, length);
            for (var i = 0; i < length; i++)
            {
                made.SetAt(i, i == index ? number : typed.At(i));
            }

            return made;
        });
    }
}
