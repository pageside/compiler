using System.Numerics;
using System.Runtime.CompilerServices;

namespace Pageside.Engine;

// Short ways through the built in methods that programs call most, for when they get what they nearly always do. They are called in the same way as
// functions in scripts. Everything else goes on to the method itself.
public sealed unsafe partial class Realm
{
    private interface IMath
    {
        static abstract double Of(double x);
    }

    private readonly struct Floor : IMath
    {
        public static double Of(double x) => Math.Floor(x);
    }

    private readonly struct Ceiling : IMath
    {
        public static double Of(double x) => Math.Ceiling(x);
    }

    private readonly struct Absolute : IMath
    {
        public static double Of(double x) => Math.Abs(x);
    }

    private readonly struct Whole : IMath
    {
        public static double Of(double x) => Math.Truncate(x);
    }

    private readonly struct LeadingZeros : IMath
    {
        public static double Of(double x) => BitOperations.LeadingZeroCount((uint)Runtime.ToInt32(x));
    }

    // What makes a number of a date, and where that is.
    private Shape? _dateShape;
    private object? _valueOf, _toPrimitive;
    private int _valueOfPlace, _toPrimitivePlace;

    /// <summary>Whether a date becomes a number in the usual way.</summary>
    internal bool IsUsual(JsDate date) => date.Shape.Count == 0 && ReferenceEquals(date.Proto, DatePrototype)
        && ReferenceEquals(DatePrototype.Shape, _dateShape) && ReferenceEquals(DatePrototype.Slots[_valueOfPlace], _valueOf)
        && ReferenceEquals(DatePrototype.Slots[_toPrimitivePlace], _toPrimitive);

    private object? _charCodeAt;
    private int _charCodeAtPlace;

    /// <summary>Whether nobody has changed what charCodeAt of a text does. A property never moves to another place.</summary>
    internal bool HasUsualCharCodeAt => ReferenceEquals(StringPrototype.Slots[_charCodeAtPlace], _charCodeAt);

    private void AddQuick()
    {
        static void Quick(JsObject? target, string name, delegate*<JsFunction, object?, int, object?, object?, object?, object?[]?, object?> code) =>
            ((NativeFunction)target!.Get(name)!).Code = code;
        Quick(ArrayPrototype, "push", &Push);
        ((NativeFunction)ArrayPrototype.Get("push")!).IsPush = true;
        Quick(ArrayType, "isArray", &IsArray);
        Quick(ObjectPrototype, "hasOwnProperty", &HasOwnProperty);
        Quick(MapPrototype, "get", &GetFromMap);
        Quick(MapPrototype, "has", &IsInMap);
        Quick(SetPrototype, "has", &IsInSet);
        Quick(RegExpPrototype, "exec", &Execute);
        Quick(RegExpPrototype, "test", &Test);
        Quick(StringPrototype, "charCodeAt", &CharCodeAt);
        ((NativeFunction)StringPrototype.Get("charCodeAt")!).IsCharCodeAt = true;
        Quick(StringPrototype, "charAt", &CharAt);
        Quick(StringPrototype, "match", &MatchIn);
        Quick(StringPrototype, "slice", &Slice);
        Quick(StringPrototype, "indexOf", &IndexOf);
        _objectShape = ObjectPrototype.Shape;
        (_arrayShape, _constructorPlace, _speciesPlace) = (ArrayPrototype.Shape, ArrayPrototype.Shape.Find("constructor"), ArrayType.Shape.Find(JsSymbol.Species));
        _species = ArrayType.Slots[_speciesPlace];
        (_dateShape, _valueOfPlace, _toPrimitivePlace) = (DatePrototype.Shape, DatePrototype.Shape.Find("valueOf"), DatePrototype.Shape.Find(JsSymbol.ToPrimitive));
        (_valueOf, _toPrimitive) = (DatePrototype.Slots[_valueOfPlace], DatePrototype.Slots[_toPrimitivePlace]);
        _charCodeAtPlace = StringPrototype.Shape.Find("charCodeAt");
        _charCodeAt = StringPrototype.Slots[_charCodeAtPlace];
        var math = Global.Get("Math") as JsObject;
        Quick(math, "floor", &Calculate<Floor>);
        Quick(math, "ceil", &Calculate<Ceiling>);
        Quick(math, "abs", &Calculate<Absolute>);
        Quick(math, "trunc", &Calculate<Whole>);
        Quick(math, "clz32", &Calculate<LeadingZeros>);
    }

    private static object? Push(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more)
    {
        if (@this is not JsArray { IsPlain: true } array)
        {
            return NativeFunction.Run(self, @this, count, a, b, c, more);
        }

        if (count == 1)
        {
            array.Push(a);
            return Runtime.Box(array.Count);
        }

        for (var i = 0; i < count; i++)
        {
            array.Push(i switch { 0 => a, 1 => b, 2 => c, _ => more![i - 3] });
        }

        return Runtime.Box(array.Count);
    }

    private static object? IsArray(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more) => Runtime.Box(Runtime.IsArray(a));

    private static object? HasOwnProperty(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more) =>
        a is string key && @this is JsObject o and not JsProxy ? Runtime.Box(o.TryGetOwn(key, out _, out _)) : NativeFunction.Run(self, @this, count, a, b, c, more);

    private static object? GetFromMap(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more) =>
        @this is JsTable { IsMap: true } map ? map.Table.TryGet(a, out var value) ? value : null : NativeFunction.Run(self, @this, count, a, b, c, more);

    private static object? IsInMap(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more) =>
        @this is JsTable { IsMap: true } map ? Runtime.Box(map.Table.TryGet(a, out _)) : NativeFunction.Run(self, @this, count, a, b, c, more);

    private static object? IsInSet(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more) =>
        @this is JsTable { IsMap: false } set ? Runtime.Box(set.Table.TryGet(a, out _)) : NativeFunction.Run(self, @this, count, a, b, c, more);

    private static object? Execute(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more) =>
        @this is JsRegExp expression && a is string text ? self.Realm.Execute(expression, text) ?? (object)Null.Value : NativeFunction.Run(self, @this, count, a, b, c, more);

    private static object? Test(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more)
    {
        if (@this is not JsRegExp expression || a is not string text || !self.Realm.HasUsualExec(expression))
        {
            return NativeFunction.Run(self, @this, count, a, b, c, more);
        }

        Span<int> places = stackalloc int[2];
        return Runtime.Box(self.Realm.FindNext(expression, text, places));
    }

    private static object? CharCodeAt(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more) =>
        @this is string text && a is double index && (int)index is var i && (uint)i < (uint)text.Length && i == index
            ? Runtime.Box((int)text[i]) : NativeFunction.Run(self, @this, count, a, b, c, more);

    private static object? CharAt(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more) =>
        @this is string text && a is double index && (int)index is var i && (uint)i < (uint)text.Length && i == index
            ? Runtime.CharText(text[i]) : NativeFunction.Run(self, @this, count, a, b, c, more);

    private static object? MatchIn(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more) =>
        @this is string text && a is JsRegExp expression && self.Realm.IsUsual(expression) ? self.Realm.Match(expression, text) : NativeFunction.Run(self, @this, count, a, b, c, more);

    private static object? Slice(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more)
    {
        if (@this is not string text || a is not double from || b is not (null or double) || b is double to && double.IsNaN(to) || double.IsNaN(from))
        {
            return NativeFunction.Run(self, @this, count, a, b, c, more);
        }

        var (start, end) = (PlaceIn(from, text.Length), b is double last ? PlaceIn(last, text.Length) : text.Length);
        return start < end ? text.Substring(start, end - start) : "";
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PlaceIn(double index, int length) => index < 0 ? (int)Math.Max(0, length + Math.Truncate(index)) : (int)Math.Min(index, length);

    private static object? IndexOf(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more) =>
        @this is string text && a is string what && b is null ? Runtime.Box(text.IndexOf(what, StringComparison.Ordinal)) : NativeFunction.Run(self, @this, count, a, b, c, more);

    private static object? Calculate<T>(JsFunction self, object? @this, int count, object? a, object? b, object? c, object?[]? more)
        where T : IMath => Runtime.Box(T.Of(Runtime.ToNumber(a)));
}
