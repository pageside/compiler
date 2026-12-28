namespace Pageside.Engine;

public sealed partial class Realm
{
    // Map and Set

    /// <summary>Where a new object that is written in C# gets its methods from, when a class extends its type.</summary>
    private static JsObject PrototypeFor(JsObject target, JsObject usual) => target.Get("prototype") as JsObject ?? usual;

    private void AddCollections()
    {
        static OrderedTable Table(object? self, bool isMap) => self is JsTable table && table.IsMap == isMap ? table.Table
            : throw Runtime.TypeError($"Method {(isMap ? "Map" : "Set")}.prototype called on incompatible receiver {Runtime.Describe(self)}");
        var map = Constructor("Map", 0, MapPrototype, null, (target, a) =>
        {
            var made = new JsTable(PrototypeFor(target, MapPrototype), isMap: true);
            if (!Runtime.IsNullish(a[0]))
            {
                var set = CheckFunction(made.Get("set"));
                AddEntries(a[0], ReferenceEquals(set, _mapSet) ? (key, value) => made.Table.Set(key, value) : (key, value) => Runtime.Call(set, made, key, value));
            }

            return made;
        }, findsPrototype: true);
        Method(map, "groupBy", 2, (_, a) =>
        {
            var groups = new JsTable(MapPrototype, isMap: true);
            foreach (var (key, group) in GroupBy(a[0], a[1], key => key))
            {
                groups.Table.Set(key, group);
            }

            return groups;
        });
        var set = Constructor("Set", 0, SetPrototype, null, (target, a) =>
        {
            var made = new JsTable(PrototypeFor(target, SetPrototype), isMap: false);
            if (!Runtime.IsNullish(a[0]))
            {
                var add = CheckFunction(made.Get("add"));
                AddValues(a[0], ReferenceEquals(add, _setAdd) ? made.Table.Add : value => Runtime.Call(add, made, value));
            }

            return made;
        }, findsPrototype: true);
        foreach (var (type, p, isMap) in (ReadOnlySpan<(JsFunction, JsObject, bool)>)[(map, MapPrototype, true), (set, SetPrototype, false)])
        {
            Getter(type, JsSymbol.Species, (self, _) => self);
            Method(p, "has", 1, (self, a) => Runtime.Box(Table(self, isMap).TryGet(a[0], out _)));
            Method(p, "delete", 1, (self, a) => Runtime.Box(Table(self, isMap).Remove(a[0])));
            Method(p, "clear", 0, (self, _) =>
            {
                Table(self, isMap).Clear();
                return null;
            });
            Method(p, "forEach", 1, (self, a) =>
            {
                var table = Table(self, isMap);
                var function = CheckFunction(a[0]);
                foreach (var (key, value) in table.Entries())
                {
                    Runtime.Call(function, a[1], value, key, self);
                }

                return null;
            });
            Getter(p, "size", (self, _) => Runtime.Box(Table(self, isMap).Count));
            var steps = isMap ? MapIteratorPrototype : SetIteratorPrototype;
            var values = Function("values", 0, (self, _) => Steps(steps, Table(self, isMap).Entries().Select(e => e.Value)));
            var entries = Function("entries", 0, (self, _) => Steps(steps, Table(self, isMap).Entries().Select(e => (object?)Array(e.Key, e.Value))));
            p.Define("values", values, P.Hidden);
            p.Define("keys", isMap ? Function("keys", 0, (self, _) => Steps(steps, Table(self, isMap).Entries().Select(e => e.Key))) : values, P.Hidden);
            p.Define("entries", entries, P.Hidden);
            p.Define(JsSymbol.Iterator, isMap ? entries : values, P.Hidden);
            Tag(p, isMap ? "Map" : "Set");
        }

        Method(MapPrototype, "get", 1, (self, a) => Table(self, true).TryGet(a[0], out var value) ? value : null);
        Method(MapPrototype, "set", 2, (self, a) =>
        {
            Table(self, true).Set(a[0], a[1]);
            return self;
        });
        Method(MapPrototype, "getOrInsert", 2, (self, a) =>
        {
            if (!Table(self, true).TryGet(a[0], out var value))
            {
                Table(self, true).Set(a[0], value = a[1]);
            }

            return value;
        });
        Method(MapPrototype, "getOrInsertComputed", 2, (self, a) =>
        {
            var (table, function) = (Table(self, true), CheckFunction(a[1]));
            if (!table.TryGet(a[0], out var value))
            {
                value = Runtime.Call(function, null, a[0] is 0.0 ? Runtime.Box(0) : a[0]);
                table.Set(a[0], value);
            }

            return value;
        });
        Method(SetPrototype, "add", 1, (self, a) =>
        {
            Table(self, false).Add(a[0]);
            return self;
        });
        (_mapSet, _setAdd) = (MapPrototype.Get("set"), SetPrototype.Get("add"));
        AddSetMethods(self => Table(self, false));
        AddWeak();
    }

    private object? _mapSet, _setAdd;

    private static void AddValues(object? from, Action<object?> add)
    {
        var steps = Runtime.Iterate(from);
        while (steps.MoveNext())
        {
            try
            {
                add(steps.Current);
            }
            catch
            {
                steps.CloseQuietly();
                throw;
            }
        }
    }

    /// <summary>What the methods of a set need to know about another one, which can be anything that works like a set.</summary>
    private readonly struct OtherSet
    {
        private readonly JsObject _set;
        private readonly object _has, _keys;

        public OtherSet(object? value)
        {
            _set = value as JsObject ?? throw Runtime.TypeError($"{Runtime.Describe(value)} is not an object");
            var size = Runtime.ToNumber(_set.Get("size"));
            Size = double.IsNaN(size) ? throw Runtime.TypeError("The size property is not a number") : Math.Truncate(size);
            _ = Size < 0 ? throw Runtime.RangeError($"'{Size}' is an invalid size") : 0;
            _has = CheckFunction(_set.Get("has"));
            _keys = CheckFunction(_set.Get("keys"));
        }

        public double Size { get; }

        public bool Has(object? key) => Runtime.Truthy(Runtime.Call(_has, _set, key));

        public Steps Keys() => new ObjectSteps(Runtime.Call(_keys, _set) as JsObject ?? throw Runtime.TypeError("The keys method did not give an object"));
    }

    private void AddSetMethods(Func<object?, OrderedTable> open)
    {
        JsTable Copy(OrderedTable? from)
        {
            var made = new JsTable(SetPrototype, isMap: false);
            foreach (var (key, value) in from?.Entries() ?? [])
            {
                made.Table.Set(key, value);
            }

            return made;
        }

        void Add(string name, Func<OrderedTable, OtherSet, object?> code) => Method(SetPrototype, name, 1, (self, a) =>
        {
            var table = open(self);
            return code(table, new(a[0]));
        });
        Add("union", (table, other) =>
        {
            var keys = other.Keys();
            var made = Copy(table);
            while (keys.MoveNext())
            {
                made.Table.Add(keys.Current);
            }

            return made;
        });
        Add("intersection", (table, other) =>
        {
            var made = Copy(null);
            if (table.Count <= other.Size)
            {
                foreach (var (key, _) in table.Entries())
                {
                    if (other.Has(key))
                    {
                        made.Table.Add(key);
                    }
                }

                return made;
            }

            for (var keys = other.Keys(); keys.MoveNext();)
            {
                if (table.TryGet(keys.Current, out _))
                {
                    made.Table.Add(keys.Current);
                }
            }

            return made;
        });
        Add("difference", (table, other) =>
        {
            var made = Copy(table);
            if (table.Count <= other.Size)
            {
                foreach (var (key, _) in table.Entries())
                {
                    if (other.Has(key))
                    {
                        made.Table.Remove(key);
                    }
                }

                return made;
            }

            for (var keys = other.Keys(); keys.MoveNext();)
            {
                made.Table.Remove(keys.Current);
            }

            return made;
        });
        Add("symmetricDifference", (table, other) =>
        {
            var keys = other.Keys();
            var made = Copy(table);
            while (keys.MoveNext())
            {
                if (table.TryGet(keys.Current, out _))
                {
                    made.Table.Remove(keys.Current);
                }
                else
                {
                    made.Table.Add(keys.Current);
                }
            }

            return made;
        });
        Add("isSubsetOf", (table, other) =>
        {
            if (table.Count > other.Size)
            {
                return Runtime.False;
            }

            foreach (var (key, _) in table.Entries())
            {
                if (!other.Has(key))
                {
                    return Runtime.False;
                }
            }

            return Runtime.True;
        });

        // Whether the table has all the keys of the other one, or none.
        static object? HasEvery(OrderedTable table, OtherSet other, bool isThere)
        {
            for (var keys = other.Keys(); keys.MoveNext();)
            {
                if (table.TryGet(keys.Current, out _) != isThere)
                {
                    keys.Close();
                    return Runtime.False;
                }
            }

            return Runtime.True;
        }

        Add("isSupersetOf", (table, other) => table.Count < other.Size ? Runtime.False : HasEvery(table, other, true));
        Add("isDisjointFrom", (table, other) =>
        {
            if (table.Count > other.Size)
            {
                return HasEvery(table, other, false);
            }

            foreach (var (key, _) in table.Entries())
            {
                if (other.Has(key))
                {
                    return Runtime.False;
                }
            }

            return Runtime.True;
        });
    }

    // What doesn't keep its keys alive

    private bool CanBeWeak(object? value) => value is JsObject || value is JsSymbol symbol && !_symbols.ContainsValue(symbol);

    private object WeakKey(object? value, string what) => CanBeWeak(value) ? value! : throw Runtime.TypeError($"Invalid value used {what}");

    private void AddWeak()
    {
        static System.Runtime.CompilerServices.ConditionalWeakTable<object, object> Table(object? self, bool isMap) => self is JsWeakTable table && table.IsMap == isMap ? table.Table
            : throw Runtime.TypeError($"Method {(isMap ? "WeakMap" : "WeakSet")}.prototype called on incompatible receiver {Runtime.Describe(self)}");
        Constructor("WeakMap", 0, WeakMapPrototype, null, (target, a) =>
        {
            var made = new JsWeakTable(PrototypeFor(target, WeakMapPrototype), isMap: true);
            if (!Runtime.IsNullish(a[0]))
            {
                var set = CheckFunction(made.Get("set"));
                AddEntries(a[0], (key, value) => Runtime.Call(set, made, key, value));
            }

            return made;
        }, findsPrototype: true);
        Constructor("WeakSet", 0, WeakSetPrototype, null, (target, a) =>
        {
            var made = new JsWeakTable(PrototypeFor(target, WeakSetPrototype), isMap: false);
            if (!Runtime.IsNullish(a[0]))
            {
                var add = CheckFunction(made.Get("add"));
                AddValues(a[0], value => Runtime.Call(add, made, value));
            }

            return made;
        }, findsPrototype: true);

        // The table can't have null, which is undefined.
        var nothing = new object();
        object? Find(object? self, object? key) => Table(self, true) is var table && key is not null && table.TryGetValue(key, out var value) ? value : null;
        foreach (var (p, isMap) in (ReadOnlySpan<(JsObject, bool)>)[(WeakMapPrototype, true), (WeakSetPrototype, false)])
        {
            Method(p, "has", 1, (self, a) => Runtime.Box(Table(self, isMap) is var table && a[0] is { } key && table.TryGetValue(key, out _)));
            Method(p, "delete", 1, (self, a) => Runtime.Box(Table(self, isMap) is var table && a[0] is { } key && table.Remove(key)));
            Tag(p, isMap ? "WeakMap" : "WeakSet");
        }

        Method(WeakMapPrototype, "get", 1, (self, a) => Find(self, a[0]) is var value && ReferenceEquals(value, nothing) ? null : value);
        Method(WeakMapPrototype, "set", 2, (self, a) =>
        {
            Table(self, true).AddOrUpdate(WeakKey(a[0], "as weak map key"), a[1] ?? nothing);
            return self;
        });
        Method(WeakMapPrototype, "getOrInsert", 2, (self, a) =>
        {
            var (table, key) = (Table(self, true), WeakKey(a[0], "as weak map key"));
            var value = table.GetValue(key, _ => a[1] ?? nothing);
            return ReferenceEquals(value, nothing) ? null : value;
        });
        Method(WeakMapPrototype, "getOrInsertComputed", 2, (self, a) =>
        {
            var (table, key, function) = (Table(self, true), WeakKey(a[0], "as weak map key"), CheckFunction(a[1]));
            if (!table.TryGetValue(key, out var value))
            {
                table.AddOrUpdate(key, value = Runtime.Call(function, null, key) ?? nothing);
            }

            return ReferenceEquals(value, nothing) ? null : value;
        });
        Method(WeakSetPrototype, "add", 1, (self, a) =>
        {
            Table(self, false).AddOrUpdate(WeakKey(a[0], "in weak set"), Runtime.True);
            return self;
        });

        var reference = new JsObject(ObjectPrototype);
        Constructor("WeakRef", 1, reference, null, (_, a) => new JsWeakRef(reference, new(WeakKey(a[0], "as WeakRef target"))));
        Method(reference, "deref", 0, (self, _) =>
            (self as JsWeakRef ?? throw Runtime.TypeError($"WeakRef.prototype.deref called on incompatible receiver {Runtime.Describe(self)}")).Target.TryGetTarget(out var target) ? target : null);
        Tag(reference, "WeakRef");

        // The standard lets an engine never tell that something is gone, and this one doesn't.
        var registry = new JsObject(ObjectPrototype);
        static JsWeakTable Self(object? self) => self as JsWeakTable is { Kind: "FinalizationRegistry" } table ? table : throw Runtime.TypeError($"Method called on incompatible receiver {Runtime.Describe(self)}");
        Constructor("FinalizationRegistry", 1, registry, null, (_, a) =>
        {
            CheckFunction(a[0]);
            return new JsWeakTable(registry, isMap: false) { Kind = "FinalizationRegistry" };
        });
        Method(registry, "register", 2, (self, a) =>
        {
            var table = Self(self).Table;
            var target = WeakKey(a[0], "as target of a FinalizationRegistry");
            if (Runtime.SameValue(target, a[1]))
            {
                throw Runtime.TypeError("FinalizationRegistry.prototype.register: target and holdings must not be same");
            }

            if (CanBeWeak(a[2]))
            {
                table.AddOrUpdate(a[2]!, Runtime.True);
            }
            else if (a[2] is not null)
            {
                throw Runtime.TypeError("Invalid unregisterToken");
            }

            return null;
        });
        Method(registry, "unregister", 1, (self, a) => Runtime.Box(Self(self).Table.Remove(WeakKey(a[0], "as unregisterToken"))));
        Tag(registry, "FinalizationRegistry");
    }
}

/// <summary>The entries of a Map or a Set, in the order they came. Going through them sees what is added and removed meanwhile.</summary>
internal sealed class OrderedTable
{
    private sealed class Entry
    {
        public object? Key, Value;
        public Entry? Next, Previous;

        /// <summary>Whether it was removed. The one before it still knows what comes next.</summary>
        public bool IsGone;
    }

    private readonly Dictionary<object, Entry> _places = new(new KeyComparer());
    private readonly Entry _first = new();
    private Entry _last;

    private static readonly object s_undefined = new();

    public OrderedTable() => _last = _first;

    public int Count => _places.Count;

    private static object KeyOf(object? key) => key switch { null => s_undefined, Rope => key.ToString()!, double number when number == 0 => Runtime.Box(0), _ => key };

    public bool TryGet(object? key, out object? value)
    {
        var isThere = _places.TryGetValue(KeyOf(key), out var entry);
        value = entry?.Value;
        return isThere;
    }

    /// <summary>For sets, where what already is there stays as it is.</summary>
    public void Add(object? value) => Set(value, value, isChanged: false);

    public void Set(object? key, object? value, bool isChanged = true)
    {
        var place = KeyOf(key);
        if (_places.TryGetValue(place, out var entry))
        {
            entry.Value = isChanged ? value : entry.Value;
            return;
        }

        var (known, given) = (ReferenceEquals(place, s_undefined) ? null : place, ReferenceEquals(key, value));
        _places[place] = _last = _last.Next = new() { Key = known, Value = given ? known : value, Previous = _last };
    }

    public bool Remove(object? key)
    {
        if (!_places.Remove(KeyOf(key), out var entry))
        {
            return false;
        }

        entry.IsGone = true;
        entry.Previous!.Next = entry.Next;
        if (entry.Next is { } next)
        {
            next.Previous = entry.Previous;
        }
        else
        {
            _last = entry.Previous;
        }

        return true;
    }

    public void Clear()
    {
        for (var entry = _first.Next; entry is not null; entry = entry.Next)
        {
            (entry.IsGone, entry.Previous) = (true, _first);
        }

        _places.Clear();
        _first.Next = null;
        _last = _first;
    }

    public IEnumerable<(object? Key, object? Value)> Entries()
    {
        var at = _first;
        while (true)
        {
            while (at.IsGone)
            {
                at = at.Previous!;
            }

            if (at.Next is not { } next)
            {
                yield break;
            }

            at = next;
            yield return (at.Key, at.Value);
        }
    }

    private sealed class KeyComparer : IEqualityComparer<object>
    {
        public new bool Equals(object? a, object? b) => ReferenceEquals(a, b) || a switch
        {
            string text => b is string other && text == other,
            double number => b is double other && (number == other || double.IsNaN(number) && double.IsNaN(other)),
            System.Numerics.BigInteger big => b is System.Numerics.BigInteger other && big == other,
            _ => false,
        };

        public int GetHashCode(object key) => key is string or double or System.Numerics.BigInteger ? key.GetHashCode() : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key);
    }
}

internal sealed class JsTable(JsObject proto, bool isMap) : JsObject(proto)
{
    public OrderedTable Table { get; } = new();

    public bool IsMap => isMap;

    public override string Class => isMap ? "Map" : "Set";
}

internal sealed class JsWeakTable(JsObject proto, bool isMap) : JsObject(proto)
{
    public System.Runtime.CompilerServices.ConditionalWeakTable<object, object> Table { get; } = [];

    public string? Kind { get; init; }

    public bool? IsMap => Kind is null ? isMap : null;
}

internal sealed class JsWeakRef(JsObject proto, WeakReference<object> target) : JsObject(proto)
{
    public WeakReference<object> Target => target;
}
