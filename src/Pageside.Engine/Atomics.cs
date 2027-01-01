using System.Numerics;

namespace Pageside.Engine;

// A script is alone in its engine, and no other thread can have its memory. So everything is atomic already, and there is nobody to wait for.
public sealed partial class Realm
{
    /// <summary>A typed array with whole numbers, which is the only kind that Atomics works with.</summary>
    private static JsTyped WholeNumbers(object? value, bool isForWaiting = false)
    {
        var typed = Usable(value);
        return (isForWaiting ? typed.Kind is NumberKind.Int32 or NumberKind.BigInt64 : typed.Kind is not (NumberKind.Uint8Clamped or NumberKind.Float16 or NumberKind.Float32 or NumberKind.Float64)) ? typed
            : throw Runtime.TypeError($"{typed.Name} can't be used here");
    }

    private static int PlaceIn(JsTyped typed, object? index)
    {
        var length = typed.Length;
        var place = Runtime.ToIndex(index, "Invalid atomic access index");
        return place < length ? (int)place : throw Runtime.RangeError("Invalid atomic access index");
    }

    private static object WholeNumber(object? value, NumberKind kind) => Numbers.IsBig(kind) ? Runtime.ToBigInt(value) : Runtime.Box(Runtime.ToInteger(value) + 0.0);

    private void AddAtomics()
    {
        var atomics = new JsObject(ObjectPrototype);
        Global.Define("Atomics", atomics, P.Hidden);
        Tag(atomics, "Atomics");

        // Making numbers of the arguments can run scripts, and they can take the buffer away.
        static object Current(JsTyped typed, int place) => Usable(typed).At(place) ?? throw Runtime.RangeError("Invalid atomic access index");

        void Change(string name, Func<BigInteger, BigInteger, BigInteger> changeBig, Func<int, int, int> change) => Method(atomics, name, 3, (_, a) =>
        {
            var typed = WholeNumbers(a[0]);
            var place = PlaceIn(typed, a[1]);
            var number = WholeNumber(a[2], typed.Kind);
            var before = Current(typed, place);
            typed.Write(place, before is BigInteger big ? changeBig(big, (BigInteger)number) : Runtime.Box(change(Runtime.ToInt32(before), Runtime.ToInt32(number))));
            return before;
        });
        Change("add", (a, b) => a + b, (a, b) => a + b);
        Change("sub", (a, b) => a - b, (a, b) => a - b);
        Change("and", (a, b) => a & b, (a, b) => a & b);
        Change("or", (a, b) => a | b, (a, b) => a | b);
        Change("xor", (a, b) => a ^ b, (a, b) => a ^ b);
        Change("exchange", (_, b) => b, (_, b) => b);

        Method(atomics, "compareExchange", 4, (_, a) =>
        {
            var typed = WholeNumbers(a[0]);
            var place = PlaceIn(typed, a[1]);
            var (wanted, number) = (WholeNumber(a[2], typed.Kind), WholeNumber(a[3], typed.Kind));
            var before = Current(typed, place);
            // What is wanted can be too large to fit, and is the same as what it would be there.
            Span<byte> bytes = stackalloc byte[8];
            Numbers.Write(bytes, typed.Kind, wanted);
            if (Runtime.SameValue(Numbers.Read(bytes, typed.Kind), before))
            {
                typed.Write(place, number);
            }

            return before;
        });
        Method(atomics, "load", 2, (_, a) => WholeNumbers(a[0]) is var typed ? Current(typed, PlaceIn(typed, a[1])) : null);
        Method(atomics, "store", 3, (_, a) =>
        {
            var typed = WholeNumbers(a[0]);
            var place = PlaceIn(typed, a[1]);
            var number = WholeNumber(a[2], typed.Kind);
            Current(typed, place);
            typed.Write(place, number);
            return number;
        });
        Method(atomics, "isLockFree", 1, (_, a) => Runtime.Box(Runtime.ToInteger(a[0]) is 1 or 2 or 4 or 8));
        Method(atomics, "notify", 3, (_, a) =>
        {
            PlaceIn(WholeNumbers(a[0], isForWaiting: true), a[1]);
            if (a[2] is not null)
            {
                Runtime.ToInteger(a[2]);
            }

            return Runtime.Box(0);
        });
        Method(atomics, "wait", 4, (_, a) =>
        {
            var typed = WholeNumbers(a[0], isForWaiting: true);
            if (!typed.Buffer.IsShared)
            {
                throw Runtime.TypeError("Atomics.wait needs a SharedArrayBuffer");
            }

            PlaceIn(typed, a[1]);
            WholeNumber(a[2], typed.Kind);
            Runtime.ToNumber(a[3]);
            throw Runtime.TypeError("Atomics.wait can't be called here, as nothing else runs that could end the waiting");
        });
        Method(atomics, "pause", 0, (_, a) => a[0] is null || a[0] is double count && double.IsInteger(count) ? null : throw Runtime.TypeError("Atomics.pause takes a whole number"));
    }
}
