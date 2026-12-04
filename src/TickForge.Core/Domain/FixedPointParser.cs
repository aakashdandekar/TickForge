using System.Globalization;
using System.Runtime.CompilerServices;

namespace TickForge.Core.Domain;

/// <summary>
/// Zero-allocation UTF-8 fixed-point decimal parser and formatter with strict overflow checks.
/// </summary>
public static class FixedPointParser
{
    private static readonly long[] Pow10 =
    [
        1L, 10L, 100L, 1_000L, 10_000L, 100_000L,
        1_000_000L, 10_000_000L, 100_000_000L, 1_000_000_000L
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryParseFixed(ReadOnlySpan<byte> utf8, int decimals, out long value)
    {
        value = 0;
        if (utf8.IsEmpty || (uint)decimals >= (uint)Pow10.Length)
            return false;

        int i = 0;
        bool negative = false;
        if (utf8[0] == (byte)'-')
        {
            negative = true;
            i = 1;
        }
        else if (utf8[0] == (byte)'+')
        {
            i = 1;
        }

        if (i >= utf8.Length)
            return false;

        long intPart = 0;
        long fracPart = 0;
        int intDigits = 0;
        int fracDigits = 0;
        bool seenDot = false;
        bool seenDigit = false;
        int maxIntDigits = 18 - decimals;

        for (; i < utf8.Length; i++)
        {
            byte ch = utf8[i];
            if (ch == (byte)'.')
            {
                if (seenDot) return false;
                seenDot = true;
                continue;
            }

            uint digit = (uint)(ch - (byte)'0');
            if (digit > 9)
                return false;

            seenDigit = true;
            if (!seenDot)
            {
                if (intPart > 0 || digit > 0)
                {
                    intDigits++;
                    if (intDigits > maxIntDigits)
                        return false;
                }
                intPart = intPart * 10 + digit;
            }
            else if (fracDigits < decimals)
            {
                fracPart = fracPart * 10 + digit;
                fracDigits++;
            }
        }

        if (!seenDigit)
            return false;

        if (fracDigits < decimals)
            fracPart *= Pow10[decimals - fracDigits];

        long scale = Pow10[decimals];
        if (intPart > (long.MaxValue - fracPart) / scale)
            return false;

        long result = intPart * scale + fracPart;
        value = negative ? -result : result;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryParsePriceTicks(ReadOnlySpan<byte> utf8, SymbolInfo symbol, out long ticks)
    {
        if (!TryParseFixed(utf8, symbol.PriceDecimals, out long scaled))
        {
            ticks = 0;
            return false;
        }
        ticks = symbol.PriceScaleUnit == 1 ? scaled : scaled / symbol.PriceScaleUnit;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryParseSizeLots(ReadOnlySpan<byte> utf8, SymbolInfo symbol, out long lots)
    {
        if (!TryParseFixed(utf8, symbol.SizeDecimals, out long scaled))
        {
            lots = 0;
            return false;
        }
        lots = symbol.SizeScaleUnit == 1 ? scaled : scaled / symbol.SizeScaleUnit;
        return true;
    }

    public static string FormatPrice(long priceTicks, SymbolInfo symbol) =>
        FormatScaled(priceTicks, symbol.PriceScaleUnit, symbol.PriceDecimals, priceTicks * symbol.TickSize);

    public static string FormatSize(long sizeLots, SymbolInfo symbol) =>
        FormatScaled(sizeLots, symbol.SizeScaleUnit, symbol.SizeDecimals, sizeLots * symbol.LotStep);

    private static string FormatScaled(long units, long scaleUnit, int decimals, double fallback)
    {
        Int128 scaled = (Int128)units * scaleUnit;
        if (scaled >= long.MinValue && scaled <= long.MaxValue)
        {
            Span<char> buf = stackalloc char[40];
            if (TryFormatFixed((long)scaled, decimals, buf, out int len))
                return new string(buf[..len]);
        }
        return fallback.ToString($"F{decimals}", CultureInfo.InvariantCulture);
    }

    public static bool TryFormatFixed(long scaledValue, int decimals, Span<char> dest, out int charsWritten)
    {
        charsWritten = 0;
        if ((uint)decimals >= (uint)Pow10.Length)
            return false;

        bool neg = scaledValue < 0;
        ulong abs = neg ? unchecked((ulong)(-(scaledValue + 1)) + 1UL) : (ulong)scaledValue;
        ulong scale = (ulong)Pow10[decimals];
        ulong whole = abs / scale;
        ulong frac = abs % scale;

        int pos = 0;
        if (neg)
        {
            if (dest.Length == 0) return false;
            dest[pos++] = '-';
        }

        if (!whole.TryFormat(dest[pos..], out int wLen, provider: CultureInfo.InvariantCulture))
            return false;
        pos += wLen;

        if (decimals > 0)
        {
            if (pos + 1 + decimals > dest.Length) return false;
            dest[pos++] = '.';
            for (int d = decimals - 1; d >= 0; d--)
            {
                dest[pos + d] = (char)('0' + (int)(frac % 10));
                frac /= 10;
            }
            pos += decimals;
        }

        charsWritten = pos;
        return true;
    }
}
