using System.Numerics;

namespace Pageside.Engine;

/// <summary>Adds numbers without losing anything on the way, for Math.sumPrecise. Only the total is rounded.</summary>
internal sealed class ExactSum
{
    private const int Lowest = -1074;

    // What the numbers with the same exponent are together. There is room for more of them than anyone has time to add.
    private readonly Int128[] _parts = new Int128[2048];
    private bool _hasNumbers, _hasPositive, _hasNegative, _isNaN;

    public void Add(double number)
    {
        if (!double.IsFinite(number))
        {
            _isNaN |= double.IsNaN(number);
            _hasPositive |= number > 0;
            _hasNegative |= number < 0;
            return;
        }

        _hasNumbers |= number != 0 || !double.IsNegative(number);
        var bits = BitConverter.DoubleToInt64Bits(number);
        var exponent = (int)(bits >> 52 & 0x7FF);
        var digits = bits & 0xFFFFFFFFFFFFF | (exponent == 0 ? 0 : 1L << 52);
        // The smallest numbers have the same exponent as those that are a little larger.
        _parts[Math.Max(exponent, 1)] += number < 0 ? -digits : digits;
    }

    public double Total
    {
        get
        {
            if (_isNaN || _hasPositive && _hasNegative)
            {
                return double.NaN;
            }

            if (_hasPositive || _hasNegative)
            {
                return _hasPositive ? double.PositiveInfinity : double.NegativeInfinity;
            }

            if (!_hasNumbers)
            {
                return -0.0;
            }

            var total = BigInteger.Zero;
            for (var i = _parts.Length - 1; i > 0; i--)
            {
                total = (total << 1) + _parts[i];
            }

            return Round(total, Lowest);
        }
    }

    /// <summary>The number that is closest to one with a power of two.</summary>
    private static double Round(BigInteger number, int power)
    {
        var size = BigInteger.Abs(number);
        var more = (int)Math.Max(0, size.GetBitLength() - 53);
        var kept = size >> more;
        if (more > 0)
        {
            var (rest, half) = (size - (kept << more), BigInteger.One << (more - 1));
            kept += rest > half || rest == half && !kept.IsEven ? 1 : 0;
        }

        return Math.ScaleB((double)kept, more + power) * (number.Sign < 0 ? -1 : 1);
    }

    /// <summary>Divides whole numbers that can be too large to be numbers, and only rounds the answer.</summary>
    public static double Divide(Int128 number, Int128 by)
    {
        var (size, divisor) = (BigInteger.Abs(number), BigInteger.Abs(by));
        // With this many bits, one more tells if there is something after them.
        var power = (int)Math.Max(0, 66 - size.GetBitLength() + divisor.GetBitLength());
        var whole = BigInteger.DivRem(size << power, divisor, out var rest) << 1;
        return Round(whole + (rest.IsZero ? 0 : 1), -power - 1) * (Int128.Sign(number) * Int128.Sign(by) < 0 ? -1 : 1);
    }
}
