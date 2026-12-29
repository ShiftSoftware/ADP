#nullable enable

using System;

namespace ShiftSoftware.ADP.Lookup.Services;

/// <summary>
/// Turns a stored number into a decimal. A double keeps its 15 most significant digits and a float its 7, exactly
/// as .NET converted them up to version 10: 1.23 is 1.23 and 10.049999999999999 is 10.05. From .NET 11 the
/// runtime's own conversion keeps the binary noise (1.23 becomes 1.2299999999999999822364316060).
/// </summary>
/// <remarks>
/// The same arithmetic, in the same order, as the old conversion, so every digit and the scale are the same on
/// every runtime. Formatting with "G15" is not the same: it rounds the binary value, while the old conversion
/// rounded the scaled one, and for about 4% of the numbers with 16 or 17 digits the last digit differs.
/// </remarks>
internal static class DecimalConversion
{
    private const int MaxScale = 28;
    private const double Log10Of2 = 0.30102999566398120;
    private const double TwoToThe96 = 79228162514264337593543950336d; // decimal.MaxValue + 1

    private static readonly double[] PowersOfTen =
    [
        1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14,
        1e15, 1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22, 1e23, 1e24, 1e25, 1e26, 1e27, 1e28,
    ];

    /// <summary><see cref="Convert.ToDecimal(object, IFormatProvider)"/>, except for a double and a float.</summary>
    public static decimal ToDecimal(object? value, IFormatProvider? provider = null) => value switch
    {
        double number => Round(number, 15),
        float number => Round(number, 7),
        _ => Convert.ToDecimal(value, provider),
    };

    private static decimal Round(double value, int precision)
    {
        var number = Math.Abs(value);

        // NaN, infinity, or too large for a decimal: the runtime's own conversion throws.
        if (!(number < TwoToThe96))
            return Convert.ToDecimal(value);

        // Scale the number to an integer with `precision` digits. The binary exponent gives the scale, or one less.
        var exponent = (int)(BitConverter.DoubleToInt64Bits(number) >> 52) - 1022;
        var scale = Math.Min(precision - 1 - (int)Math.Floor(exponent * Log10Of2), MaxScale);

        if (scale == -1 && number < PowersOfTen[precision])
            scale = 0;

        var scaled = scale < 0 ? number / PowersOfTen[-scale] : number * PowersOfTen[scale];

        if (scaled < PowersOfTen[precision - 1] && scale < MaxScale)
        {
            scaled *= 10;
            scale++;
        }

        var digits = (long)Math.Round(scaled); // a tie goes to the even digit

        if (digits == 0)
            return 0m;

        if (scale < 0)
        {
            decimal integer = value < 0 ? -digits : digits;

            for (; scale < 0; scale++)
                integer *= 10m;

            return integer;
        }

        // 1.5, not 1.50000000000000.
        for (var removed = 0; removed < precision - 1 && scale > 0 && digits % 10 == 0; removed++)
        {
            digits /= 10;
            scale--;
        }

        return new decimal((int)digits, (int)(digits >> 32), 0, value < 0, (byte)scale);
    }
}
