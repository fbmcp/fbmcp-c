// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;

namespace Fbmcp.Api.Core.Segments;

/// <summary>
/// Decides whether a text is a number. The whole text must match; anything left over keeps it text:
/// [sign] [currency] [sign] digits [decimals] [exponent] [currency or %].
/// The currency is $, €, £, ¥ or EUR, USD, GBP, CHF, JPY. Digits are plain (no leading zero) or in groups of exactly
/// three. With a decimal point the group separator is a comma; with a decimal comma it is a dot or a space, the same
/// one throughout, and a text shaped like an IPv4 address is not a number.
/// fbmcp-w and fbmcp-c each hold this file: change both, and the cases in both test projects.
/// </summary>
internal static class NumberReader
{
    private const int MaxLength = 64;

    public static bool TryRead(ReadOnlySpan<byte> s, bool decimalComma, out double value)
    {
        value = 0;
        int i = 0, n = s.Length;
        while (i < n && Space(s, i) is > 0 and var w) i += w;
        while (n > i && SpaceBefore(s, n) is > 0 and var w) n -= w;
        if (i >= n || n - i > MaxLength) return false;
        s = s[..n];

        Span<byte> digits = stackalloc byte[MaxLength + 1];
        int len = 0;
        bool negative = false, signed = false, plus = false;
        Sign(s, ref i, ref negative, ref signed, ref plus);
        bool currency = Currency(s, ref i);
        if (currency)
        {
            SkipSpaces(s, ref i);
            if (!signed) Sign(s, ref i, ref negative, ref signed, ref plus);
        }
        if (negative) digits[len++] = (byte)'-';

        byte point = decimalComma ? (byte)',' : (byte)'.';
        int start = i;
        int lead = Digits(s, ref i);
        if (lead > 1 && s[start] == '0') return false;
        s.Slice(start, lead).CopyTo(digits[len..]);
        len += lead;

        // Groups of three after a lead of one to three digits.
        int groups = 0, separator = 0;
        bool address = lead is >= 1 and <= 3 && Octet(s.Slice(start, lead), group: false);
        while (lead is >= 1 and <= 3 && s[start] != '0')
        {
            int kind = Separator(s, i, decimalComma, out int width);
            if (kind == 0 || (groups > 0 && kind != separator)) break;
            int j = i + width;
            if (Digits(s, ref j) != 3) break;
            ReadOnlySpan<byte> group = s.Slice(i + width, 3);
            address &= Octet(group, group: true);
            group.CopyTo(digits[len..]);
            len += 3;
            separator = kind;
            groups++;
            i = j;
        }
        if (plus && separator == ' ') return false; // a phone number

        bool fraction = false;
        if (i < s.Length && s[i] == point)
        {
            int j = i + 1;
            int count = Digits(s, ref j);
            if (count == 0) return false;
            digits[len++] = (byte)'.';
            s.Slice(i + 1, count).CopyTo(digits[len..]);
            len += count;
            fraction = true;
            i = j;
        }
        if (lead == 0 && !fraction) return false;

        // An exponent needs a sign or decimals: "12E4" is a code.
        bool exponent = false;
        if (groups == 0 && i < s.Length && s[i] is (byte)'e' or (byte)'E')
        {
            int j = i + 1;
            bool exponentSign = j < s.Length && s[j] is (byte)'+' or (byte)'-';
            if (exponentSign) j++;
            int from = j;
            // Anything else after the digits is left for the currency test below ("100EUR").
            if (Digits(s, ref j) > 0 && (exponentSign || fraction))
            {
                digits[len++] = (byte)'e';
                if (exponentSign) digits[len++] = s[from - 1];
                s[from..j].CopyTo(digits[len..]);
                len += j - from;
                exponent = true;
                i = j;
            }
        }

        bool unit = false;
        if (i < s.Length)
        {
            SkipSpaces(s, ref i);
            if (!currency && i < s.Length && s[i] == '%')
            {
                i++;
                unit = true;
            }
            else if (!currency)
            {
                unit = currency = Currency(s, ref i);
            }
            if (!unit) return false;
        }
        if (i != s.Length) return false;
        if (decimalComma && address && groups == 3 && separator == '.' && !fraction && !exponent && !currency) return false;

        if (!double.TryParse(digits[..len], NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value))
            return false;
        if (value == 0) value = 0;
        return true;
    }

    /// <summary>True when a byte may start a number: the cheap test before <see cref="TryRead"/>.</summary>
    public static bool MayStart(byte b) =>
        b is (>= (byte)'0' and <= (byte)'9') or (byte)'-' or (byte)'+' or (byte)'.' or (byte)',' or (byte)'$' or (byte)' ' or (byte)'\t'
            or (byte)'E' or (byte)'U' or (byte)'G' or (byte)'C' or (byte)'J' // currency codes
            or 0xC2 or 0xE2; // UTF-8 lead bytes of £, ¥, € and the no-break spaces

    private static int Digits(ReadOnlySpan<byte> s, ref int i)
    {
        int from = i;
        while (i < s.Length && s[i] is >= (byte)'0' and <= (byte)'9') i++;
        return i - from;
    }

    private static void Sign(ReadOnlySpan<byte> s, ref int i, ref bool negative, ref bool signed, ref bool plus)
    {
        if (i >= s.Length || s[i] is not ((byte)'-' or (byte)'+')) return;
        signed = true;
        negative = s[i] == '-';
        plus = !negative;
        i++;
    }

    private static bool Currency(ReadOnlySpan<byte> s, ref int i)
    {
        ReadOnlySpan<byte> rest = s[i..];
        int width =
            rest.StartsWith("$"u8) ? 1 :
            rest.StartsWith("£"u8) || rest.StartsWith("¥"u8) ? 2 :
            rest.StartsWith("€"u8) ? 3 :
            rest.StartsWith("EUR"u8) || rest.StartsWith("USD"u8) || rest.StartsWith("GBP"u8)
                || rest.StartsWith("CHF"u8) || rest.StartsWith("JPY"u8) ? 3 : 0;
        i += width;
        return width > 0;
    }

    /// <summary>The bytes of the space at <paramref name="i"/> (also a no-break or narrow no-break one), or 0.</summary>
    private static int Space(ReadOnlySpan<byte> s, int i)
    {
        if (i >= s.Length) return 0;
        if (s[i] is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)'\f' or (byte)'\v') return 1;
        if (s[i..].StartsWith("\u00a0"u8)) return 2;
        return s[i..].StartsWith("\u202f"u8) ? 3 : 0;
    }

    private static int SpaceBefore(ReadOnlySpan<byte> s, int end)
    {
        for (int width = 1; width <= 3 && width <= end; width++)
        {
            if (Space(s[..end], end - width) == width) return width;
        }
        return 0;
    }

    private static void SkipSpaces(ReadOnlySpan<byte> s, ref int i)
    {
        while (Space(s, i) is > 0 and var w) i += w;
    }

    /// <summary>The group separator at <paramref name="i"/>: '.', ',' or ' ' (any space), or 0.</summary>
    private static int Separator(ReadOnlySpan<byte> s, int i, bool decimalComma, out int width)
    {
        width = 1;
        if (i >= s.Length) return 0;
        if (!decimalComma) return s[i] == ',' ? ',' : 0;
        if (s[i] == '.') return '.';
        width = Space(s, i);
        return width > 0 && (s[i] == ' ' || width > 1) ? ' ' : 0;
    }

    /// <summary>Whether digits can be a part of an IPv4 address; a group of an amount such as "000" is not.</summary>
    private static bool Octet(ReadOnlySpan<byte> d, bool group)
    {
        int v = 0;
        foreach (byte b in d) v = v * 10 + (b - '0');
        return v <= 255 && !(group && v == 0);
    }
}
