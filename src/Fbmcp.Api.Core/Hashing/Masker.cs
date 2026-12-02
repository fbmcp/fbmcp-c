// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Fbmcp.Api.Core.Hashing;

/// <summary>
/// Masks the parts of a log line that change between occurrences of one log statement (docs/plan.md
/// 1.3, row_simhash version 1, step 1). The rules run in priority order (DateTime, Date, Time, Guid,
/// IPv4, IPv6, Hex, Number), then the text is lowercased. fbmcp-w implements the same rules; the
/// test vectors check both.
/// </summary>
internal static partial class Masker
{
    private const int StackBufferLimit = 1024;

    private const byte PrioLiteral = 0;
    private const byte PrioDateTime = 1;
    private const byte PrioDate = 2;
    private const byte PrioTime = 3;
    private const byte PrioGuid = 4;
    private const byte PrioIPv4 = 5;
    private const byte PrioIPv6 = 6;
    private const byte PrioHex = 7;
    private const byte PrioNumber = 8;

    /// <summary>Masks text in a single linear pass over the input span with exact parity to <see cref="MaskReference"/>.</summary>
    public static string Mask(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return "";
        }

        ReadOnlySpan<char> input = text.AsSpan();
        int maxOutLen = input.Length * 3 + 2;
        char[]? rented = null;
        Span<char> buffer = maxOutLen <= StackBufferLimit
            ? stackalloc char[StackBufferLimit]
            : (rented = ArrayPool<char>.Shared.Rent(maxOutLen));

        try
        {
            int written = MaskCore(input, buffer, out bool hasNonAscii);
            string result = new string(buffer[..written]);
            return hasNonAscii ? result.ToLowerInvariant() : result;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Appends masked text directly into <paramref name="sb"/> without allocating an intermediate string for ASCII inputs.</summary>
    public static void AppendMasked(ReadOnlySpan<char> input, StringBuilder sb)
    {
        if (input.Length == 0)
        {
            return;
        }

        int maxOutLen = input.Length * 3 + 2;
        char[]? rented = null;
        Span<char> buffer = maxOutLen <= StackBufferLimit
            ? stackalloc char[StackBufferLimit]
            : (rented = ArrayPool<char>.Shared.Rent(maxOutLen));

        try
        {
            int written = MaskCore(input, buffer, out bool hasNonAscii);
            if (!hasNonAscii)
            {
                sb.Append(buffer[..written]);
            }
            else
            {
                sb.Append(new string(buffer[..written]).ToLowerInvariant());
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    /// <summary>Original 8-regex sequential implementation kept as a reference oracle for unit tests.</summary>
    internal static string MaskReference(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return "";
        }

        string s = DateTime().Replace(text, "<ts>");
        s = Date().Replace(s, "<ts>");
        s = Time().Replace(s, "<ts>");
        s = Guid().Replace(s, "<guid>");
        s = IPv4().Replace(s, "<ip>");
        s = IPv6().Replace(s, "<ip>");
        s = Hex().Replace(s, "<hex>");
        s = Number().Replace(s, "<num>");
        return s.ToLowerInvariant();
    }

    private static int MaskCore(ReadOnlySpan<char> s, Span<char> dst, out bool hasNonAscii)
    {
        hasNonAscii = false;
        int len = s.Length;
        int i = 0;
        int o = 0;
        byte prevPrio = PrioLiteral;

        while (i < len)
        {
            char c = s[i];
            if (!IsHex(c))
            {
                if (c < 128)
                {
                    dst[o++] = (uint)(c - 'A') <= 25 ? (char)(c | 0x20) : c;
                }
                else
                {
                    hasNonAscii = true;
                    dst[o++] = c;
                }
                prevPrio = PrioLiteral;
                i++;
                continue;
            }

            if (IsDigit(c))
            {
                // 1. DateTime
                if (TryMatchDateTimeRaw(s, i, out int end))
                {
                    WritePlaceholder(dst, ref o, "<ts>");
                    prevPrio = PrioDateTime;
                    i = end;
                    continue;
                }

                // 2. Date
                if (TryMatchDateValid(s, i))
                {
                    WritePlaceholder(dst, ref o, "<ts>");
                    prevPrio = PrioDate;
                    i += 10;
                    continue;
                }

                // 3. Time
                if (TryMatchTime(s, i, out end))
                {
                    WritePlaceholder(dst, ref o, "<ts>");
                    prevPrio = PrioTime;
                    i = end;
                    continue;
                }

                // 4. Guid
                if (TryMatchGuid(s, i))
                {
                    WritePlaceholder(dst, ref o, "<guid>");
                    prevPrio = PrioGuid;
                    i += 36;
                    continue;
                }

                // 5. IPv4
                if (TryMatchIPv4(s, i, prevPrio, out end))
                {
                    WritePlaceholder(dst, ref o, "<ip>");
                    prevPrio = PrioIPv4;
                    i = end;
                    continue;
                }

                // 6. IPv6
                if (TryMatchIPv6(s, i, prevPrio, out end))
                {
                    WritePlaceholder(dst, ref o, "<ip>");
                    prevPrio = PrioIPv6;
                    i = end;
                    continue;
                }

                // 7. Hex (0x... or 8+ hex chars)
                if (TryMatchHex(s, i, prevPrio, out end))
                {
                    WritePlaceholder(dst, ref o, "<hex>");
                    prevPrio = PrioHex;
                    i = end;
                    continue;
                }

                // 8. Number
                TryMatchNumber(s, i, out end);
                WritePlaceholder(dst, ref o, "<num>");
                prevPrio = PrioNumber;
                i = end;
                continue;
            }
            else
            {
                // Hex letter [A-Fa-f]: only Guid (4), IPv6 (6), or Hex branch 2 (7) can start here.
                if (TryMatchGuid(s, i))
                {
                    WritePlaceholder(dst, ref o, "<guid>");
                    prevPrio = PrioGuid;
                    i += 36;
                    continue;
                }

                if (TryMatchIPv6(s, i, prevPrio, out int end))
                {
                    WritePlaceholder(dst, ref o, "<ip>");
                    prevPrio = PrioIPv6;
                    i = end;
                    continue;
                }

                if (TryMatchHexBare(s, i, prevPrio, out end))
                {
                    WritePlaceholder(dst, ref o, "<hex>");
                    prevPrio = PrioHex;
                    i = end;
                    continue;
                }

                dst[o++] = (char)(c | 0x20);
                prevPrio = PrioLiteral;
                i++;
            }
        }

        return o;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WritePlaceholder(Span<char> dst, ref int o, ReadOnlySpan<char> token)
    {
        token.CopyTo(dst[o..]);
        o += token.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsDigit(char c) => (uint)(c - '0') <= 9;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsHexLetter(char c) => (uint)((c | 0x20) - 'a') <= 5;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsHex(char c) => (uint)(c - '0') <= 9 || (uint)((c | 0x20) - 'a') <= 5;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAlphaNum(char c) => (uint)(c - '0') <= 9 || (uint)((c | 0x20) - 'a') <= 25;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsIPv4Boundary(char c) => IsDigit(c) || c == '.';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsIPv6Boundary(char c) => IsHex(c) || c == ':';

    /// <summary>Pass 1: [0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(?:[.,][0-9]+)?(?:Z|[+-][0-9]{2}:?[0-9]{2})?</summary>
    private static bool TryMatchDateTimeRaw(ReadOnlySpan<char> s, int i, out int end)
    {
        int len = s.Length;
        if (i + 19 > len)
        {
            end = i;
            return false;
        }
        if (s[i + 4] != '-' || s[i + 7] != '-' || (s[i + 10] != 'T' && s[i + 10] != ' ')
            || s[i + 13] != ':' || s[i + 16] != ':')
        {
            end = i;
            return false;
        }
        if (!IsDigit(s[i]) || !IsDigit(s[i + 1]) || !IsDigit(s[i + 2]) || !IsDigit(s[i + 3])
            || !IsDigit(s[i + 5]) || !IsDigit(s[i + 6])
            || !IsDigit(s[i + 8]) || !IsDigit(s[i + 9])
            || !IsDigit(s[i + 11]) || !IsDigit(s[i + 12])
            || !IsDigit(s[i + 14]) || !IsDigit(s[i + 15])
            || !IsDigit(s[i + 17]) || !IsDigit(s[i + 18]))
        {
            end = i;
            return false;
        }

        int p = i + 19;
        if (p + 1 < len && (s[p] == '.' || s[p] == ',') && IsDigit(s[p + 1]))
        {
            p += 2;
            while (p < len && IsDigit(s[p]))
            {
                p++;
            }
        }

        if (p < len)
        {
            char tz = s[p];
            if (tz == 'Z')
            {
                p++;
            }
            else if ((tz == '+' || tz == '-') && p + 4 < len && IsDigit(s[p + 1]) && IsDigit(s[p + 2]))
            {
                if (s[p + 3] == ':')
                {
                    if (p + 5 < len && IsDigit(s[p + 4]) && IsDigit(s[p + 5]))
                    {
                        p += 6;
                    }
                }
                else if (IsDigit(s[p + 3]) && IsDigit(s[p + 4]))
                {
                    p += 5;
                }
            }
        }

        end = p;
        return true;
    }

    /// <summary>Pass 2: [0-9]{4}[-/][0-9]{2}[-/][0-9]{2}, verifying no Pass 1 DateTime overlaps its tail.</summary>
    private static bool TryMatchDateValid(ReadOnlySpan<char> s, int i)
    {
        int len = s.Length;
        if (i + 10 > len)
        {
            return false;
        }
        char sep1 = s[i + 4];
        char sep2 = s[i + 7];
        if ((sep1 != '-' && sep1 != '/') || (sep2 != '-' && sep2 != '/'))
        {
            return false;
        }
        if (!IsDigit(s[i]) || !IsDigit(s[i + 1]) || !IsDigit(s[i + 2]) || !IsDigit(s[i + 3])
            || !IsDigit(s[i + 5]) || !IsDigit(s[i + 6])
            || !IsDigit(s[i + 8]) || !IsDigit(s[i + 9]))
        {
            return false;
        }

        // A Pass 1 DateTime can only start inside [i+1..i+9] at i+8 or i+9 (if digits continue at i+10).
        if (i + 10 < len && IsDigit(s[i + 10]))
        {
            if (TryMatchDateTimeRaw(s, i + 8, out _) || TryMatchDateTimeRaw(s, i + 9, out _))
            {
                return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool StartsDateOrDateTime(ReadOnlySpan<char> s, int i) =>
        TryMatchDateTimeRaw(s, i, out _) || TryMatchDateValid(s, i);

    /// <summary>Pass 3: [0-9]{1,2}:[0-9]{2}:[0-9]{2}(?:[.,][0-9]+)?</summary>
    private static bool TryMatchTime(ReadOnlySpan<char> s, int i, out int end)
    {
        int len = s.Length;
        int colon1;
        if (i + 7 < len && IsDigit(s[i + 1]) && s[i + 2] == ':')
        {
            colon1 = i + 2;
        }
        else if (i + 6 < len && s[i + 1] == ':')
        {
            colon1 = i + 1;
        }
        else
        {
            end = i;
            return false;
        }

        if (!IsDigit(s[i])
            || !IsDigit(s[colon1 + 1]) || !IsDigit(s[colon1 + 2])
            || s[colon1 + 3] != ':'
            || !IsDigit(s[colon1 + 4]) || !IsDigit(s[colon1 + 5]))
        {
            end = i;
            return false;
        }

        int secStart = colon1 + 4;
        int p = colon1 + 6;

        // Pass 1/2 Date/DateTime could consume the seconds digits if digits continue past p.
        if (p < len && IsDigit(s[p]))
        {
            if (StartsDateOrDateTime(s, secStart) || StartsDateOrDateTime(s, secStart + 1))
            {
                end = i;
                return false;
            }
        }

        if (p + 1 < len && (s[p] == '.' || s[p] == ',') && IsDigit(s[p + 1]))
        {
            int fracStart = p + 1;
            int fEnd = fracStart + 1;
            while (fEnd < len && IsDigit(s[fEnd]))
            {
                fEnd++;
            }

            // Pass 1/2 Date/DateTime could start at the last 4 fractional digits if followed by '-' or '/'.
            if (fEnd < len && (s[fEnd] == '-' || s[fEnd] == '/') && fEnd - fracStart >= 4
                && StartsDateOrDateTime(s, fEnd - 4))
            {
                fEnd -= 4;
            }

            if (fEnd > fracStart)
            {
                p = fEnd;
            }
        }

        end = p;
        return true;
    }

    /// <summary>Pass 4: [0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}</summary>
    private static bool TryMatchGuid(ReadOnlySpan<char> s, int i)
    {
        int len = s.Length;
        if (i + 36 > len)
        {
            return false;
        }
        if (s[i + 8] != '-' || s[i + 13] != '-' || s[i + 18] != '-' || s[i + 23] != '-')
        {
            return false;
        }

        for (int k = 0; k < 8; k++) if (!IsHex(s[i + k])) return false;
        for (int k = 9; k < 13; k++) if (!IsHex(s[i + k])) return false;
        for (int k = 14; k < 18; k++) if (!IsHex(s[i + k])) return false;
        for (int k = 19; k < 23; k++) if (!IsHex(s[i + k])) return false;
        for (int k = 24; k < 36; k++) if (!IsHex(s[i + k])) return false;

        // Check if Pass 1/2/3 starts at the very end of the 12-hex tail.
        if (i + 36 < len)
        {
            char after = s[i + 36];
            if (after == ':')
            {
                if ((IsDigit(s[i + 34]) && TryMatchTime(s, i + 34, out _))
                    || (IsDigit(s[i + 35]) && TryMatchTime(s, i + 35, out _)))
                {
                    return false;
                }
            }
            else if (after == '-' || after == '/')
            {
                if (StartsDateOrDateTime(s, i + 32))
                {
                    return false;
                }
            }
            else if (IsDigit(after))
            {
                if ((IsDigit(s[i + 33]) && StartsDateOrDateTime(s, i + 33))
                    || (IsDigit(s[i + 34]) && StartsDateOrDateTime(s, i + 34))
                    || (IsDigit(s[i + 35]) && StartsDateOrDateTime(s, i + 35)))
                {
                    return false;
                }
                if (IsDigit(s[i + 35]) && i + 37 < len && s[i + 37] == ':' && TryMatchTime(s, i + 35, out _))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Pass 5: (?&lt;![0-9.])(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?![0-9.])</summary>
    private static bool TryMatchIPv4(ReadOnlySpan<char> s, int i, byte prevPrio, out int end)
    {
        int len = s.Length;
        if (i > 0 && !(prevPrio > 0 && prevPrio < PrioIPv4) && IsIPv4Boundary(s[i - 1]))
        {
            end = i;
            return false;
        }

        int p = i;
        for (int oct = 0; oct < 3; oct++)
        {
            int dStart = p;
            while (p < len && IsDigit(s[p]) && p - dStart < 3)
            {
                p++;
            }
            if (p == dStart || p >= len || s[p] != '.')
            {
                end = i;
                return false;
            }
            p++; // skip '.'
        }

        if (p >= len || !IsDigit(s[p]))
        {
            end = i;
            return false;
        }

        int oct4Start = p;
        int oct4FullEnd = p + 1;
        while (oct4FullEnd < len && IsDigit(s[oct4FullEnd]))
        {
            oct4FullEnd++;
        }

        // Fast path: 1..3 digits and next char cannot trigger any lookahead failure or Pass 1..4 cut.
        if (oct4FullEnd - oct4Start <= 3
            && (oct4FullEnd == len || (!IsIPv4Boundary(s[oct4FullEnd]) && s[oct4FullEnd] != ':' && !IsHexLetter(s[oct4FullEnd]))))
        {
            end = oct4FullEnd;
            return true;
        }

        // Slow path: check if a Pass 1..4 match starts inside [oct4Start, oct4Start + 3].
        int cut = FindPass1To4CutInDigitRun(s, oct4Start, oct4FullEnd);
        if (cut >= 0)
        {
            if (cut > oct4Start && cut - oct4Start <= 3)
            {
                end = cut;
                return true;
            }
            end = i;
            return false;
        }

        if (oct4FullEnd - oct4Start <= 3 && (oct4FullEnd == len || !IsIPv4Boundary(s[oct4FullEnd])))
        {
            end = oct4FullEnd;
            return true;
        }

        end = i;
        return false;
    }

    /// <summary>Pass 6: (?&lt;![0-9A-Fa-f:])(?:[0-9A-Fa-f]{1,4}:){2,7}[0-9A-Fa-f]{1,4}(?![0-9A-Fa-f:])</summary>
    private static bool TryMatchIPv6(ReadOnlySpan<char> s, int i, byte prevPrio, out int end)
    {
        int len = s.Length;
        if (i > 0 && !(prevPrio > 0 && prevPrio < PrioIPv6) && IsIPv6Boundary(s[i - 1]))
        {
            end = i;
            return false;
        }

        // Fast reject: must start with 1..4 hex chars followed by ':' (unless Pass 1..5 truncates group 0, which still fails since < 3 groups).
        int probe = i;
        int probeLimit = Math.Min(i + 4, len);
        while (probe < probeLimit && IsHex(s[probe]))
        {
            probe++;
        }
        if (probe == i || probe >= len || s[probe] != ':')
        {
            end = i;
            return false;
        }

        int p = i;
        for (int g = 0; g < 8; g++)
        {
            int gStart = p;
            while (p < len && IsHex(s[p]))
            {
                p++;
            }
            int gFullEnd = p;
            if (gFullEnd == gStart)
            {
                end = i;
                return false;
            }

            // Check if a Pass 1..5 match starts inside [gStart, gFullEnd).
            int cut = FindPass1To5CutInHexRun(s, gStart, gFullEnd, allowIPv4AtStart: g > 0);
            if (cut >= 0)
            {
                if (g >= 2 && cut > gStart && cut - gStart <= 4)
                {
                    end = cut;
                    return true;
                }
                end = i;
                return false;
            }

            if (gFullEnd - gStart > 4)
            {
                end = i;
                return false;
            }

            if (gFullEnd < len && s[gFullEnd] == ':')
            {
                if (g == 7)
                {
                    end = i;
                    return false;
                }
                if (gFullEnd + 1 < len && IsHex(s[gFullEnd + 1]))
                {
                    p = gFullEnd + 1;
                    continue;
                }
                end = i;
                return false;
            }

            if (g >= 2)
            {
                end = gFullEnd;
                return true;
            }

            end = i;
            return false;
        }

        end = i;
        return false;
    }

    /// <summary>Pass 7: 0[xX][0-9A-Fa-f]+|(?&lt;![0-9A-Za-z])[0-9A-Fa-f]{8,}(?![0-9A-Za-z])</summary>
    private static bool TryMatchHex(ReadOnlySpan<char> s, int i, byte prevPrio, out int end)
    {
        if (TryMatchHex0x(s, i, out end))
        {
            return true;
        }
        return TryMatchHexBare(s, i, prevPrio, out end);
    }

    /// <summary>Pass 7 branch 1: 0[xX][0-9A-Fa-f]+</summary>
    private static bool TryMatchHex0x(ReadOnlySpan<char> s, int i, out int end)
    {
        int len = s.Length;
        if (i + 2 >= len || s[i] != '0' || (s[i + 1] != 'x' && s[i + 1] != 'X') || !IsHex(s[i + 2]))
        {
            end = i;
            return false;
        }

        int hStart = i + 2;
        int hEnd = hStart + 1;
        while (hEnd < len && IsHex(s[hEnd]))
        {
            hEnd++;
        }

        int cut = FindPass1To6CutInHexRun(s, hStart, hEnd, allowIPv4AtStart: true, allowIPv6AtStart: true);
        if (cut >= 0)
        {
            if (cut > hStart)
            {
                end = cut;
                return true;
            }
            end = i;
            return false;
        }

        end = hEnd;
        return true;
    }

    /// <summary>Pass 7 branch 2: (?&lt;![0-9A-Za-z])[0-9A-Fa-f]{8,}(?![0-9A-Za-z])</summary>
    private static bool TryMatchHexBare(ReadOnlySpan<char> s, int i, byte prevPrio, out int end)
    {
        int len = s.Length;
        if (i > 0 && !(prevPrio > 0 && prevPrio < PrioHex) && IsAlphaNum(s[i - 1]))
        {
            end = i;
            return false;
        }

        int hEnd = i;
        while (hEnd < len && IsHex(s[hEnd]))
        {
            hEnd++;
        }
        if (hEnd - i < 8)
        {
            end = i;
            return false;
        }

        // IPv6 cannot start inside [i+1, hEnd) because s[j-1] is hex, and IPv6 at i was already tested.
        int cut = FindPass1To5CutInHexRun(s, i, hEnd, allowIPv4AtStart: false);
        if (cut >= 0)
        {
            if (cut - i >= 8)
            {
                end = cut;
                return true;
            }
            end = i;
            return false;
        }

        if (hEnd < len && IsAlphaNum(s[hEnd]))
        {
            end = i;
            return false;
        }

        end = hEnd;
        return true;
    }

    /// <summary>Pass 8: [0-9]+(?:\.[0-9]+)?</summary>
    private static void TryMatchNumber(ReadOnlySpan<char> s, int i, out int end)
    {
        int len = s.Length;
        int dEnd = i + 1;
        while (dEnd < len && IsDigit(s[dEnd]))
        {
            dEnd++;
        }

        // Check if Pass 1..7 starts strictly inside (i, dEnd).
        if (dEnd < len)
        {
            int intCut = FindPass1To7CutInsideDigitRun(s, i, dEnd, allowAtStart: false);
            if (intCut > i)
            {
                end = intCut;
                return;
            }
        }

        // Check optional fractional part: (?:\.[0-9]+)?
        if (dEnd + 1 < len && s[dEnd] == '.' && IsDigit(s[dEnd + 1]))
        {
            int fStart = dEnd + 1;
            int fEnd = fStart + 1;
            while (fEnd < len && IsDigit(s[fEnd]))
            {
                fEnd++;
            }

            // Fast path: < 8 fractional digits and trailing char cannot start Date/Time/Guid/IPv6/Hex.
            if (fEnd - fStart < 8 && (fEnd == len || !CanTriggerAfterFraction(s[fEnd])))
            {
                end = fEnd;
                return;
            }

            // Check if Pass 1..7 (except IPv4, which fails lookbehind '.') starts right at fStart.
            if (StartsHigherThanNumberAfterDot(s, fStart))
            {
                end = dEnd;
                return;
            }

            // Check if Pass 1..7 starts strictly inside (fStart, fEnd).
            int fracCut = FindPass1To7CutInsideDigitRun(s, fStart, fEnd, allowAtStart: false);
            if (fracCut > fStart)
            {
                end = fracCut;
                return;
            }

            end = fEnd;
            return;
        }

        end = dEnd;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanTriggerAfterFraction(char c) =>
        c == '-' || c == '/' || c == ':' || c == 'x' || c == 'X' || IsHexLetter(c);

    /// <summary>Checks whether any Pass 1..7 (excluding IPv4, blocked by preceding '.') starts at fStart.</summary>
    private static bool StartsHigherThanNumberAfterDot(ReadOnlySpan<char> s, int fStart)
    {
        if (StartsDateOrDateTime(s, fStart)) return true;
        if (TryMatchTime(s, fStart, out _)) return true;
        if (TryMatchGuid(s, fStart)) return true;
        // '.' is not in [0-9A-Fa-f:], so IPv6 lookbehind succeeds at fStart.
        if (TryMatchIPv6(s, fStart, PrioLiteral, out _)) return true;
        // '.' is not in [0-9A-Za-z], so Hex2 lookbehind succeeds at fStart.
        if (TryMatchHex(s, fStart, PrioLiteral, out _)) return true;
        return false;
    }

    /// <summary>
    /// Finds the highest-priority Pass 1..4 match starting in [start, end) of a digit run, or -1 if none.
    /// Used by IPv4 octet 4.
    /// </summary>
    private static int FindPass1To4CutInDigitRun(ReadOnlySpan<char> s, int start, int end)
    {
        int len = s.Length;
        if (end >= len)
        {
            return -1;
        }

        char after = s[end];
        if (after == '-' || after == '/')
        {
            if (end - 4 >= start && StartsDateOrDateTime(s, end - 4))
            {
                return end - 4;
            }
            if (after == '-' && end - 8 >= start && TryMatchGuid(s, end - 8))
            {
                return end - 8;
            }
        }
        else if (after == ':')
        {
            if (end - 2 >= start && TryMatchTime(s, end - 2, out _))
            {
                return end - 2;
            }
            if (end - 1 >= start && TryMatchTime(s, end - 1, out _))
            {
                return end - 1;
            }
        }
        else if (IsHexLetter(after))
        {
            // Guid can span digits into up to 7 hex letters before '-'.
            int hEnd = end + 1;
            int limit = Math.Min(end + 8, len);
            while (hEnd < limit && IsHex(s[hEnd]))
            {
                hEnd++;
            }
            if (hEnd < len && s[hEnd] == '-' && hEnd - 8 >= start && hEnd - 8 < end && TryMatchGuid(s, hEnd - 8))
            {
                return hEnd - 8;
            }
        }

        return -1;
    }

    /// <summary>
    /// Finds a Pass 1..5 match starting in [start, end) of a hex run, or -1 if none.
    /// </summary>
    private static int FindPass1To5CutInHexRun(ReadOnlySpan<char> s, int start, int end, bool allowIPv4AtStart)
    {
        int len = s.Length;
        if (end >= len)
        {
            return -1;
        }

        char after = s[end];
        if (after == '-' || after == '/')
        {
            if (end - 4 >= start && StartsDateOrDateTime(s, end - 4))
            {
                return end - 4;
            }
            if (after == '-' && end - 8 >= start && TryMatchGuid(s, end - 8))
            {
                return end - 8;
            }
        }
        else if (after == ':')
        {
            if (end - 2 >= start && IsDigit(s[end - 2]) && IsDigit(s[end - 1]) && TryMatchTime(s, end - 2, out _))
            {
                return end - 2;
            }
            if (end - 1 >= start && IsDigit(s[end - 1]) && TryMatchTime(s, end - 1, out _))
            {
                return end - 1;
            }
        }
        else if (after == '.')
        {
            // Walk back trailing decimal digits inside [start, end).
            int dStart = end;
            while (dStart > start && IsDigit(s[dStart - 1]))
            {
                dStart--;
            }
            int dCount = end - dStart;
            if (dCount is >= 1 and <= 3 && (dStart > start || allowIPv4AtStart))
            {
                // Either dStart > start (preceded by hex letter) or allowIPv4AtStart (preceded by ':' or 'x'); neither is [0-9.].
                if (TryMatchIPv4(s, dStart, PrioLiteral, out _))
                {
                    return dStart;
                }
            }
        }

        return -1;
    }

    /// <summary>
    /// Finds a Pass 1..6 match starting in [start, end) of a hex run (used by Hex 0x branch).
    /// </summary>
    private static int FindPass1To6CutInHexRun(ReadOnlySpan<char> s, int start, int end, bool allowIPv4AtStart, bool allowIPv6AtStart)
    {
        int cut = FindPass1To5CutInHexRun(s, start, end, allowIPv4AtStart);
        if (cut >= 0)
        {
            return cut;
        }

        if (allowIPv6AtStart && end < s.Length && s[end] == ':' && end - start <= 4)
        {
            if (TryMatchIPv6(s, start, PrioLiteral, out _))
            {
                return start;
            }
        }

        return -1;
    }

    /// <summary>
    /// Finds a Pass 1..7 match starting inside [minPos, end) of a digit run (used by Number).
    /// Since every position > start is preceded by a digit, only lookbehind-free passes can match:
    /// Date/DateTime (1/2), Time (3), Guid (4), and Hex 0x (7a).
    /// </summary>
    private static int FindPass1To7CutInsideDigitRun(ReadOnlySpan<char> s, int start, int end, bool allowAtStart)
    {
        int len = s.Length;
        if (end >= len)
        {
            return -1;
        }

        int minPos = allowAtStart ? start : start + 1;
        char after = s[end];

        if (after == '-' || after == '/')
        {
            if (end - 4 >= minPos && StartsDateOrDateTime(s, end - 4))
            {
                return end - 4;
            }
            if (after == '-' && end - 8 >= minPos && TryMatchGuid(s, end - 8))
            {
                return end - 8;
            }
        }
        else if (after == ':')
        {
            if (end - 2 >= minPos && TryMatchTime(s, end - 2, out _))
            {
                return end - 2;
            }
            if (end - 1 >= minPos && TryMatchTime(s, end - 1, out _))
            {
                return end - 1;
            }
        }
        else if (after == 'x' || after == 'X')
        {
            if (end - 1 >= minPos && s[end - 1] == '0' && TryMatchHex0x(s, end - 1, out _))
            {
                return end - 1;
            }
        }
        else if (IsHexLetter(after))
        {
            int hEnd = end + 1;
            int limit = Math.Min(end + 8, len);
            while (hEnd < limit && IsHex(s[hEnd]))
            {
                hEnd++;
            }
            if (hEnd < len && s[hEnd] == '-' && hEnd - 8 >= minPos && hEnd - 8 < end && TryMatchGuid(s, hEnd - 8))
            {
                return hEnd - 8;
            }
        }

        return -1;
    }

    /// <summary>The tokens of masked text: placeholders, and runs of letters and digits.</summary>
    public static IEnumerable<string> Tokens(string masked)
    {
        foreach (Match m in Token().Matches(masked))
        {
            yield return m.Value;
        }
    }

    [GeneratedRegex(@"[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(?:[.,][0-9]+)?(?:Z|[+-][0-9]{2}:?[0-9]{2})?", RegexOptions.CultureInvariant)]
    private static partial Regex DateTime();

    [GeneratedRegex(@"[0-9]{4}[-/][0-9]{2}[-/][0-9]{2}", RegexOptions.CultureInvariant)]
    private static partial Regex Date();

    [GeneratedRegex(@"[0-9]{1,2}:[0-9]{2}:[0-9]{2}(?:[.,][0-9]+)?", RegexOptions.CultureInvariant)]
    private static partial Regex Time();

    [GeneratedRegex(@"[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}", RegexOptions.CultureInvariant)]
    private static partial Regex Guid();

    [GeneratedRegex(@"(?<![0-9.])(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?![0-9.])", RegexOptions.CultureInvariant)]
    private static partial Regex IPv4();

    [GeneratedRegex(@"(?<![0-9A-Fa-f:])(?:[0-9A-Fa-f]{1,4}:){2,7}[0-9A-Fa-f]{1,4}(?![0-9A-Fa-f:])", RegexOptions.CultureInvariant)]
    private static partial Regex IPv6();

    [GeneratedRegex(@"0[xX][0-9A-Fa-f]+|(?<![0-9A-Za-z])[0-9A-Fa-f]{8,}(?![0-9A-Za-z])", RegexOptions.CultureInvariant)]
    private static partial Regex Hex();

    [GeneratedRegex(@"[0-9]+(?:\.[0-9]+)?", RegexOptions.CultureInvariant)]
    private static partial Regex Number();

    [GeneratedRegex(@"<(?:ts|guid|ip|hex|num)>|[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Token();
}
