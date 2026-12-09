// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.Core.Segments;

/// <summary>
/// The segment format (docs/segment-format.md). A segment holds up to <see cref="MaxRows"/> rows of one run and one
/// source, all of one UTC day, as compressed columns. Its metadata (counts, time range, value sets, per-minute
/// rollups) travels uncompressed, so fbmcp-c stores a segment without decompressing it.
/// </summary>
internal static class SegmentFormat
{
    public const int MaxRows = 1000;

    /// <summary>Row ids are seg_id × 1024 + position, so a segment never holds more than 1024 rows.</summary>
    public const int IdShift = 10;

    /// <summary>A value set larger than this is not kept: the attribute is "open" and never skips a segment.</summary>
    public const int MaxValueSet = 32;

    /// <summary>Maximum distinct strings kept in a dictionary-encoded FC2 column.</summary>
    public const int MaxDictEntries = 512;

    public static ReadOnlySpan<byte> Magic => "FBS1"u8;

    public static ReadOnlySpan<byte> Fc2Magic => "FC2\0"u8;

    public const string MediaType = "application/vnd.fbmcp.segments";

    public const byte TagNull = 0;
    public const byte TagSlice = 1;
    public const byte TagString = 2;
    public const byte TagJson = 3;

    public const byte ColStandard = 0;
    public const byte ColDictString = 1;
    public const byte ColFloat64 = 2;
    public const byte ColFloat64WithText = 3;

    public const long NsPerMinute = 60_000_000_000L;
    public const long NsPerDay = 86_400_000_000_000L;

    public static long MinuteOf(long ns) => FloorDiv(ns, NsPerMinute);

    public static long DayOf(long ns) => FloorDiv(ns, NsPerDay);

    public static long FloorDiv(long a, long b) => a / b - (a % b != 0 && (a < 0) != (b < 0) ? 1 : 0);

    public static DateOnly DateOf(long dayNumber) => DateOnly.FromDayNumber((int)(dayNumber + DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber));

    /// <summary>
    /// Parses numeric attributes: optional whitespace, sign (+/-), currency ($/£/€/¥),
    /// strict thousands separators (1,234.56), decimals, exponent, or trailing %.
    /// </summary>
    public static bool TryNumber(ReadOnlySpan<byte> s, out double value)
    {
        value = 0;
        int i = 0, n = s.Length;
        while (i < n && IsSpace(s[i])) i++;
        while (n > i && IsSpace(s[n - 1])) n--;
        if (i >= n) return false;

        bool neg = false, seenSign = false, seenCurrency = false, seenPercent = false;
        if (s[i] is (byte)'-' or (byte)'+')
        {
            seenSign = true;
            neg = s[i] == (byte)'-';
            i++;
        }
        if (TrySkipCurrency(s, ref i))
        {
            seenCurrency = true;
            if (!seenSign && i < n && s[i] is (byte)'-' or (byte)'+')
            {
                seenSign = true;
                neg = s[i] == (byte)'-';
                i++;
            }
            while (i < n && s[i] == (byte)' ') i++;
        }
        if (!seenCurrency && n > i && s[n - 1] == (byte)'%')
        {
            seenPercent = true;
            n--;
        }
        if (i >= n) return false;

        ReadOnlySpan<byte> core = s[i..n];
        if (core.Contains((byte)','))
        {
            int p = 0;
            int lead = 0;
            while (p < core.Length && core[p] is >= (byte)'0' and <= (byte)'9') { p++; lead++; }
            if (lead is < 1 or > 3 || p >= core.Length || core[p] != (byte)',') return false;
            int groups = 0;
            while (p < core.Length && core[p] == (byte)',')
            {
                p++;
                for (int d = 0; d < 3; d++)
                {
                    if (p >= core.Length || core[p] is < (byte)'0' or > (byte)'9') return false;
                    p++;
                }
                groups++;
            }
            if (groups == 0) return false;
            if (p < core.Length)
            {
                if (core[p] != (byte)'.') return false;
                p++;
                int frac = 0;
                while (p < core.Length && core[p] is >= (byte)'0' and <= (byte)'9') { p++; frac++; }
                if (frac == 0) return false;
            }
            if (p != core.Length || core.Length > 64) return false;

            Span<byte> buf = stackalloc byte[65];
            int w = 0;
            if (neg) buf[w++] = (byte)'-';
            for (int k = 0; k < core.Length; k++)
            {
                if (core[k] != (byte)',') buf[w++] = core[k];
            }
            if (!double.TryParse(buf[..w], NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value))
                return false;
            if (value == 0) value = 0;
            return true;
        }

        int q = 0;
        int digitsBefore = 0;
        while (q < core.Length && core[q] is >= (byte)'0' and <= (byte)'9') { q++; digitsBefore++; }
        int digitsAfter = 0;
        if (q < core.Length && core[q] == (byte)'.')
        {
            q++;
            while (q < core.Length && core[q] is >= (byte)'0' and <= (byte)'9') { q++; digitsAfter++; }
            if (digitsBefore == 0 && digitsAfter == 0) return false;
            if (digitsBefore > 0 && digitsAfter == 0) return false;
        }
        else if (digitsBefore == 0)
        {
            return false;
        }
        if (q < core.Length && (core[q] == (byte)'e' || core[q] == (byte)'E'))
        {
            q++;
            if (q < core.Length && core[q] is (byte)'+' or (byte)'-') q++;
            int expDigits = 0;
            while (q < core.Length && core[q] is >= (byte)'0' and <= (byte)'9') { q++; expDigits++; }
            if (expDigits == 0) return false;
        }
        if (q != core.Length) return false;

        if (!seenSign && !seenCurrency && !seenPercent)
        {
            if (!double.TryParse(core, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value))
                return false;
        }
        else
        {
            if (core.Length > 64) return false;
            Span<byte> buf = stackalloc byte[65];
            int w = 0;
            if (neg) buf[w++] = (byte)'-';
            core.CopyTo(buf[w..]);
            w += core.Length;
            if (!double.TryParse(buf[..w], NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value))
                return false;
        }
        if (value == 0) value = 0;
        return true;
    }

    private static bool TrySkipCurrency(ReadOnlySpan<byte> s, ref int i)
    {
        if (i >= s.Length) return false;
        if (s[i] == (byte)'$') { i++; return true; }
        if (i + 1 < s.Length && s[i] == 0xC2 && (s[i + 1] == 0xA3 || s[i + 1] == 0xA5)) { i += 2; return true; }
        if (i + 2 < s.Length && s[i] == 0xE2 && s[i + 1] == 0x82 && s[i + 2] == 0xAC) { i += 3; return true; }
        return false;
    }

    private static bool IsSpace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r' or (byte)'\f' or (byte)'\v';
}

/// <summary>
/// The run a request's segments belong to (the request header). <see cref="Rule"/> is '' for match rows, or the rule
/// whose rows (one per instance) the segments hold; then each segment also carries <see cref="SegmentMeta.RuleStats"/>.
/// </summary>
internal sealed record SegmentRequestHeader(
    long Request, string RunId, string Instance, string CycleId, string BackupDir, string Workflow, long? Revision, string ConfigHash,
    string Rule = "");

/// <summary>
/// A rule segment's instances of one outcome whose first step is in one minute: their count, and over those with a
/// duration (whole ms) the count, sum, min, max and duration sketch buckets (docs/features/rules.md).
/// </summary>
internal sealed record RuleStat(
    long Minute, string Outcome, int Count, int DurCount, long DurSum, long DurMin, long DurMax, (int Bucket, long Count)[] Buckets);

/// <summary>Per-minute numbers of one numeric attribute in one segment: what the series endpoint needs.</summary>
internal readonly record struct NumberStat(
    int Attr, long Minute, int Count, double Min, double Max, double Sum,
    long FirstTs, int FirstPos, double First, long LastTs, int LastPos, double Last);

/// <summary>A segment's metadata and its compressed columns, as received.</summary>
internal sealed class SegmentMeta
{
    public string Terminal { get; init; } = "";
    public string Archive { get; init; } = "";
    public string InnerArchive { get; init; } = "";
    public string File { get; init; } = "";
    public int Rows { get; init; }
    public int TimedRows { get; init; }
    public long TsMin { get; init; }
    public long TsMax { get; init; }
    public string[] Attrs { get; init; } = [];

    /// <summary>Per attribute: the distinct values (null for a missing value), or null when there were too many.</summary>
    public List<string?>?[] ValueSets { get; init; } = [];

    public (long Minute, int Count)[] Minutes { get; init; } = [];
    public NumberStat[] Numbers { get; init; } = [];

    /// <summary>Rule segments only: instances per minute and outcome.</summary>
    public RuleStat[] RuleStats { get; init; } = [];

    public int RawLength { get; init; }
    public byte[] Data { get; init; } = [];

    /// <summary>The UTC day of the segment's rows (all one day), or 1970-01-01 when no row has a time.</summary>
    public DateOnly EventDay => SegmentFormat.DateOf(TimedRows > 0 ? SegmentFormat.DayOf(TsMin) : 0);

    /// <summary>"attr\u001fvalue" for every closed value set; "attr\u001e" stands for a missing value.</summary>
    public string[] Tags()
    {
        var tags = new List<string>();
        for (int a = 0; a < Attrs.Length; a++)
        {
            if (ValueSets[a] is not { } set) continue;
            foreach (string? v in set) tags.Add(Tag(Attrs[a], v));
        }
        return [.. tags];
    }

    public string[] OpenAttrs() => [.. Attrs.Where((_, a) => ValueSets[a] is null)];

    public static string Tag(string attr, string? value) => value is null ? attr + "\u001e" : attr + "\u001f" + value;

    public void WriteTo(ByteWriter w, bool rule = false)
    {
        int metaAt = w.ReserveU32();
        int start = w.Length;
        w.Str(Terminal);
        w.Str(Archive);
        w.Str(InnerArchive);
        w.Str(File);
        w.Var((ulong)Rows);
        w.Var((ulong)TimedRows);
        if (TimedRows > 0)
        {
            w.Zig(TsMin);
            w.Zig(TsMax);
        }
        w.Var((ulong)Attrs.Length);
        for (int a = 0; a < Attrs.Length; a++)
        {
            w.Str(Attrs[a]);
            if (ValueSets[a] is not { } set)
            {
                w.Byte(0);
                continue;
            }
            w.Byte(1);
            w.Var((ulong)set.Count);
            foreach (string? v in set)
            {
                if (v is null)
                {
                    w.Byte(0);
                }
                else
                {
                    w.Byte(1);
                    w.Str(v);
                }
            }
        }
        w.Var((ulong)Minutes.Length);
        foreach ((long minute, int count) in Minutes)
        {
            w.Zig(minute);
            w.Var((ulong)count);
        }
        w.Var((ulong)Numbers.Length);
        foreach (NumberStat s in Numbers)
        {
            w.Var((ulong)s.Attr);
            w.Zig(s.Minute);
            w.Var((ulong)s.Count);
            w.F64(s.Min);
            w.F64(s.Max);
            w.F64(s.Sum);
            w.Zig(s.FirstTs);
            w.Var((ulong)s.FirstPos);
            w.F64(s.First);
            w.Zig(s.LastTs);
            w.Var((ulong)s.LastPos);
            w.F64(s.Last);
        }
        if (rule)
        {
            w.Var((ulong)RuleStats.Length);
            foreach (RuleStat r in RuleStats)
            {
                w.Zig(r.Minute);
                w.Str(r.Outcome);
                w.Var((ulong)r.Count);
                w.Var((ulong)r.DurCount);
                w.Zig(r.DurSum);
                w.Zig(r.DurMin);
                w.Zig(r.DurMax);
                w.Var((ulong)r.Buckets.Length);
                foreach ((int bucket, long count) in r.Buckets)
                {
                    w.Zig(bucket);
                    w.Var((ulong)count);
                }
            }
        }
        w.PatchU32(metaAt, (uint)(w.Length - start));
        w.U32((uint)RawLength);
        w.U32((uint)Data.Length);
        w.Bytes(Data);
    }

    public static SegmentMeta Read(ref ByteReader r, bool rule = false)
    {
        int metaLen = (int)r.U32();
        int end = r.Position + metaLen;
        string terminal = r.Str(), archive = r.Str(), inner = r.Str(), file = r.Str();
        int rows = r.Int(SegmentFormat.MaxRows);
        int timed = r.Int(rows);
        if (rows == 0) throw ByteReader.Bad();
        long tsMin = 0, tsMax = 0;
        if (timed > 0)
        {
            tsMin = r.Zig();
            tsMax = r.Zig();
            if (tsMax < tsMin || SegmentFormat.DayOf(tsMin) != SegmentFormat.DayOf(tsMax)) throw new InvalidDataException("A segment spans more than one day.");
        }
        int attrCount = r.Int(256);
        var attrs = new string[attrCount];
        var sets = new List<string?>?[attrCount];
        for (int a = 0; a < attrCount; a++)
        {
            attrs[a] = r.Str();
            if (r.Byte() == 0) continue;
            int k = r.Int(SegmentFormat.MaxValueSet);
            var set = new List<string?>(k);
            for (int j = 0; j < k; j++) set.Add(r.Byte() == 0 ? null : r.Str());
            sets[a] = set;
        }
        int minuteCount = r.Int(24 * 60 + 1);
        var minutes = new (long, int)[minuteCount];
        for (int m = 0; m < minuteCount; m++) minutes[m] = (r.Zig(), r.Int(rows));
        int numCount = r.Int(attrCount * (24 * 60 + 1));
        var numbers = new NumberStat[numCount];
        for (int i = 0; i < numCount; i++)
        {
            numbers[i] = new NumberStat(r.Int(attrCount - 1), r.Zig(), r.Int(rows), r.F64(), r.F64(), r.F64(),
                r.Zig(), r.Int(rows - 1), r.F64(), r.Zig(), r.Int(rows - 1), r.F64());
        }
        RuleStat[] ruleStats = [];
        if (rule)
        {
            int statCount = r.Int(4 * (24 * 60 + 1));
            ruleStats = new RuleStat[statCount];
            int instances = 0;
            for (int i = 0; i < statCount; i++)
            {
                long minute = r.Zig();
                string outcome = r.Str();
                if (!Fbmcp.Api.Data.RuleOutcomes.All.Contains(outcome)) throw new InvalidDataException("Not a rule outcome.");
                int n = r.Int(rows), durN = r.Int(n);
                long sum = r.Zig(), min = r.Zig(), max = r.Zig();
                int bucketCount = r.Int(Fbmcp.Api.Core.Rules.RuleSketch.MaxBucket + 2);
                var buckets = new (int, long)[bucketCount];
                long inSketch = 0;
                for (int b = 0; b < bucketCount; b++)
                {
                    long bucket = r.Zig();
                    if (bucket is < Fbmcp.Api.Core.Rules.RuleSketch.ZeroBucket or > Fbmcp.Api.Core.Rules.RuleSketch.MaxBucket) throw ByteReader.Bad();
                    int count = r.Int(durN);
                    buckets[b] = ((int)bucket, count);
                    inSketch += count;
                }
                if (inSketch != durN || (durN > 0 && (min < 0 || max < min))) throw new InvalidDataException("A rule statistic is not consistent.");
                instances += n;
                ruleStats[i] = new RuleStat(minute, outcome, n, durN, sum, min, max, buckets);
            }
            if (instances > rows) throw new InvalidDataException("A rule statistic counts more instances than rows.");
        }
        if (r.Position != end) throw ByteReader.Bad();
        int rawLength = (int)r.U32();
        int dataLength = (int)r.U32();
        if (rawLength > 64 << 20) throw new InvalidDataException("A segment is too large.");
        byte[] data = r.Take(dataLength).ToArray();
        return new SegmentMeta
        {
            Terminal = terminal, Archive = archive, InnerArchive = inner, File = file, Rows = rows, TimedRows = timed,
            TsMin = tsMin, TsMax = tsMax, Attrs = attrs, ValueSets = sets, Minutes = minutes, Numbers = numbers,
            RuleStats = ruleStats, RawLength = rawLength, Data = data,
        };
    }
}

/// <summary>A request body: a header naming the run, then segments, then a CRC-32C of everything before it.</summary>
internal static class SegmentRequest
{
    public static byte[] Write(SegmentRequestHeader h, IReadOnlyList<SegmentMeta> segments)
    {
        var w = new ByteWriter(1 << 16);
        w.Bytes(SegmentFormat.Magic);
        var json = new JsonObject
        {
            ["request"] = h.Request, ["run_id"] = h.RunId, ["instance"] = h.Instance, ["cycle_id"] = h.CycleId,
            ["backup_dir"] = h.BackupDir, ["workflow"] = h.Workflow, ["revision"] = h.Revision, ["config_hash"] = h.ConfigHash,
        };
        if (h.Rule.Length > 0) json["rule"] = h.Rule;
        byte[] header = JsonSerializer.SerializeToUtf8Bytes(json);
        w.U32((uint)header.Length);
        w.Bytes(header);
        w.U32((uint)segments.Count);
        foreach (SegmentMeta s in segments) s.WriteTo(w, h.Rule.Length > 0);
        w.U32(Crc32C(w.Span));
        return w.ToArray();
    }

    /// <summary>The header and segments, or null with the reason when the body is not a valid request.</summary>
    public static (SegmentRequestHeader? Header, List<SegmentMeta>? Segments, string? Error) Read(ReadOnlySpan<byte> body)
    {
        if (body.Length < 16 || !body[..4].SequenceEqual(SegmentFormat.Magic)) return (null, null, "not a segment request");
        uint crc = BinaryPrimitives.ReadUInt32LittleEndian(body[^4..]);
        if (crc != Crc32C(body[..^4])) return (null, null, "the CRC does not match");
        try
        {
            var r = new ByteReader(body[..^4]) { Position = 4 };
            int headerLen = (int)r.U32();
            SegmentRequestHeader? header = ParseHeader(r.Take(headerLen));
            if (header is null) return (null, null, "the header is not valid");
            int count = (int)r.U32();
            if (count is < 1 or > 4096) return (null, null, "1-4096 segments per request");
            var list = new List<SegmentMeta>(count);
            for (int i = 0; i < count; i++) list.Add(SegmentMeta.Read(ref r, header.Rule.Length > 0));
            if (!r.End) return (null, null, "bytes after the last segment");
            return (header, list, null);
        }
        catch (InvalidDataException ex)
        {
            return (null, null, ex.Message);
        }
    }

    private static SegmentRequestHeader? ParseHeader(ReadOnlySpan<byte> json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o) return null;
            if (o["request"] is not JsonValue req || !req.TryGetValue(out long request)) return null;
            string? runId = (string?)o["run_id"];
            if (!Ids.IsUlid(runId)) return null;
            long? revision = o["revision"] is JsonValue rv && rv.TryGetValue(out long rev) ? rev : null;
            string rule = (string?)o["rule"] ?? "";
            if (rule.Length > 0 && !Fbmcp.Api.Core.Rules.RuleNames.IsValid(rule)) return null;
            return new SegmentRequestHeader(request, runId!, (string?)o["instance"] ?? "", (string?)o["cycle_id"] ?? "",
                (string?)o["backup_dir"] ?? "", (string?)o["workflow"] ?? "", revision, (string?)o["config_hash"] ?? "", rule);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    public static uint Crc32C(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        int i = 0;
        for (; i + 8 <= data.Length; i += 8)
        {
            crc = System.Numerics.BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data[i..]));
        }
        for (; i < data.Length; i++) crc = System.Numerics.BitOperations.Crc32C(crc, data[i]);
        return ~crc;
    }
}
