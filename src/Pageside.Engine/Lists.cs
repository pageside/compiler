using System.Globalization;
using System.Text;

namespace Pageside.Engine;

// Arrays, collections, JSON, dates and promises
public sealed partial class Realm
{
    private static JsArray ArrayOf(object? self) => self as JsArray ?? new JsArray(Current.ArrayPrototype, ListOf(self));

    private void AddArray()
    {
        JsArray Make(Args a)
        {
            if (a.Count == 1 && a[0] is double)
            {
                return Array(new object?[Runtime.ToLength(a[0], "Invalid array length")]);
            }

            return Array(a.ToArray());
        }

        var type = Constructor("Array", 1, ArrayPrototype, (_, a) => Make(a), (_, a) => Make(a));
        Method(type, "isArray", 1, (_, a) => Runtime.Box(a[0] is JsArray { Proto: not null } array && array.Proto != ObjectPrototype || a[0] is JsProxy { Target: JsArray }));
        Method(type, "of", 0, (_, a) => Array(a.ToArray()));
        Method(type, "from", 1, (_, a) =>
        {
            var list = a[0] is JsObject o && o is not JsArray && o.Get(JsSymbol.Iterator) is null ? [.. ListOf(o)] : ToList(a[0]);
            if (a[1] is { } convert)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    list[i] = Runtime.Call(convert, a[2], list[i], Runtime.Box(i));
                }
            }

            return Array(list);
        });

        var p = ArrayPrototype;
        Method(p, "push", 1, (self, a) =>
        {
            var array = (JsArray)self!;
            for (var i = 0; i < a.Count; i++)
            {
                array.Push(a[i]);
            }

            return Runtime.Box(array.Count);
        });
        Method(p, "pop", 0, (self, _) =>
        {
            var array = (JsArray)self!;
            if (array.Count == 0)
            {
                return null;
            }

            var last = array.Items[array.Count - 1];
            array.SetCount(array.Count - 1);
            return last;
        });
        Method(p, "shift", 0, (self, _) =>
        {
            var array = (JsArray)self!;
            if (array.Count == 0)
            {
                return null;
            }

            var first = array.Items[0];
            array.Items.AsSpan(1, array.Count - 1).CopyTo(array.Items);
            array.SetCount(array.Count - 1);
            return first;
        });
        Method(p, "unshift", 1, (self, a) =>
        {
            Splice((JsArray)self!, 0, 0, a.ToArray());
            return Runtime.Box(((JsArray)self!).Count);
        });
        Method(p, "splice", 2, (self, a) =>
        {
            var array = (JsArray)self!;
            var start = IndexFrom(a[0], array.Count, 0);
            var count = a.Count == 0 ? 0 : a.Count == 1 ? array.Count - start : (int)Math.Clamp(Runtime.ToInteger(a[1]), 0, array.Count - start);
            return Splice(array, start, count, a.ToArray(2));
        });
        Method(p, "slice", 2, (self, a) =>
        {
            var array = ArrayOf(self);
            var (start, end) = (IndexFrom(a[0], array.Count, 0), IndexFrom(a[1], array.Count, array.Count));
            return Array(array.Values[start..Math.Max(start, end)]);
        });
        Method(p, "concat", 1, (self, a) =>
        {
            var all = Array(ArrayOf(self).Values);
            for (var i = 0; i < a.Count; i++)
            {
                if (a[i] is JsArray other)
                {
                    Runtime.AppendAll(all, other);
                }
                else
                {
                    all.Push(a[i]);
                }
            }

            return all;
        });
        Method(p, "join", 1, (self, a) => Join(ArrayOf(self), a[0] is null ? "," : Runtime.ToStr(a[0])));
        Method(p, "toString", 0, (self, _) => Join(ArrayOf(self), ","));
        Method(p, "reverse", 0, (self, _) =>
        {
            var array = (JsArray)self!;
            array.Items.AsSpan(0, array.Count).Reverse();
            return self;
        });
        Method(p, "toReversed", 0, (self, _) => Array(ArrayOf(self).Values.ToArray().Reverse()));
        Method(p, "sort", 1, (self, a) =>
        {
            var array = (JsArray)self!;
            Sort(array.Values.ToArray(), a[0]).CopyTo(array.Items, 0);
            return self;
        });
        Method(p, "toSorted", 1, (self, a) => Array(Sort(ArrayOf(self).Values.ToArray(), a[0])));
        Method(p, "with", 2, (self, a) =>
        {
            var copy = Array(ArrayOf(self).Values);
            var index = (int)Runtime.ToInteger(a[0]);
            index = index < 0 ? copy.Count + index : index;
            copy.Items[index >= 0 && index < copy.Count ? index : throw Runtime.RangeError("Invalid index")] = a[1];
            return copy;
        });
        Method(p, "indexOf", 1, (self, a) =>
        {
            var array = ArrayOf(self);
            for (var i = IndexFrom(a[1], array.Count, 0); i < array.Count; i++)
            {
                if (Runtime.StrictEquals(array.Items[i], a[0]))
                {
                    return Runtime.Box(i);
                }
            }

            return Runtime.Box(-1);
        });
        Method(p, "lastIndexOf", 1, (self, a) => Runtime.Box(ArrayOf(self).Values.ToArray().ToList().FindLastIndex(v => Runtime.StrictEquals(v, a[0]))));
        Method(p, "includes", 1, (self, a) =>
        {
            foreach (var value in ArrayOf(self).Values)
            {
                if (Runtime.SameValueZero(value, a[0]))
                {
                    return Runtime.True;
                }
            }

            return Runtime.False;
        });
        Method(p, "at", 1, (self, a) =>
        {
            var array = ArrayOf(self);
            var index = Runtime.ToInteger(a[0]);
            index = index < 0 ? array.Count + index : index;
            return index >= 0 && index < array.Count ? array.Items[(int)index] : null;
        });
        Method(p, "fill", 1, (self, a) =>
        {
            var array = (JsArray)self!;
            for (var (i, end) = (IndexFrom(a[1], array.Count, 0), IndexFrom(a[2], array.Count, array.Count)); i < end; i++)
            {
                array.Items[i] = a[0];
            }

            return self;
        });

        // These give each value to a function, which can change the array meanwhile.
        void Each(string name, Func<JsArray, Func<int, object?>, object?> code) => Method(p, name, 1, (self, a) =>
        {
            var array = ArrayOf(self);
            var (function, target) = (a[0], a[1]);
            if (!Runtime.TypeIs(function, "function"))
            {
                throw Runtime.TypeError($"{Runtime.ToStr(function)} is not a function");
            }

            return code(array, i => Runtime.Call(function, target, i < array.Count ? array.Items[i] : null, Runtime.Box(i), array));
        });
        Each("forEach", (array, call) =>
        {
            for (int i = 0, count = array.Count; i < count && i < array.Count; i++)
            {
                call(i);
            }

            return null;
        });
        Each("map", (array, call) =>
        {
            var results = new object?[array.Count];
            for (var i = 0; i < results.Length; i++)
            {
                results[i] = call(i);
            }

            return Array(results);
        });
        Each("filter", (array, call) =>
        {
            var results = Array();
            for (int i = 0, count = array.Count; i < count && i < array.Count; i++)
            {
                var value = array.Items[i];
                if (Runtime.Truthy(call(i)))
                {
                    results.Push(value);
                }
            }

            return results;
        });
        Each("some", (array, call) => Runtime.Box(FindIndex(array, call, true, false) >= 0));
        Each("every", (array, call) => Runtime.Box(FindIndex(array, call, false, false) < 0));
        Each("findIndex", (array, call) => Runtime.Box(FindIndex(array, call, true, false)));
        Each("findLastIndex", (array, call) => Runtime.Box(FindIndex(array, call, true, true)));
        Each("find", (array, call) => Find(array, call, false));
        Each("findLast", (array, call) => Find(array, call, true));
        Each("flatMap", (array, call) =>
        {
            var results = Array();
            for (var i = 0; i < array.Count; i++)
            {
                Flatten(call(i), 1, results);
            }

            return results;
        });
        static int FindIndex(JsArray array, Func<int, object?> call, bool wanted, bool isLast)
        {
            for (int i = isLast ? array.Count - 1 : 0, count = array.Count; i >= 0 && i < count; i += isLast ? -1 : 1)
            {
                if (Runtime.Truthy(call(i)) == wanted)
                {
                    return i;
                }
            }

            return -1;
        }

        static object? Find(JsArray array, Func<int, object?> call, bool isLast)
        {
            object? value = null;
            return FindIndex(array, i =>
            {
                value = i < array.Count ? array.Items[i] : null;
                return call(i);
            }, true, isLast) < 0 ? null : value;
        }

        static void Flatten(object? value, double depth, JsArray to)
        {
            if (value is not JsArray array || depth < 0)
            {
                to.Push(value);
                return;
            }

            for (var i = 0; i < array.Count; i++)
            {
                if (depth > 0 && array.Items[i] is JsArray inner && depth >= 1)
                {
                    Flatten(inner, depth - 1, to);
                }
                else
                {
                    to.Push(array.Items[i]);
                }
            }
        }

        Method(p, "flat", 0, (self, a) =>
        {
            var results = Array();
            Flatten(ArrayOf(self), a[0] is null ? 1 : Runtime.ToInteger(a[0]), results);
            return results;
        });
        foreach (var isRight in (ReadOnlySpan<bool>)[false, true])
        {
            Method(p, isRight ? "reduceRight" : "reduce", 1, (self, a) =>
            {
                var array = ArrayOf(self);
                var (i, step) = isRight ? (array.Count - 1, -1) : (0, 1);
                object? value;
                if (a.Count > 1)
                {
                    value = a[1];
                }
                else if (array.Count == 0)
                {
                    throw Runtime.TypeError("Reduce of empty array with no initial value");
                }
                else
                {
                    value = array.Items[i];
                    i += step;
                }

                for (; i >= 0 && i < array.Count; i += step)
                {
                    value = Runtime.Call(a[0], null, 4, value, array.Items[i], Runtime.Box(i), [array]);
                }

                return value;
            });
        }

        Method(p, "keys", 0, (self, _) => Steps(Enumerable.Range(0, ArrayOf(self).Count).Select(i => (object?)Runtime.Box(i))));
        Method(p, "entries", 0, (self, _) => Steps(Pairs(ArrayOf(self))));
        IEnumerable<object?> Pairs(JsArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                yield return Array(Runtime.Box(i), array.Items[i]);
            }
        }

        var values = Function("values", 0, (self, _) => new JsSteps(IteratorPrototype, self is JsArray array ? new ArraySteps(array) : new ArraySteps(ArrayOf(self))));
        p.Define("values", values, P.Hidden);
        p.Define(JsSymbol.Iterator, values, P.Hidden);
        AddIterators();
    }

    private static JsArray Splice(JsArray array, int start, int count, object?[] with)
    {
        var removed = new JsArray(Current.ArrayPrototype, array.Values.Slice(start, count).ToArray());
        var (before, move) = (array.Count, with.Length - count);
        if (move > 0)
        {
            array.SetCount(before + move);
        }

        if (move != 0)
        {
            array.Items.AsSpan(start + count, before - start - count).CopyTo(array.Items.AsSpan(start + with.Length));
        }

        with.CopyTo(array.Items, start);
        if (move < 0)
        {
            array.SetCount(before + move);
        }

        return removed;
    }

    private static string Join(JsArray array, string separator)
    {
        if (array.Count == 1 && array.Items[0] is string only)
        {
            return only;
        }

        var text = new StringBuilder();
        for (var i = 0; i < array.Count; i++)
        {
            if (i > 0)
            {
                text.Append(separator);
            }

            if (array.Items[i] is { } value and not Null)
            {
                text.Append(Runtime.ToStr(value));
            }
        }

        return text.ToString();
    }

    private static object?[] Sort(object?[] values, object? compare)
    {
        // Values that are the same stay in order, and undefined comes last.
        var (some, none) = (values.Where(v => v is not null), values.Count(v => v is null));
        IEnumerable<object?> sorted;
        if (compare is null)
        {
            sorted = some.Select(v => (Value: v, Text: Runtime.ToStr(v))).OrderBy(v => v.Text, StringComparer.Ordinal).Select(v => v.Value);
        }
        else
        {
            sorted = some.Order(Comparer<object?>.Create((a, b) => ReferenceEquals(a, b) ? 0 : Runtime.ToNumber(Runtime.Call(compare, null, a, b)) switch { < 0 => -1, > 0 => 1, _ => 0 }));
        }

        return [.. sorted, .. new object?[none]];
    }

    private void AddIterators()
    {
        Method(IteratorPrototype, "next", 0, (self, _) =>
        {
            var steps = ((JsSteps)self!).Steps;
            var result = new JsObject(ObjectPrototype);
            var hasNext = steps.MoveNext();
            result.Add("value", hasNext ? steps.Current : null, P.All);
            result.Add("done", Runtime.Box(!hasNext), P.All);
            return result;
        });
        Method(IteratorPrototype, JsSymbol.Iterator, "[Symbol.iterator]", 0, (self, _) => self);
        Method(IteratorPrototype, "toArray", 0, (self, _) => Array(ToList(self)));
        Method(IteratorPrototype, "map", 1, (self, a) =>
        {
            var function = a[0];
            return Steps(ToList(self).Select((v, i) => Runtime.Call(function, null, v, Runtime.Box(i))));
        });
        Method(IteratorPrototype, "filter", 1, (self, a) =>
        {
            var function = a[0];
            return Steps(ToList(self).Where((v, i) => Runtime.Truthy(Runtime.Call(function, null, v, Runtime.Box(i)))));
        });
    }

    // Map, Set, WeakMap and WeakSet

    private void AddCollections()
    {
        static OrderedTable Table(object? self) => (self as JsTable)?.Table ?? throw Runtime.TypeError("Method called on incompatible receiver");
        var map = Constructor("Map", 0, MapPrototype, null, (_, a) =>
        {
            var made = new JsTable(MapPrototype, "Map");
            if (a[0] is not (null or Null))
            {
                for (var steps = Runtime.Iterate(a[0]); steps.MoveNext();)
                {
                    made.Table.Set(Runtime.GetIndex(steps.Current, 0), Runtime.GetIndex(steps.Current, 1));
                }
            }

            return made;
        });
        Method(map, "groupBy", 2, (_, a) =>
        {
            var groups = new JsTable(MapPrototype, "Map");
            var i = 0;
            foreach (var value in ToList(a[0]))
            {
                var key = Runtime.Call(a[1], null, value, Runtime.Box(i++));
                if (!groups.Table.TryGet(key, out var group))
                {
                    groups.Table.Set(key, group = Array());
                }

                ((JsArray)group!).Push(value);
            }

            return groups;
        });
        Constructor("Set", 0, SetPrototype, null, (_, a) =>
        {
            var made = new JsTable(SetPrototype, "Set");
            if (a[0] is not (null or Null))
            {
                for (var steps = Runtime.Iterate(a[0]); steps.MoveNext();)
                {
                    made.Table.Set(steps.Current, steps.Current);
                }
            }

            return made;
        });
        foreach (var p in (ReadOnlySpan<JsObject>)[MapPrototype, SetPrototype])
        {
            var isMap = p == MapPrototype;
            Method(p, "has", 1, (self, a) => Runtime.Box(Table(self).TryGet(a[0], out _)));
            Method(p, "delete", 1, (self, a) => Runtime.Box(Table(self).Remove(a[0])));
            Method(p, "clear", 0, (self, _) =>
            {
                Table(self).Clear();
                return null;
            });
            Method(p, "forEach", 1, (self, a) =>
            {
                foreach (var (key, value) in Table(self).Entries())
                {
                    Runtime.Call(a[0], a[1], value, key, self);
                }

                return null;
            });
            Getter(p, "size", (self, _) => Runtime.Box(Table(self).Count));
            var values = Function("values", 0, (self, _) => Steps(Table(self).Entries().Select(e => e.Value)));
            var entries = Function("entries", 0, (self, _) => Steps(Table(self).Entries().Select(e => (object?)Array(e.Key, e.Value))));
            p.Define("values", values, P.Hidden);
            p.Define("keys", isMap ? Function("keys", 0, (self, _) => Steps(Table(self).Entries().Select(e => e.Key))) : values, P.Hidden);
            p.Define("entries", entries, P.Hidden);
            p.Define(JsSymbol.Iterator, isMap ? entries : values, P.Hidden);
            p.Define(JsSymbol.ToStringTag, isMap ? "Map" : "Set", P.Configurable);
        }

        Method(MapPrototype, "get", 1, (self, a) => Table(self).TryGet(a[0], out var value) ? value : null);
        Method(MapPrototype, "set", 2, (self, a) =>
        {
            Table(self).Set(a[0], a[1]);
            return self;
        });
        Method(SetPrototype, "add", 1, (self, a) =>
        {
            Table(self).Set(a[0], a[0]);
            return self;
        });

        static System.Runtime.CompilerServices.ConditionalWeakTable<object, object> Weak(object? self) => ((JsWeakTable)self!).Table;
        Constructor("WeakMap", 0, WeakMapPrototype, null, (_, _) => new JsWeakTable(WeakMapPrototype));
        Constructor("WeakSet", 0, WeakSetPrototype, null, (_, _) => new JsWeakTable(WeakSetPrototype));
        foreach (var p in (ReadOnlySpan<JsObject>)[WeakMapPrototype, WeakSetPrototype])
        {
            Method(p, "has", 1, (self, a) => Runtime.Box(a[0] is JsObject key && Weak(self).TryGetValue(key, out _)));
            Method(p, "delete", 1, (self, a) => Runtime.Box(a[0] is JsObject key && Weak(self).Remove(key)));
        }

        Method(WeakMapPrototype, "get", 1, (self, a) => a[0] is JsObject key && Weak(self).TryGetValue(key, out var value) && value != Weak(self) ? value : null);
        Method(WeakMapPrototype, "set", 2, (self, a) =>
        {
            Weak(self).AddOrUpdate(a[0] as JsObject ?? throw Runtime.TypeError("Invalid value used as weak map key"), a[1] ?? Weak(self));
            return self;
        });
        Method(WeakSetPrototype, "add", 1, (self, a) =>
        {
            Weak(self).AddOrUpdate(a[0] as JsObject ?? throw Runtime.TypeError("Invalid value used in weak set"), Runtime.True);
            return self;
        });
    }

    // Promise

    private void AddPromise()
    {
        var type = Constructor("Promise", 1, PromisePrototype, null, (_, a) =>
        {
            var promise = new JsPromise(this);
            try
            {
                Runtime.Call(a[0], null, Function("", 1, (_, v) => promise.Resolve(v[0])), Function("", 1, (_, v) => promise.Settle(v[0], isRejected: true)));
            }
            catch (JsException e)
            {
                promise.Settle(e.Value, isRejected: true);
            }

            return promise;
        });
        JsPromise Of(object? value)
        {
            if (value is JsPromise before)
            {
                return before;
            }

            var promise = new JsPromise(this);
            promise.Resolve(value);
            return promise;
        }

        Method(type, "resolve", 1, (_, a) => Of(a[0]));
        Method(type, "reject", 1, (_, a) =>
        {
            var promise = new JsPromise(this);
            promise.Settle(a[0], isRejected: true);
            return promise;
        });
        foreach (var name in (ReadOnlySpan<string>)["all", "allSettled", "race", "any"])
        {
            Method(type, name, 1, (_, a) =>
            {
                var (result, values) = (new JsPromise(this), ToList(a[0]));
                var (results, left) = (new object?[values.Count], values.Count);
                if (left == 0 && name != "race")
                {
                    result.Resolve(Array(results));
                }

                for (var i = 0; i < values.Count; i++)
                {
                    var place = i;
                    void Done(object? value)
                    {
                        results[place] = value;
                        if (--left == 0)
                        {
                            result.Settle(name == "any" ? Runtime.TypeError("All promises were rejected").Value : Array(results), name == "any");
                        }
                    }

                    JsObject Outcome(string status, string key, object? value)
                    {
                        var outcome = new JsObject(ObjectPrototype);
                        outcome.Add("status", status, P.All);
                        outcome.Add(key, value, P.All);
                        return outcome;
                    }

                    Of(values[i]).Then(
                        value =>
                        {
                            if (name is "race" or "any")
                            {
                                result.Settle(value, isRejected: false);
                            }
                            else
                            {
                                Done(name == "all" ? value : Outcome("fulfilled", "value", value));
                            }
                        },
                        reason =>
                        {
                            if (name is "race" or "all")
                            {
                                result.Settle(reason, isRejected: true);
                            }
                            else
                            {
                                Done(name == "any" ? reason : Outcome("rejected", "reason", reason));
                            }
                        });
                }

                return result;
            });
        }

        Method(PromisePrototype, "then", 2, (self, a) =>
        {
            var (next, onValue, onError) = (new JsPromise(this), a[0], a[1]);
            void Run(object? function, object? value, bool isRejected)
            {
                if (!Runtime.TypeIs(function, "function"))
                {
                    next.Settle(value, isRejected);
                    return;
                }

                try
                {
                    next.Resolve(Runtime.Call(function, null, value));
                }
                catch (JsException e)
                {
                    next.Settle(e.Value, isRejected: true);
                }
            }

            ((JsPromise)self!).Then(v => Run(onValue, v, false), e => Run(onError, e, true));
            return next;
        });
        Method(PromisePrototype, "catch", 1, (self, a) => Runtime.Call(Runtime.Get(self, "then"), self, null, a[0]));
        Method(PromisePrototype, "finally", 1, (self, a) =>
        {
            var function = a[0];
            return Runtime.Call(Runtime.Get(self, "then"), self,
                Function("", 1, (_, v) => { Runtime.Call(function, null); return v[0]; }),
                Function("", 1, (_, v) => { Runtime.Call(function, null); throw new JsException(v[0]); }));
        });
        PromisePrototype.Define(JsSymbol.ToStringTag, "Promise", P.Configurable);
        Method(Global, "queueMicrotask", 1, (_, a) =>
        {
            var function = a[0];
            Jobs.Enqueue(() => Runtime.Call(function, null));
            return null;
        });
    }

    // JSON

    private void AddJson()
    {
        var json = new JsObject(ObjectPrototype);
        Global.Define("JSON", json, P.Hidden);
        json.Define(JsSymbol.ToStringTag, "JSON", P.Configurable);
        Method(json, "parse", 2, (_, a) =>
        {
            var value = new JsonReader(this, Runtime.ToStr(a[0])).Read();
            return a[1] is JsFunction revive ? Revive(revive, value) : value;
        });
        Method(json, "stringify", 3, (_, a) => new JsonWriter(a[1], a[2]).Write(a[0]));
    }

    private object? Revive(JsFunction revive, object? value)
    {
        object? Walk(JsObject holder, object key)
        {
            var current = holder.Get(key);
            if (current is JsObject o)
            {
                foreach (var name in o.OwnKeys().Where(o.IsEnumerable).ToList())
                {
                    if (Walk(o, name) is { } changed)
                    {
                        o.Define(name, changed);
                    }
                    else
                    {
                        o.Delete(name);
                    }
                }
            }

            return Runtime.Call(revive, holder, key, current);
        }

        var root = new JsObject(ObjectPrototype);
        root.Add("", value, P.All);
        return Walk(root, "");
    }

    // Date

    private static readonly string[] s_days = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
    private static readonly string[] s_months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    private static double DaysFrom(double year, double month)
    {
        year += Math.Floor(month / 12);
        month = (month % 12 + 12) % 12;
        // From 1 March, so that the leap day comes last.
        var y = month < 2 ? year - 1 : year;
        var era = Math.Floor(y / 400);
        var yearOfEra = y - era * 400;
        var dayOfYear = Math.Floor((153 * (month + (month > 1 ? -2 : 10)) + 2) / 5);
        return era * 146097 + yearOfEra * 365 + Math.Floor(yearOfEra / 4) - Math.Floor(yearOfEra / 100) + dayOfYear - 719468;
    }

    private static double TimeOf(ReadOnlySpan<double> parts)
    {
        foreach (var part in parts)
        {
            if (!double.IsFinite(part))
            {
                return double.NaN;
            }
        }

        return (DaysFrom(Math.Truncate(parts[0]), Math.Truncate(parts[1])) + Math.Truncate(parts[2]) - 1) * 86400000
            + Math.Truncate(parts[3]) * 3600000 + Math.Truncate(parts[4]) * 60000 + Math.Truncate(parts[5]) * 1000 + Math.Truncate(parts[6]);
    }

    // Year, month, day, hour, minute, second, millisecond and day of the week
    private static double[] PartsOf(double time)
    {
        if (double.IsNaN(time))
        {
            return [.. Enumerable.Repeat(double.NaN, 8)];
        }

        var days = Math.Floor(time / 86400000);
        var rest = time - days * 86400000;
        var z = days + 719468;
        var era = Math.Floor(z / 146097);
        var dayOfEra = z - era * 146097;
        var yearOfEra = Math.Floor((dayOfEra - Math.Floor(dayOfEra / 1460) + Math.Floor(dayOfEra / 36524) - Math.Floor(dayOfEra / 146096)) / 365);
        var dayOfYear = dayOfEra - (365 * yearOfEra + Math.Floor(yearOfEra / 4) - Math.Floor(yearOfEra / 100));
        var m = Math.Floor((5 * dayOfYear + 2) / 153);
        var month = m < 10 ? m + 2 : m - 10;
        return
        [
            yearOfEra + era * 400 + (month < 2 ? 1 : 0), month, dayOfYear - Math.Floor((153 * m + 2) / 5) + 1,
            Math.Floor(rest / 3600000), Math.Floor(rest / 60000) % 60, Math.Floor(rest / 1000) % 60, rest % 1000, ((days + 4) % 7 + 7) % 7,
        ];
    }

    private static double Offset(double utc) => double.IsNaN(utc) || Math.Abs(utc) > 6e13 ? 0
        : TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds((long)utc)).TotalMilliseconds;

    private static double ToLocal(double utc) => utc + Offset(utc);

    private static double ToUtc(double local)
    {
        var guess = local - Offset(local);
        return local - Offset(guess);
    }

    private static double Clip(double time) => Math.Abs(time) <= 8.64e15 ? Math.Truncate(time) + 0 : double.NaN;

    internal static double ParseDate(string text)
    {
        var match = System.Text.RegularExpressions.Regex.Match(text,
            @"^([+-]\d{6}|\d{4})(?:-(\d\d)(?:-(\d\d))?)?(?:[T ](\d\d):(\d\d)(?::(\d\d)(?:[.,](\d{1,9}))?)?(Z|[+-]\d\d:?\d\d)?)?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var other) ? other.ToUnixTimeMilliseconds() : double.NaN;
        }

        double Part(int group, double missing) => match.Groups[group].Success ? double.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : missing;
        var milliseconds = match.Groups[7].Success ? Math.Floor(double.Parse($"0.{match.Groups[7].Value}", CultureInfo.InvariantCulture) * 1000 + 1e-6) : 0;
        var (month, day) = (Part(2, 1), Part(3, 1));
        if (month is < 1 or > 12 || day is < 1 or > 31 || Part(4, 0) > 24 || Part(5, 0) > 59 || Part(6, 0) > 59)
        {
            return double.NaN;
        }

        var time = TimeOf([Part(1, 0), month - 1, day, Part(4, 0), Part(5, 0), Part(6, 0), milliseconds]);
        var zone = match.Groups[8].Value;
        // A day alone is in UTC, but a day with a time is local.
        return !match.Groups[4].Success || zone == "Z" ? time
            : zone.Length == 0 ? ToUtc(time)
            : time - (zone[0] == '-' ? -1 : 1) * (int.Parse(zone.AsSpan(1, 2), CultureInfo.InvariantCulture) * 60 + int.Parse(zone.AsSpan(zone.Length - 2), CultureInfo.InvariantCulture)) * 60000;
    }

    private void AddDate()
    {
        static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        static double Time(object? self) => (self as JsDate)?.Time ?? throw Runtime.TypeError("this is not a Date object.");
        static double FromParts(Args a)
        {
            var parts = new double[] { 0, 0, 1, 0, 0, 0, 0 };
            for (var i = 0; i < Math.Min(a.Count, 7); i++)
            {
                parts[i] = Runtime.ToNumber(a[i]);
            }

            parts[0] += parts[0] is >= 0 and <= 99 ? 1900 : 0;
            return TimeOf(parts);
        }

        var type = Constructor("Date", 7, DatePrototype, (_, _) => Describe(Now()), (_, a) =>
        {
            if (a.Count == 0)
            {
                return new JsDate(DatePrototype, Now());
            }

            if (a.Count > 1)
            {
                return new JsDate(DatePrototype, Clip(ToUtc(FromParts(a))));
            }

            var value = a[0] is JsDate date ? date.Time : Runtime.ToPrimitive(a[0]);
            return new JsDate(DatePrototype, Clip(value is string text ? ParseDate(text) : Runtime.ToNumber(value)));
        });
        Method(type, "now", 0, (_, _) => Now());
        Method(type, "parse", 1, (_, a) => Runtime.Box(ParseDate(Runtime.ToStr(a[0]))));
        Method(type, "UTC", 7, (_, a) => Runtime.Box(Clip(FromParts(a))));
        static string Pad(double value, int length = 2) => Runtime.ToStr(value).PadLeft(length, '0');
        static string Describe(double time)
        {
            if (double.IsNaN(time))
            {
                return "Invalid Date";
            }

            var (p, offset) = (PartsOf(ToLocal(time)), Offset(time) / 60000);
            return $"{s_days[(int)p[7]]} {s_months[(int)p[1]]} {Pad(p[2])} {Pad(p[0], 4)} {Pad(p[3])}:{Pad(p[4])}:{Pad(p[5])} GMT{(offset < 0 ? "-" : "+")}{Pad(Math.Floor(Math.Abs(offset) / 60))}{Pad(Math.Abs(offset) % 60)}";
        }

        var d = DatePrototype;
        Method(d, "getTime", 0, (self, _) => Time(self));
        Method(d, "valueOf", 0, (self, _) => Time(self));
        Method(d, "getTimezoneOffset", 0, (self, _) => Runtime.Box(double.IsNaN(Time(self)) ? double.NaN : 0 - Offset(Time(self)) / 60000));
        Method(d, "toString", 0, (self, _) => Describe(Time(self)));
        Method(d, "toISOString", 0, (self, _) =>
        {
            var p = PartsOf(double.IsNaN(Time(self)) ? throw Runtime.RangeError("Invalid time value") : Time(self));
            var year = p[0] is >= 0 and <= 9999 ? Pad(p[0], 4) : (p[0] < 0 ? "-" : "+") + Pad(Math.Abs(p[0]), 6);
            return $"{year}-{Pad(p[1] + 1)}-{Pad(p[2])}T{Pad(p[3])}:{Pad(p[4])}:{Pad(p[5])}.{Pad(p[6], 3)}Z";
        });
        Method(d, "toJSON", 1, (self, _) => double.IsNaN(Time(self)) ? Null.Value : Runtime.Call(Runtime.Get(self, "toISOString"), self));
        foreach (var (name, format) in (ReadOnlySpan<(string, string)>)[("toLocaleDateString", "d"), ("toLocaleTimeString", "T"), ("toLocaleString", "G")])
        {
            Method(d, name, 0, (self, a) => double.IsNaN(Time(self)) ? "Invalid Date"
                : DateTimeOffset.FromUnixTimeMilliseconds((long)Time(self)).ToLocalTime().DateTime.ToString(format, CultureOf(a[0])));
        }

        Method(d, JsSymbol.ToPrimitive, "[Symbol.toPrimitive]", 1, (self, a) => a[0] is "number" ? Time(self) : Describe(Time(self)));
        Method(d, "setTime", 1, (self, a) => ((JsDate)self!).Time = Clip(Runtime.ToNumber(a[0])));
        foreach (var (name, part) in (ReadOnlySpan<(string, int)>)[("FullYear", 0), ("Month", 1), ("Date", 2), ("Hours", 3), ("Minutes", 4), ("Seconds", 5), ("Milliseconds", 6), ("Day", 7)])
        {
            foreach (var isUtc in (ReadOnlySpan<bool>)[false, true])
            {
                Method(d, $"get{(isUtc ? "UTC" : "")}{name}", 0, (self, _) => Runtime.Box(PartsOf(isUtc ? Time(self) : ToLocal(Time(self)))[part]));
                if (part == 7)
                {
                    continue;
                }

                Method(d, $"set{(isUtc ? "UTC" : "")}{name}", 1, (self, a) =>
                {
                    var time = Time(self);
                    var parts = PartsOf(double.IsNaN(time) && part == 0 ? 0 : isUtc ? time : ToLocal(time));
                    var last = part < 3 ? 3 : 7;
                    for (var i = 0; i < Math.Max(1, a.Count) && part + i < last; i++)
                    {
                        parts[part + i] = Runtime.ToNumber(a[i]);
                    }

                    var changed = TimeOf(parts.AsSpan(0, 7));
                    return Runtime.Box(((JsDate)self!).Time = Clip(isUtc ? changed : ToUtc(changed)));
                });
            }
        }
    }
}

/// <summary>The entries of a Map or a Set, in the order they came. Going through them sees what is added meanwhile.</summary>
internal sealed class OrderedTable
{
    private readonly Dictionary<object, int> _places = new(new KeyComparer());
    private readonly List<(object? Key, object? Value, bool IsThere)> _entries = [];

    private static readonly object s_undefined = new();

    public int Count => _places.Count;

    private static object KeyOf(object? key) => key switch { null => s_undefined, Rope => key.ToString()!, double number when number == 0 => Runtime.Box(0), _ => key };

    public bool TryGet(object? key, out object? value)
    {
        var isThere = _places.TryGetValue(KeyOf(key), out var place);
        value = isThere ? _entries[place].Value : null;
        return isThere;
    }

    public void Set(object? key, object? value)
    {
        if (_places.TryGetValue(KeyOf(key), out var place))
        {
            _entries[place] = _entries[place] with { Value = value };
            return;
        }

        _places[KeyOf(key)] = _entries.Count;
        _entries.Add((key, value, true));
    }

    public bool Remove(object? key)
    {
        if (!_places.Remove(KeyOf(key), out var place))
        {
            return false;
        }

        _entries[place] = default;
        if (_places.Count == 0)
        {
            _entries.Clear();
        }

        return true;
    }

    public void Clear()
    {
        _places.Clear();
        for (var i = 0; i < _entries.Count; i++)
        {
            _entries[i] = default;
        }
    }

    public IEnumerable<(object? Key, object? Value)> Entries()
    {
        for (var i = 0; i < _entries.Count; i++)
        {
            if (_entries[i] is (var key, var value, true))
            {
                yield return (key, value);
            }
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

internal sealed class JsTable(JsObject proto, string name) : JsObject(proto)
{
    public OrderedTable Table { get; } = new();

    public override string Class => name;
}

internal sealed class JsWeakTable(JsObject proto) : JsObject(proto)
{
    public System.Runtime.CompilerServices.ConditionalWeakTable<object, object> Table { get; } = [];
}

internal sealed class JsPromise(Realm realm) : JsObject(realm.PromisePrototype)
{
    private readonly List<Action> _waiting = [];
    private bool _isSettled, _isRejected, _isResolved;
    private object? _value;

    public object? Resolve(object? value)
    {
        if (_isResolved)
        {
            return null;
        }

        _isResolved = true;
        if (value is JsObject o && !ReferenceEquals(o, this) && o.Get("then") is JsFunction then)
        {
            realm.Jobs.Enqueue(() =>
            {
                try
                {
                    Runtime.Call(then, o,
                        new NativeFunction(realm, "", 1, (_, a) => { SettleNow(a[0], false); return null; }),
                        new NativeFunction(realm, "", 1, (_, a) => { SettleNow(a[0], true); return null; }));
                }
                catch (JsException e)
                {
                    SettleNow(e.Value, isRejected: true);
                }
            });
            return null;
        }

        SettleNow(value, isRejected: false);
        return null;
    }

    public object? Settle(object? value, bool isRejected)
    {
        if (!_isResolved)
        {
            _isResolved = true;
            SettleNow(value, isRejected);
        }

        return null;
    }

    private void SettleNow(object? value, bool isRejected)
    {
        if (_isSettled)
        {
            return;
        }

        (_isSettled, _isRejected, _value) = (true, isRejected, value);
        _waiting.ForEach(realm.Jobs.Enqueue);
        _waiting.Clear();
    }

    public void Then(Action<object?> onValue, Action<object?> onError)
    {
        void Run() => (_isRejected ? onError : onValue)(_value);
        if (_isSettled)
        {
            realm.Jobs.Enqueue(Run);
        }
        else
        {
            _waiting.Add(Run);
        }
    }
}

internal ref struct JsonReader(Realm realm, string text)
{
    private int _position;

    private JsException Unexpected() => Runtime.Error(realm.SyntaxErrorPrototype,
        _position >= text.Length ? "Unexpected end of JSON input" : $"Unexpected token '{text[_position]}' in JSON at position {_position}");

    private char Next()
    {
        while (_position < text.Length && text[_position] is ' ' or '\n' or '\r' or '\t')
        {
            _position++;
        }

        return _position < text.Length ? text[_position] : '\0';
    }

    public object? Read()
    {
        var value = ReadValue();
        Next();
        return _position < text.Length ? throw Unexpected() : value;
    }

    private object? ReadValue()
    {
        switch (Next())
        {
            case '{':
                var o = new JsObject(realm.ObjectPrototype);
                _position++;
                if (Next() == '}')
                {
                    _position++;
                    return o;
                }

                while (true)
                {
                    var key = Next() == '"' ? ReadText() : throw Unexpected();
                    if (Next() != ':')
                    {
                        throw Unexpected();
                    }

                    _position++;
                    var value = ReadValue();
                    o.Define(key, value);
                    var next = Next();
                    if (next is not (',' or '}'))
                    {
                        throw Unexpected();
                    }

                    _position++;
                    if (next == '}')
                    {
                        return o;
                    }
                }

            case '[':
                var array = new JsArray(realm.ArrayPrototype, []);
                _position++;
                if (Next() == ']')
                {
                    _position++;
                    return array;
                }

                while (true)
                {
                    array.Push(ReadValue());
                    var next = Next();
                    if (next is not (',' or ']'))
                    {
                        throw Unexpected();
                    }

                    _position++;
                    if (next == ']')
                    {
                        return array;
                    }
                }

            case '"':
                return ReadText();
            case 't' when Eat("true"): return Runtime.True;
            case 'f' when Eat("false"): return Runtime.False;
            case 'n' when Eat("null"): return Null.Value;
            case '-' or >= '0' and <= '9':
                var start = _position++;
                while (_position < text.Length && text[_position] is >= '0' and <= '9' or '.' or 'e' or 'E' or '+' or '-')
                {
                    _position++;
                }

                return double.TryParse(text.AsSpan(start, _position - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? Runtime.Box(number) : throw Unexpected();
            default:
                throw Unexpected();
        }
    }

    private bool Eat(string word)
    {
        if (string.CompareOrdinal(text, _position, word, 0, word.Length) != 0)
        {
            return false;
        }

        _position += word.Length;
        return true;
    }

    private string ReadText()
    {
        var start = ++_position;
        var length = text.AsSpan(start).IndexOfAny('"', '\\');
        if (length >= 0 && text[start + length] == '"')
        {
            _position = start + length + 1;
            return text.Substring(start, length);
        }

        var value = new StringBuilder();
        while (_position < text.Length && text[_position] != '"')
        {
            var c = text[_position++];
            if (c != '\\')
            {
                value.Append(c);
                continue;
            }

            c = _position < text.Length ? text[_position++] : throw Unexpected();
            switch (c)
            {
                case 'n': value.Append('\n'); break;
                case 't': value.Append('\t'); break;
                case 'r': value.Append('\r'); break;
                case 'b': value.Append('\b'); break;
                case 'f': value.Append('\f'); break;
                case '"' or '\\' or '/': value.Append(c); break;
                case 'u' when _position + 4 <= text.Length && int.TryParse(text.AsSpan(_position, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code):
                    value.Append((char)code);
                    _position += 4;
                    break;
                default: throw Unexpected();
            }
        }

        if (_position >= text.Length)
        {
            throw Unexpected();
        }

        _position++;
        return value.ToString();
    }
}

internal sealed class JsonWriter
{
    private readonly StringBuilder _text = new();
    private readonly JsFunction? _replace;
    private readonly HashSet<string>? _only;
    private readonly string _space;
    private readonly List<JsObject> _inside = [];

    public JsonWriter(object? replace, object? space)
    {
        _replace = replace as JsFunction;
        _only = replace is JsArray names ? [.. names.Values.ToArray().Select(Runtime.ToStr)] : null;
        _space = space is double count ? new string(' ', (int)Math.Clamp(count, 0, 10)) : space is string text ? text[..Math.Min(10, text.Length)] : "";
    }

    public string? Write(object? value)
    {
        var holder = new JsObject(null);
        holder.Add("", value, P.All);
        return Write(holder, "", value) ? _text.ToString() : null;
    }

    private bool Write(JsObject holder, string key, object? value)
    {
        if (value is JsObject o && o.Get("toJSON") is JsFunction convert)
        {
            value = Runtime.Call(convert, value, key);
        }

        if (_replace is not null)
        {
            value = Runtime.Call(_replace, holder, key, value);
        }

        switch (value is JsWrapper wrapper ? wrapper.Value : value)
        {
            case null or JsSymbol or JsFunction or BoundFunction:
                return false;
            case Null:
                _text.Append("null");
                return true;
            case bool truth:
                _text.Append(truth ? "true" : "false");
                return true;
            case double number:
                _text.Append(double.IsFinite(number) ? Runtime.ToStr(number) : "null");
                return true;
            case string or Rope:
                Quote(Runtime.ToStr(value));
                return true;
            case JsObject inner:
                WriteObject(inner);
                return true;
            default:
                throw Runtime.TypeError("Do not know how to serialize a BigInt");
        }
    }

    private void WriteObject(JsObject o)
    {
        if (_inside.Contains(o))
        {
            throw Runtime.TypeError("Converting circular structure to JSON");
        }

        _inside.Add(o);
        var isFirst = true;
        if (o is JsArray array)
        {
            _text.Append('[');
            for (var i = 0; i < array.Count; i++)
            {
                Separate(ref isFirst);
                if (!Write(o, Runtime.ToStr(i), array.Items[i]))
                {
                    _text.Append("null");
                }
            }
        }
        else
        {
            _text.Append('{');
            foreach (var key in o.OwnKeys())
            {
                if (key is not string name || !o.IsEnumerable(key) || _only?.Contains(name) == false)
                {
                    continue;
                }

                var (length, wasFirst) = (_text.Length, isFirst);
                Separate(ref isFirst);
                Quote(name);
                _text.Append(_space.Length > 0 ? ": " : ":");
                if (!Write(o, name, o.Get(name)))
                {
                    _text.Length = length;
                    isFirst = wasFirst;
                }
            }
        }

        _inside.RemoveAt(_inside.Count - 1);
        if (!isFirst)
        {
            NewLine();
        }

        _text.Append(o is JsArray ? ']' : '}');
    }

    private void Separate(ref bool isFirst)
    {
        if (!isFirst)
        {
            _text.Append(',');
        }

        isFirst = false;
        NewLine();
    }

    private void NewLine()
    {
        if (_space.Length > 0)
        {
            _text.Append('\n').Insert(_text.Length, _space, _inside.Count);
        }
    }

    private void Quote(string value)
    {
        _text.Append('"');
        var start = 0;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            var isAlone = char.IsSurrogate(c) && !(char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                && !(char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(value[i - 1]));
            if (c is not ('"' or '\\' or < ' ') && !isAlone)
            {
                continue;
            }

            _text.Append(value, start, i - start);
            start = i + 1;
            _text.Append(c switch
            {
                '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", '\b' => "\\b", '\f' => "\\f",
                _ => $"\\u{(int)c:x4}",
            });
        }

        _text.Append(value, start, value.Length - start).Append('"');
    }
}
