using System.Text;

namespace Pageside.Engine;

public sealed partial class Realm
{
    internal JsFunction ArrayType { get; private set; } = null!;

    // What tells the type of a new array, and where that is. A property never moves to another place.
    private Shape? _objectShape, _arrayShape;
    private object? _species;
    private int _constructorPlace, _speciesPlace;

    /// <summary>What is being made into text, so that an array that has itself in it comes to an end.</summary>
    private readonly List<JsObject> _joining = [];

    // Reading and writing by number, in arrays and in anything that looks like one

    private static object? At(JsObject o, double index) => Runtime.GetIndex(o, index);

    /// <summary>Whether there is a value there.</summary>
    private static bool TryAt(JsObject o, double index, out object? value)
    {
        if (o is JsArray array && index < array.Count && !ReferenceEquals(array.Items[(int)index], JsArray.Hole))
        {
            value = array.Items[(int)index];
            return true;
        }

        if (o is JsTyped typed)
        {
            value = index < int.MaxValue ? typed.At((int)index) : null;
            return value is not null;
        }

        Runtime.CheckStopped();
        var key = Runtime.ToStr(index);
        var isThere = o.Has(key);
        value = isThere ? o.Get(key) : null;
        return isThere;
    }

    private static void Put(JsObject o, double index, object? value) => Runtime.SetIndex(o, index, value, isStrict: true);

    private static void Remove(JsObject o, double index)
    {
        Runtime.CheckStopped();
        if (!o.Delete(Runtime.ToStr(index)))
        {
            throw Runtime.TypeError($"Cannot delete property '{Runtime.ToStr(index)}' of {Runtime.Describe(o)}");
        }
    }

    private static void PutLength(JsObject o, double length) => o.Set("length", Runtime.Box(length));

    /// <summary>Makes a new property, which is an error if it can't be made.</summary>
    internal static void Create(JsObject o, object key, object? value)
    {
        if (!o.TryDefine(key, Descriptor.Of(value, P.All)))
        {
            throw Runtime.TypeError($"Cannot add property {Runtime.KeyText(key)}, object is not extensible");
        }
    }

    private static void Create(JsObject o, double index, object? value)
    {
        if (o is JsArray { IsPlain: true } array && index == array.Count)
        {
            array.Push(value);
        }
        else
        {
            Create(o, Runtime.ToStr(index), value);
        }
    }

    private static object CheckFunction(object? value) => Runtime.IsCallable(value) ? value! : throw Runtime.TypeError($"{Runtime.Describe(value)} is not a function");

    private JsArray ArrayOfLength(double length) =>
        length <= uint.MaxValue ? JsArray.OfLength(ArrayPrototype, (uint)length) : throw Runtime.RangeError("Invalid array length");

    /// <summary>The type of array that methods give, or null if it is the usual one.</summary>
    private object? ArraySpecies(JsObject from)
    {
        if (from is JsArray { Shape.Count: 0 } && ReferenceEquals(from.Proto, ArrayPrototype) && ReferenceEquals(ArrayPrototype.Shape, _arrayShape)
            && ReferenceEquals(ArrayPrototype.Slots[_constructorPlace], ArrayType) && ReferenceEquals(ArrayType.Slots[_speciesPlace], _species))
        {
            // Nobody has changed anything that has to do with it.
            return null;
        }

        if (!Runtime.IsArray(from))
        {
            return null;
        }

        var type = from.Get("constructor");
        if (type is JsObject constructor)
        {
            type = constructor.Get(JsSymbol.Species);
            type = type is Null ? null : type;
        }

        return type is null || ReferenceEquals(type, ArrayType) ? null
            : Runtime.IsConstructor(type) ? type : throw Runtime.TypeError("object.constructor[Symbol.species] is not a constructor");
    }

    private JsObject NewLike(JsObject from, double length) =>
        ArraySpecies(from) is { } type ? Runtime.Construct(type, null, [Runtime.Box(length)]) : length == 0 ? Array() : ArrayOfLength(length);

    private static double Clamp(object? value, double length, double missing)
    {
        if (value is null)
        {
            return missing;
        }

        // Adding 0 makes -0 into 0.
        var index = Runtime.ToInteger(value);
        return index < 0 ? Math.Max(0, length + index) : Math.Min(index + 0, length);
    }

    private void AddArray()
    {
        JsObject Make(Args a)
        {
            if (a.Count != 1)
            {
                return Array(a.ToArray());
            }

            return a[0] is double length ? ArrayOfLength(length == (uint)length ? length : throw Runtime.RangeError("Invalid array length")) : Array(a[0]);
        }

        var type = ArrayType = Constructor("Array", 1, ArrayPrototype, (_, a) => Make(a), (_, a) => Make(a));
        Getter(type, JsSymbol.Species, (self, _) => self);
        Method(type, "isArray", 1, (_, a) => Runtime.Box(Runtime.IsArray(a[0])));
        Method(type, "of", 0, (self, a) =>
        {
            var made = Runtime.IsConstructor(self) && !ReferenceEquals(self, ArrayType) ? Runtime.Construct(self, null, [Runtime.Box(a.Count)]) : Array();
            for (var i = 0; i < a.Count; i++)
            {
                Create(made, i, a[i]);
            }

            PutLength(made, a.Count);
            return made;
        });
        Method(type, "from", 1, (self, a) =>
        {
            var (from, convert, target) = (a[0], a[1], a[2]);
            if (convert is not null)
            {
                CheckFunction(convert);
            }

            var isUsual = !Runtime.IsConstructor(self) || ReferenceEquals(self, ArrayType);
            if (Runtime.IsNullish(from))
            {
                throw Runtime.TypeError($"{Runtime.Describe(from)} is not iterable");
            }

            if (Runtime.IsNullish(Runtime.Get(from, JsSymbol.Iterator)))
            {
                var list = Runtime.ToObject(from);
                var length = Runtime.LengthOf(list);
                var copy = isUsual ? length > uint.MaxValue ? throw Runtime.RangeError("Invalid array length") : Array() : Runtime.Construct(self, null, [Runtime.Box(length)]);
                for (var i = 0.0; i < length; i++)
                {
                    var value = At(list, i);
                    Create(copy, i, convert is null ? value : Runtime.Call(convert, target, value, Runtime.Box(i)));
                }

                PutLength(copy, length);
                return copy;
            }

            var made = isUsual ? Array() : Runtime.Construct(self, null, []);
            var steps = Runtime.Iterate(from);
            var count = 0;
            while (steps.MoveNext())
            {
                try
                {
                    Create(made, count, convert is null ? steps.Current : Runtime.Call(convert, target, steps.Current, Runtime.Box(count)));
                }
                catch
                {
                    steps.CloseQuietly();
                    throw;
                }

                count++;
            }

            PutLength(made, count);
            return made;
        });

        var p = ArrayPrototype;
        AddListMethods(p, self => Runtime.ToObject(self), Runtime.LengthOf, isTyped: false);
        AddChanges(p);
        AddCopies(p);
        Method(p, "toString", 0, (self, _) =>
        {
            var o = Runtime.ToObject(self);
            var join = o.Get("join");
            return Runtime.IsCallable(join) ? Runtime.Call(join, o) : Describe(o);
        });

        var hidden = new JsObject(null);
        foreach (var name in (ReadOnlySpan<string>)["at", "copyWithin", "entries", "fill", "find", "findIndex", "findLast", "findLastIndex", "flat", "flatMap", "includes", "keys", "toReversed", "toSorted", "toSpliced", "values"])
        {
            hidden.Add(name, Runtime.True, P.All);
        }

        p.Define(JsSymbol.Unscopables, hidden, P.Configurable);
        AddArrayFromAsync(type);
    }

    // Methods that change the array itself, and which typed arrays don't have.
    private void AddChanges(JsObject p)
    {
        Method(p, "push", 1, (self, a) =>
        {
            if (self is JsArray { IsPlain: true } array)
            {
                for (var i = 0; i < a.Count; i++)
                {
                    array.Push(a[i]);
                }

                return Runtime.Box(array.Count);
            }

            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            if (length + a.Count > 9007199254740991)
            {
                throw Runtime.TypeError("Pushing elements past the greatest safe length");
            }

            for (var i = 0; i < a.Count; i++)
            {
                Put(o, length++, a[i]);
            }

            PutLength(o, length);
            return Runtime.Box(length);
        });
        Method(p, "pop", 0, (self, _) =>
        {
            if (self is JsArray { IsPlain: true, Count: > 0 } array && array.Items[array.Count - 1] is var value && !ReferenceEquals(value, JsArray.Hole))
            {
                array.Items[--array.Count] = null;
                return value;
            }

            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            if (length == 0)
            {
                PutLength(o, 0);
                return null;
            }

            var last = At(o, length - 1);
            Remove(o, length - 1);
            PutLength(o, length - 1);
            return last;
        });
        Method(p, "shift", 0, (self, _) =>
        {
            if (self is JsArray { IsFull: true, Count: > 0 } array)
            {
                var value = array.Items[0];
                array.Replace(0, 1, []);
                return value;
            }

            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            if (length == 0)
            {
                PutLength(o, 0);
                return null;
            }

            var first = At(o, 0);
            Move(o, 1, 0, length - 1);
            Remove(o, length - 1);
            PutLength(o, length - 1);
            return first;
        });
        Method(p, "unshift", 1, (self, a) =>
        {
            if (self is JsArray { IsFull: true } array)
            {
                array.Replace(0, 0, a.ToArray());
                return Runtime.Box(array.Count);
            }

            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            if (a.Count > 0)
            {
                if (length + a.Count > 9007199254740991)
                {
                    throw Runtime.TypeError("Unshifting elements past the greatest safe length");
                }

                Move(o, 0, a.Count, length);
                for (var i = 0; i < a.Count; i++)
                {
                    Put(o, i, a[i]);
                }
            }

            PutLength(o, length + a.Count);
            return Runtime.Box(length + a.Count);
        });
        Method(p, "splice", 2, (self, a) =>
        {
            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            var start = Clamp(a[0], length, 0);
            var count = a.Count == 0 ? 0 : a.Count == 1 ? length - start : Math.Clamp(Runtime.ToInteger(a[1]) + 0, 0, length - start);
            var with = a.ToArray(2);
            if (o is JsArray { IsFull: true } array && length == array.Count && ArraySpecies(o) is null)
            {
                var gone = Array(array.Values.Slice((int)start, (int)count));
                array.Replace((int)start, (int)count, with);
                return gone;
            }

            if (length + with.Length - count > 9007199254740991)
            {
                throw Runtime.TypeError("The array would be longer than the greatest safe length");
            }

            var removed = NewLike(o, count);
            for (var i = 0.0; i < count; i++)
            {
                if (TryAt(o, start + i, out var value))
                {
                    Create(removed, i, value);
                }
            }

            PutLength(removed, count);
            if (with.Length != count)
            {
                Move(o, start + count, start + with.Length, length - start - count);
                for (var i = length; i > length - count + with.Length; i--)
                {
                    Remove(o, i - 1);
                }
            }

            for (var i = 0; i < with.Length; i++)
            {
                Put(o, start + i, with[i]);
            }

            PutLength(o, length - count + with.Length);
            return removed;
        });

        // The values are moved in the order that doesn't write over any that is still to be moved.
        static void Move(JsObject o, double from, double to, double count)
        {
            var isBackwards = from < to;
            for (var i = isBackwards ? count - 1 : 0; isBackwards ? i >= 0 : i < count; i += isBackwards ? -1 : 1)
            {
                if (TryAt(o, from + i, out var value))
                {
                    Put(o, to + i, value);
                }
                else
                {
                    Remove(o, to + i);
                }
            }
        }

        Method(p, "reverse", 0, (self, _) =>
        {
            if (self is JsArray { IsFull: true } array)
            {
                array.Items.AsSpan(0, array.Count).Reverse();
                return self;
            }

            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            for (var (low, high) = (0.0, length - 1); low < high; low++, high--)
            {
                var (hasLow, hasHigh) = (TryAt(o, low, out var first), TryAt(o, high, out var last));
                if (hasHigh)
                {
                    Put(o, low, last);
                }
                else if (hasLow)
                {
                    Remove(o, low);
                }

                if (hasLow)
                {
                    Put(o, high, first);
                }
                else if (hasHigh)
                {
                    Remove(o, high);
                }
            }

            return o;
        });
        Method(p, "sort", 1, (self, a) =>
        {
            var compare = a[0] is null ? null : CheckFunction(a[0]);
            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            if (length < 2)
            {
                return o;
            }

            var values = new List<object?>();
            for (var i = 0.0; i < length; i++)
            {
                if (TryAt(o, i, out var value))
                {
                    values.Add(value);
                }
            }

            var sorted = Sort([.. values], compare);
            if (o is JsArray { IsFull: true } array && array.Count == sorted.Length)
            {
                sorted.CopyTo(array.Items, 0);
                return o;
            }

            for (var i = 0; i < sorted.Length; i++)
            {
                Put(o, i, sorted[i]);
            }

            for (double i = sorted.Length; i < length; i++)
            {
                Runtime.CheckStopped();
                if (o.Has(Runtime.ToStr(i)))
                {
                    Remove(o, i);
                }
            }

            return o;
        });
        Method(p, "fill", 1, (self, a) =>
        {
            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            var (i, end) = (Clamp(a[1], length, 0), Clamp(a[2], length, length));
            if (o is JsArray { IsPlain: true } array && end <= array.Count)
            {
                if (i < end)
                {
                    array.Items.AsSpan((int)i, (int)(end - i)).Fill(a[0]);
                }

                return o;
            }

            for (; i < end; i++)
            {
                Put(o, i, a[0]);
            }

            return o;
        });
        Method(p, "copyWithin", 2, (self, a) =>
        {
            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            var (to, from, end) = (Clamp(a[0], length, 0), Clamp(a[1], length, 0), Clamp(a[2], length, length));
            Move(o, from, to, Math.Min(end - from, length - to));
            return o;
        });
    }

    // Methods that give a new array.
    private void AddCopies(JsObject p)
    {
        Method(p, "slice", 2, (self, a) =>
        {
            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            var (start, end) = (Clamp(a[0], length, 0), Clamp(a[1], length, length));
            var count = Math.Max(0, end - start);
            var species = ArraySpecies(o);
            if (species is null && o is JsArray { IsSlow: false, HasHoles: false } array && end <= array.Count)
            {
                return Array(array.Items.AsSpan((int)start, (int)count));
            }

            var made = species is null ? ArrayOfLength(count) : Runtime.Construct(species, null, [Runtime.Box(count)]);
            for (var i = 0.0; i < count; i++)
            {
                if (TryAt(o, start + i, out var value))
                {
                    Create(made, i, value);
                }
            }

            PutLength(made, count);
            return made;
        });
        Method(p, "concat", 1, (self, a) =>
        {
            var o = Runtime.ToObject(self);
            var made = NewLike(o, 0);
            var count = 0.0;
            for (var i = -1; i < a.Count; i++)
            {
                var item = i < 0 ? o : a[i];
                if (item is not JsObject from || !IsSpreadable(from))
                {
                    if (count >= 9007199254740991)
                    {
                        throw Runtime.TypeError("The array would be longer than the greatest safe length");
                    }

                    Create(made, count++, item);
                    continue;
                }

                var length = Runtime.LengthOf(from);
                if (from is JsArray { IsSlow: false, HasHoles: false } array && made is JsArray { IsPlain: true } to && to.Count == count)
                {
                    to.AppendAll(array.Values);
                    count += length;
                    continue;
                }

                if (count + length > 9007199254740991)
                {
                    throw Runtime.TypeError("The array would be longer than the greatest safe length");
                }

                for (var k = 0.0; k < length; k++)
                {
                    if (TryAt(from, k, out var value))
                    {
                        Create(made, count + k, value);
                    }
                }

                count += length;
            }

            PutLength(made, count);
            return made;

            static bool IsSpreadable(JsObject o) => o.Get(JsSymbol.IsConcatSpreadable) is { } says ? Runtime.Truthy(says) : Runtime.IsArray(o);
        });
        Method(p, "map", 1, (self, a) =>
        {
            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            var (function, target) = (CheckFunction(a[0]), a[1]);
            if (ArraySpecies(o) is { } species)
            {
                var made = Runtime.Construct(species, null, [Runtime.Box(length)]);
                for (var i = 0.0; i < length; i++)
                {
                    if (TryAt(o, i, out var value))
                    {
                        Create(made, i, Runtime.Call(function, target, value, Runtime.Box(i), o));
                    }
                }

                return made;
            }

            if (length > 1 << 25)
            {
                var made = ArrayOfLength(length);
                for (var i = 0.0; i < length; i++)
                {
                    if (TryAt(o, i, out var value))
                    {
                        Create(made, i, Runtime.Call(function, target, value, Runtime.Box(i), o));
                    }
                }

                return made;
            }

            var results = new object?[(int)length];
            var hasHoles = false;
            for (var i = 0; i < results.Length; i++)
            {
                if (TryAt(o, i, out var value))
                {
                    results[i] = Runtime.Call(function, target, value, Runtime.Box(i), o);
                }
                else
                {
                    results[i] = JsArray.Hole;
                    hasHoles = true;
                }
            }

            return new JsArray(ArrayPrototype, results, results.Length, hasHoles: hasHoles);
        });
        Method(p, "filter", 1, (self, a) =>
        {
            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            var (function, target) = (CheckFunction(a[0]), a[1]);
            var made = NewLike(o, 0);
            var count = 0;
            for (var i = 0.0; i < length; i++)
            {
                if (TryAt(o, i, out var value) && Runtime.Truthy(Runtime.Call(function, target, value, Runtime.Box(i), o)))
                {
                    Create(made, count++, value);
                }
            }

            return made;
        });
        Method(p, "flat", 0, (self, a) =>
        {
            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            var depth = a[0] is null ? 1 : Runtime.ToInteger(a[0]);
            var made = NewLike(o, 0);
            Flatten(made, o, length, 0, depth, null, null);
            return made;
        });
        Method(p, "flatMap", 1, (self, a) =>
        {
            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            var function = CheckFunction(a[0]);
            var made = NewLike(o, 0);
            Flatten(made, o, length, 0, 1, function, a[1]);
            return made;
        });
        static double Flatten(JsObject to, JsObject from, double length, double count, double depth, object? function, object? target)
        {
            Runtime.EnsureStack();
            for (var i = 0.0; i < length; i++)
            {
                if (!TryAt(from, i, out var value))
                {
                    continue;
                }

                value = function is null ? value : Runtime.Call(function, target, value, Runtime.Box(i), from);
                if (depth > 0 && Runtime.IsArray(value))
                {
                    count = Flatten(to, (JsObject)value!, Runtime.LengthOf((JsObject)value!), count, depth - 1, null, null);
                }
                else
                {
                    Create(to, count++, value);
                }
            }

            return count;
        }

        object?[] Copy(object? self)
        {
            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            return length > uint.MaxValue ? throw Runtime.RangeError("Invalid array length") : CopyOf(o, length);
        }

        Method(p, "toReversed", 0, (self, _) =>
        {
            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            var copy = new object?[length > uint.MaxValue ? throw Runtime.RangeError("Invalid array length") : Runtime.ToLength(length, "Invalid array length")];
            for (var i = 0; i < copy.Length; i++)
            {
                copy[i] = At(o, copy.Length - 1 - i);
            }

            return new JsArray(ArrayPrototype, copy);
        });
        Method(p, "toSorted", 1, (self, a) =>
        {
            var compare = a[0] is null ? null : CheckFunction(a[0]);
            return new JsArray(ArrayPrototype, Sort(Copy(self), compare));
        });
        Method(p, "toSpliced", 2, (self, a) =>
        {
            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            var start = Clamp(a[0], length, 0);
            var count = a.Count == 0 ? 0 : a.Count == 1 ? length - start : Math.Clamp(Runtime.ToInteger(a[1]) + 0, 0, length - start);
            var with = a.ToArray(2);
            if (length + with.Length - count is var total && total > uint.MaxValue)
            {
                throw total > 9007199254740991 ? Runtime.TypeError("The array would be longer than the greatest safe length") : Runtime.RangeError("Invalid array length");
            }

            var made = Array();
            for (var i = 0.0; i < length; i++)
            {
                if (i == start)
                {
                    made.AppendAll(with);
                    i += count;
                    if (i >= length)
                    {
                        break;
                    }
                }

                made.Push(At(o, i));
            }

            if (start >= length)
            {
                made.AppendAll(with);
            }

            return made;
        });
        Method(p, "with", 2, (self, a) =>
        {
            var o = Runtime.ToObject(self);
            var length = Runtime.LengthOf(o);
            var index = Runtime.ToInteger(a[0]);
            index = index < 0 ? length + index : index;
            if (length > uint.MaxValue || index < 0 || index >= length)
            {
                throw Runtime.RangeError(length > uint.MaxValue ? "Invalid array length" : "Invalid index");
            }

            var copy = CopyOf(o, length, (int)index);
            copy[(int)index] = a[1];
            return new JsArray(ArrayPrototype, copy);
        });
    }

    private static object?[] CopyOf(JsObject o, double length, int except = -1)
    {
        var copy = new object?[Runtime.ToLength(length, "Invalid array length")];
        for (var i = 0; i < copy.Length; i++)
        {
            copy[i] = i == except ? null : At(o, i);
        }

        return copy;
    }

    /// <summary>Methods that only read, which arrays and typed arrays both have. The arrays in the standard skip places without a value, but typed arrays have none.</summary>
    private void AddListMethods(JsObject p, Func<object?, JsObject> open, Func<JsObject, double> lengthOf, bool isTyped)
    {
        // One that has become shorter meanwhile gives undefined, except when somebody looks for a value.
        bool Find(JsObject o, double index, out object? value) => TryAt(o, index, out value) || isTyped;
        void Each(string name, Func<JsObject, double, Func<double, object?, object?>, object?> code) => Method(p, name, 1, (self, a) =>
        {
            var o = open(self);
            var length = lengthOf(o);
            var (function, target) = (CheckFunction(a[0]), a[1]);
            return code(o, length, (i, value) => Runtime.Call(function, target, value, Runtime.Box(i), o));
        });
        Method(p, "forEach", 1, (self, a) =>
        {
            var o = open(self);
            var length = lengthOf(o);
            var (function, target) = (CheckFunction(a[0]), a[1]);
            for (var i = 0.0; i < length; i++)
            {
                if (Find(o, i, out var value))
                {
                    Runtime.Call(function, target, value, Runtime.Box(i), o);
                }
            }

            return null;
        });
        foreach (var wanted in (ReadOnlySpan<bool>)[true, false])
        {
            Each(wanted ? "some" : "every", (o, length, call) =>
            {
                for (var i = 0.0; i < length; i++)
                {
                    if (Find(o, i, out var value) && Runtime.Truthy(call(i, value)) == wanted)
                    {
                        return Runtime.Box(wanted);
                    }
                }

                return Runtime.Box(!wanted);
            });
        }

        foreach (var (name, isLast, isIndex) in (ReadOnlySpan<(string, bool, bool)>)[("find", false, false), ("findIndex", false, true), ("findLast", true, false), ("findLastIndex", true, true)])
        {
            Each(name, (o, length, call) =>
            {
                for (var i = isLast ? length - 1 : 0; isLast ? i >= 0 : i < length; i += isLast ? -1 : 1)
                {
                    var value = At(o, i);
                    if (Runtime.Truthy(call(i, value)))
                    {
                        return isIndex ? Runtime.Box(i) : value;
                    }
                }

                return isIndex ? Runtime.Box(-1) : null;
            });
        }

        foreach (var isRight in (ReadOnlySpan<bool>)[false, true])
        {
            Method(p, isRight ? "reduceRight" : "reduce", 1, (self, a) =>
            {
                var o = open(self);
                var length = lengthOf(o);
                var function = CheckFunction(a[0]);
                var (i, step) = isRight ? (length - 1, -1) : (0, 1);
                var (value, hasValue) = (a[1], a.Count > 1);
                object?[] list = [o];
                for (; i >= 0 && i < length; i += step)
                {
                    if (!Find(o, i, out var next))
                    {
                        continue;
                    }

                    value = hasValue ? Runtime.Call(function, null, 4, value, next, Runtime.Box(i), list) : next;
                    hasValue = true;
                }

                return hasValue ? value : throw Runtime.TypeError("Reduce of empty array with no initial value");
            });
        }

        Method(p, "indexOf", 1, (self, a) =>
        {
            var o = open(self);
            var length = lengthOf(o);
            if (length == 0)
            {
                return Runtime.Box(-1);
            }

            for (var i = Clamp(a[1], length, 0); i < length; i++)
            {
                if (TryAt(o, i, out var value) && Runtime.StrictEquals(value, a[0]))
                {
                    return Runtime.Box(i);
                }
            }

            return Runtime.Box(-1);
        });
        Method(p, "lastIndexOf", 1, (self, a) =>
        {
            var o = open(self);
            var length = lengthOf(o);
            if (length == 0)
            {
                return Runtime.Box(-1);
            }

            var from = a.Count > 1 ? Runtime.ToInteger(a[1]) : length - 1;
            for (var i = from < 0 ? length + from : Math.Min(from, length - 1); i >= 0; i--)
            {
                if (TryAt(o, i, out var value) && Runtime.StrictEquals(value, a[0]))
                {
                    return Runtime.Box(i + 0.0);
                }
            }

            return Runtime.Box(-1);
        });
        Method(p, "includes", 1, (self, a) =>
        {
            var o = open(self);
            var length = lengthOf(o);
            for (var i = length == 0 ? 0 : Clamp(a[1], length, 0); i < length; i++)
            {
                if (Runtime.SameValueZero(At(o, i), a[0]))
                {
                    return Runtime.True;
                }
            }

            return Runtime.False;
        });
        Method(p, "at", 1, (self, a) =>
        {
            var o = open(self);
            var length = lengthOf(o);
            var index = Runtime.ToInteger(a[0]);
            index = index < 0 ? length + index : index;
            return index >= 0 && index < length ? At(o, index) : null;
        });
        Method(p, "join", 1, (self, a) =>
        {
            var o = open(self);
            var length = lengthOf(o);
            return Join(o, length, a[0] is null ? "," : Runtime.ToStr(a[0]), null);
        });
        Method(p, "toLocaleString", 0, (self, a) =>
        {
            var o = open(self);
            object?[] arguments = [a[0], a[1]];
            return Join(o, lengthOf(o), ",", value => Runtime.ToStr(Runtime.CallWith(Runtime.Get(value, "toLocaleString"), value, arguments)));
        });

        Method(p, "keys", 0, (self, _) => new JsSteps(ArrayIteratorPrototype, new IndexSteps(open(self), lengthOf, IndexSteps.Kind.Keys)));
        Method(p, "entries", 0, (self, _) => new JsSteps(ArrayIteratorPrototype, new IndexSteps(open(self), lengthOf, IndexSteps.Kind.Entries)));
        var values = Function("values", 0, (self, _) => new JsSteps(ArrayIteratorPrototype,
            open(self) is var o && o is JsArray { IsArguments: false } array ? new ArraySteps(array) : new IndexSteps(o, lengthOf, IndexSteps.Kind.Values)));
        p.Define("values", values, P.Hidden);
        p.Define(JsSymbol.Iterator, values, P.Hidden);
    }

    private string Join(JsObject o, double length, string separator, Func<object, string>? describe)
    {
        if (_joining.Contains(o))
        {
            return "";
        }

        _joining.Add(o);
        try
        {
            Runtime.EnsureStack();
            if (describe is null && o is JsArray { IsSlow: false, HasHoles: false } array && length == array.Count && JoinTexts(array, separator) is { } whole)
            {
                return whole;
            }

            var text = new StringBuilder();
            for (var i = 0.0; i < length; i++)
            {
                if (i > 0)
                {
                    text.Append(separator);
                }

                if (At(o, i) is { } value and not Null)
                {
                    var part = describe is null ? Runtime.ToStr(value) : describe(value);
                    if (length == 1)
                    {
                        return part;
                    }

                    text.Append(part);
                }

                if (text.Length > Runtime.MaxText)
                {
                    throw Runtime.RangeError("Invalid string length");
                }
            }

            return text.ToString();
        }
        finally
        {
            _joining.RemoveAt(_joining.Count - 1);
        }
    }

    // Most often there are only texts, and then it is known how long the answer is. Gives nothing if there is something else.
    private static string? JoinTexts(JsArray array, string separator)
    {
        var items = array.Items.AsSpan(0, array.Count);
        var length = 0L;
        foreach (ref var item in items)
        {
            if (item is Rope)
            {
                item = item.ToString();
            }

            if (item is string text)
            {
                length += text.Length;
            }
            else if (item is not (null or Null))
            {
                return null;
            }
        }

        if (items.Length == 1)
        {
            return items[0] as string ?? "";
        }

        length += (long)separator.Length * Math.Max(0, items.Length - 1);
        return length >= Runtime.MaxText ? null : string.Create((int)length, (array, separator), static (to, parts) =>
        {
            for (var i = 0; i < parts.array.Count; i++)
            {
                if (i > 0)
                {
                    parts.separator.CopyTo(to);
                    to = to[parts.separator.Length..];
                }

                if (parts.array.Items[i] is string text)
                {
                    text.CopyTo(to);
                    to = to[text.Length..];
                }
            }
        });
    }

    /// <summary>Sorts values, where those that are the same stay in order and undefined comes last.</summary>
    private static object?[] Sort(object?[] values, object? compare)
    {
        var some = System.Array.FindAll(values, v => v is not null);
        if (compare is not null)
        {
            Merge(some, (a, b) => Runtime.ToNumber(Runtime.Call(compare, null, a, b)));
        }
        else if (System.Array.TrueForAll(some, v => v is string))
        {
            Merge(some, (a, b) => string.CompareOrdinal((string)a!, (string)b!));
        }
        else
        {
            var texts = System.Array.ConvertAll(some, v => (object?)(Text: Runtime.ToStr(v), Value: v));
            Merge(texts, (a, b) => string.CompareOrdinal((((string Text, object?))a!).Text, (((string Text, object?))b!).Text));
            some = System.Array.ConvertAll(texts, v => (((string, object? Value))v!).Value);
        }

        some.CopyTo(values, 0);
        System.Array.Clear(values, some.Length, values.Length - some.Length);
        return values;
    }

    // .NET's own ways to sort want functions that always agree with themselves, and scripts have others.
    private static void Merge(object?[] values, Func<object?, object?, double> compare)
    {
        const int Short = 8;
        for (var start = 0; start < values.Length; start += Short)
        {
            Runtime.CheckStopped();
            for (var i = start + 1; i < Math.Min(start + Short, values.Length); i++)
            {
                var value = values[i];
                var k = i;
                for (; k > start && compare(values[k - 1], value) > 0; k--)
                {
                    values[k] = values[k - 1];
                }

                values[k] = value;
            }
        }

        var (from, to) = (values, new object?[values.Length]);
        for (var width = Short; width < values.Length; width *= 2)
        {
            for (var start = 0; start < values.Length; start += width * 2)
            {
                Runtime.CheckStopped();
                var (middle, end) = (Math.Min(start + width, values.Length), Math.Min(start + width * 2, values.Length));
                var (left, right) = (start, middle);
                for (var i = start; i < end; i++)
                {
                    to[i] = left < middle && (right >= end || compare(from[left], from[right]) is not > 0) ? from[left++] : from[right++];
                }
            }

            (from, to) = (to, from);
        }

        if (!ReferenceEquals(from, values))
        {
            from.CopyTo(values, 0);
        }
    }

    // Array.fromAsync is an async function that is written in C#.
    private void AddArrayFromAsync(JsFunction type) => Method(type, "fromAsync", 1, (self, a) =>
    {
        var promise = new JsPromise(this);
        var (from, convert, target) = (a[0], a[1], a[2]);
        var count = 0.0;
        JsObject made;
        var depth = Depth;
        try
        {
            if (convert is not null)
            {
                CheckFunction(convert);
            }

            var isUsual = !Runtime.IsConstructor(self) || ReferenceEquals(self, ArrayType);
            var asyncMethod = Runtime.GetMethod(from, JsSymbol.AsyncIterator);
            if ((asyncMethod ?? Runtime.GetMethod(from, JsSymbol.Iterator)) is { } method)
            {
                made = isUsual ? Array() : Runtime.Construct(self, null, []);
                var iterator = Runtime.Call(method, from) as JsObject ?? throw Runtime.TypeError("Result of the iterator method is not an object");
                Next(new(asyncMethod is null ? AsyncOf(iterator) : iterator));
            }
            else
            {
                var list = Runtime.ToObject(from);
                var length = Runtime.LengthOf(list);
                made = !isUsual ? Runtime.Construct(self, null, [Runtime.Box(length)]) : length <= uint.MaxValue ? Array() : throw Runtime.RangeError("Invalid array length");
                NextOf(list, length);
            }
        }
        catch (Exception e)
        {
            promise.Reject(Caught(e, depth));
        }

        return promise;

        void Wait(object? value, Action<object?> goOn, Action<object?> fail)
        {
            try
            {
                PromiseOf(value).React(new Reaction((isRejected, settled) =>
                {
                    if (isRejected)
                    {
                        fail(settled);
                        return;
                    }

                    try
                    {
                        goOn(settled);
                    }
                    catch (Exception e)
                    {
                        fail(Runtime.Caught(e));
                    }
                }));
            }
            catch (Exception e)
            {
                fail(Runtime.Caught(e));
            }
        }

        void Fail(object? reason) => promise.Reject(reason);

        void Finish()
        {
            PutLength(made, count);
            promise.Resolve(made);
        }

        void Next(AsyncSteps steps) => Wait(steps.Ask(), answer =>
        {
            if (!steps.Receive(answer))
            {
                Finish();
                return;
            }

            void Close(object? reason) => Wait(steps.AskToClose(), _ => Fail(reason), _ => Fail(reason));

            void Keep(object? value)
            {
                Create(made, count++, value);
                Next(steps);
            }

            if (convert is null)
            {
                try
                {
                    Keep(steps.Current);
                }
                catch (Exception e)
                {
                    Close(Runtime.Caught(e));
                }

                return;
            }

            object? changed;
            try
            {
                changed = Runtime.Call(convert, target, steps.Current, Runtime.Box(count));
            }
            catch (Exception e)
            {
                Close(Runtime.Caught(e));
                return;
            }

            Wait(changed, Keep, Close);
        }, Fail);

        void NextOf(JsObject list, double length)
        {
            if (count >= length)
            {
                Finish();
                return;
            }

            Wait(At(list, count), value =>
            {
                if (convert is null)
                {
                    Create(made, count++, value);
                    NextOf(list, length);
                    return;
                }

                Wait(Runtime.Call(convert, target, value, Runtime.Box(count)), changed =>
                {
                    Create(made, count++, changed);
                    NextOf(list, length);
                }, Fail);
            }, Fail);
        }
    });
}
