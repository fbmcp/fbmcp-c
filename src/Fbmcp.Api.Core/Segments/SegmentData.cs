// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.Core.Segments;

/// <summary>
/// A decompressed (or column-projected) segment supporting both legacy FBS1 frames and per-column FC2\0 containers.
/// </summary>
internal sealed class SegmentData
{
    private readonly byte[]? _buf; // Legacy FBS1 contiguous buffer, or empty when FC2
    private readonly bool[]? _hasTime;
    private readonly long[]? _ts;
    private readonly long[]? _line;
    private readonly byte[]? _flags;
    private readonly byte[]? _rawBuf;
    private readonly int[]? _rawStart;
    private readonly int[]? _rawLen;

    private readonly byte[] _colKind;
    private readonly byte[]?[] _attrBuf;
    private readonly byte[]?[] _attrTag;
    private readonly int[]?[] _attrStart;
    private readonly int[]?[] _attrLen;

    private readonly bool[]?[] _numValid;
    private readonly double[]?[] _numVals;
    private readonly byte[]?[]?[] _numTextCache;

    private readonly (int Start, int Len)[]?[] _dictRanges;
    private readonly string[]?[] _dictStringsCache;
    private readonly ushort[]?[] _dictCodes;

    private SegmentData(string[] attrs, byte[]? buf, int n)
    {
        Attrs = attrs;
        Count = n;
        _buf = buf;
        _colKind = new byte[attrs.Length];
        _attrBuf = new byte[attrs.Length][];
        _attrTag = new byte[attrs.Length][];
        _attrStart = new int[attrs.Length][];
        _attrLen = new int[attrs.Length][];
        _numValid = new bool[attrs.Length][];
        _numVals = new double[attrs.Length][];
        _numTextCache = new byte[attrs.Length][][];
        _dictRanges = new (int, int)[attrs.Length][];
        _dictStringsCache = new string[attrs.Length][];
        _dictCodes = new ushort[attrs.Length][];
    }

    private SegmentData(
        string[] attrs, int n, bool[]? hasTime, long[]? ts, long[]? line, byte[]? flags,
        byte[]? rawBuf, int[]? rawStart, int[]? rawLen) : this(attrs, null, n)
    {
        _hasTime = hasTime;
        _ts = ts;
        _line = line;
        _flags = flags;
        _rawBuf = rawBuf;
        _rawStart = rawStart;
        _rawLen = rawLen;
    }

    public string[] Attrs { get; }
    public int Count { get; }

    public bool HasTime(int i) => _hasTime is not null && _hasTime[i];
    public long Ts(int i) => _ts is not null ? _ts[i] : 0;
    public long Line(int i) => _line is not null ? _line[i] : 0;
    public byte Flags(int i) => _flags is not null ? _flags[i] : (byte)0;

    public ReadOnlySpan<byte> Raw(int i)
    {
        if (_rawBuf is not null) return _rawBuf.AsSpan(_rawStart![i], _rawLen![i]);
        if (_buf is not null && _rawStart is not null && _rawLen is not null) return _buf.AsSpan(_rawStart[i], _rawLen[i]);
        return default;
    }

    public string RawString(int i) => Encoding.UTF8.GetString(Raw(i));

    public bool IsNumericColumn(int a) => _numVals[a] is not null;

    public bool IsDictColumn(int a) => _dictCodes[a] is not null;

    public int DictCode(int a, int row) => _dictCodes[a]![row];

    public string[]? DictValues(int a)
    {
        if (_dictRanges[a] is not { } ranges) return null;
        if (_dictStringsCache[a] is { } cached) return cached;
        byte[] buf = _attrBuf[a]!;
        var arr = new string[ranges.Length];
        for (int k = 0; k < ranges.Length; k++)
        {
            arr[k] = Encoding.UTF8.GetString(buf, ranges[k].Start, ranges[k].Len);
        }
        return _dictStringsCache[a] = arr;
    }

    public bool TryGetDouble(int a, int i, out double value)
    {
        if (_numVals[a] is { } vals)
        {
            if (_numValid[a]![i])
            {
                value = vals[i];
                return true;
            }
            value = 0;
            return false;
        }
        byte tag = AttrTag(a, i);
        if (tag is SegmentFormat.TagNull or SegmentFormat.TagJson)
        {
            value = 0;
            return false;
        }
        return SegmentFormat.TryNumber(AttrBytes(a, i), out value);
    }

    public byte AttrTag(int a, int i)
    {
        if (_attrTag[a] is { } tags) return tags[i];
        if (_dictCodes[a] is { } codes) return codes[i] == 0 ? SegmentFormat.TagNull : SegmentFormat.TagString;
        if (_numValid[a] is { } valid) return valid[i] ? SegmentFormat.TagString : SegmentFormat.TagNull;
        return SegmentFormat.TagNull;
    }

    public ReadOnlySpan<byte> AttrBytes(int a, int i)
    {
        if (_attrTag[a] is not null)
        {
            byte[] src = _attrBuf[a] ?? _buf!;
            return src.AsSpan(_attrStart[a]![i], _attrLen[a]![i]);
        }
        if (_dictCodes[a] is { } codes)
        {
            ushort code = codes[i];
            if (code == 0) return default;
            (int start, int len) = _dictRanges[a]![code - 1];
            return _attrBuf[a]!.AsSpan(start, len);
        }
        if (_numValid[a] is { } valid && valid[i])
        {
            byte[]?[] cache = _numTextCache[a] ??= new byte[Count][];
            return cache[i] ??= Encoding.UTF8.GetBytes(_numVals[a]![i].ToString(CultureInfo.InvariantCulture));
        }
        return default;
    }

    /// <summary>The attribute's column, or -1.</summary>
    public int AttrIndex(string name) => Array.IndexOf(Attrs, name);

    /// <summary>The row's attributes as JSON: text, other JSON, or null when the row has none.</summary>
    public JsonObject AttrsJson(int i)
    {
        var o = new JsonObject();
        for (int a = 0; a < Attrs.Length; a++)
        {
            if (_attrTag[a] is not null || _dictCodes[a] is not null)
            {
                byte tag = AttrTag(a, i);
                o[Attrs[a]] = tag switch
                {
                    SegmentFormat.TagNull => null,
                    SegmentFormat.TagJson => JsonNode.Parse(AttrBytes(a, i)),
                    _ => JsonValue.Create(Encoding.UTF8.GetString(AttrBytes(a, i))),
                };
            }
            else if (_numValid[a] is { } valid)
            {
                o[Attrs[a]] = valid[i] ? JsonValue.Create(_numVals[a]![i].ToString(CultureInfo.InvariantCulture)) : null;
            }
            else
            {
                o[Attrs[a]] = null;
            }
        }
        return o;
    }

    /// <summary>
    /// Reads uncompressed min/max bounds for numeric FC2 column <paramref name="attrIndex"/> without decompressing any bytes.
    /// Returns false for legacy FBS1 segments or non-numeric columns.
    /// </summary>
    public static bool TryPeekBounds(ReadOnlySpan<byte> data, int attrIndex, out double min, out double max)
    {
        min = 0;
        max = 0;
        if (attrIndex < 0 || data.Length < 8 || !data[..4].SequenceEqual(SegmentFormat.Fc2Magic)) return false;
        try
        {
            var r = new ByteReader(data) { Position = 4 };
            _ = r.Int(SegmentFormat.MaxRows);
            int attrCount = r.Int(256);
            if (attrIndex >= attrCount) return false;
            _ = r.Byte();
            // Skip 3 core descriptors (time, meta, raw): 3 * 12 bytes = 36 bytes.
            r.Take(36);
            for (int a = 0; a < attrCount; a++)
            {
                byte kind = r.Byte();
                r.Take(12); // offset, compLen, rawLen
                if (kind is SegmentFormat.ColFloat64 or SegmentFormat.ColFloat64WithText)
                {
                    double lo = r.F64(), hi = r.F64();
                    if (a == attrIndex)
                    {
                        min = lo;
                        max = hi;
                        return true;
                    }
                }
                else if (a == attrIndex)
                {
                    return false;
                }
            }
            return false;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    public static SegmentData Decode(ReadOnlySpan<byte> compressed, int rawLength, string[] attrs)
    {
        if (compressed.Length >= 4 && compressed[..4].SequenceEqual(SegmentFormat.Fc2Magic))
        {
            Span<int> all = attrs.Length <= 64 ? stackalloc int[attrs.Length] : new int[attrs.Length];
            for (int a = 0; a < attrs.Length; a++) all[a] = a;
            return DecodeFc2(compressed, attrs, needTime: true, needMeta: true, needRaw: true, all, decodeTextForNumeric: true);
        }
        return DecodeLegacy(compressed, rawLength, attrs);
    }

    /// <summary>
    /// Decodes ONLY the requested sections of an FC2\0 segment (falls back to full decode for legacy FBS1).
    /// </summary>
    public static SegmentData DecodeProjected(
        ReadOnlySpan<byte> compressed, int rawLength, string[] attrs,
        bool needTime, bool needMeta, bool needRaw, ReadOnlySpan<int> needAttrs, bool decodeTextForNumeric = true)
    {
        if (compressed.Length >= 4 && compressed[..4].SequenceEqual(SegmentFormat.Fc2Magic))
        {
            return DecodeFc2(compressed, attrs, needTime, needMeta, needRaw, needAttrs, decodeTextForNumeric);
        }
        return DecodeLegacy(compressed, rawLength, attrs);
    }

    private readonly record struct SectionDesc(byte Kind, uint Offset, uint CompLen, uint RawLen);

    private static SegmentData DecodeFc2(
        ReadOnlySpan<byte> data, string[] attrs, bool needTime, bool needMeta, bool needRaw,
        ReadOnlySpan<int> needAttrs, bool decodeTextForNumeric)
    {
        var r = new ByteReader(data) { Position = 4 };
        int n = r.Int(SegmentFormat.MaxRows);
        if (n == 0) throw ByteReader.Bad();
        int attrCount = r.Int(256);
        if (attrCount != attrs.Length) throw ByteReader.Bad();
        byte hdrFlags = r.Byte();
        bool hasAnyTime = (hdrFlags & 1) != 0;

        static SectionDesc ReadDesc(ref ByteReader br, byte kind) =>
            new(kind, br.U32(), br.U32(), br.U32());

        SectionDesc timeDesc = ReadDesc(ref r, 0);
        SectionDesc metaDesc = ReadDesc(ref r, 0);
        SectionDesc rawDesc = ReadDesc(ref r, 0);

        Span<SectionDesc> attrDescs = attrCount <= 64 ? stackalloc SectionDesc[attrCount] : new SectionDesc[attrCount];
        for (int a = 0; a < attrCount; a++)
        {
            byte kind = r.Byte();
            if (kind > SegmentFormat.ColFloat64WithText) throw ByteReader.Bad();
            attrDescs[a] = ReadDesc(ref r, kind);
            if (kind is SegmentFormat.ColFloat64 or SegmentFormat.ColFloat64WithText)
            {
                _ = r.F64();
                _ = r.F64();
            }
        }

        ReadOnlySpan<byte> payload = data[r.Position..];

        static byte[] DecompressSection(ReadOnlySpan<byte> pay, SectionDesc desc)
        {
            if (desc.RawLen == 0) return [];
            if (desc.RawLen > (64 << 20)) throw new InvalidDataException("A segment section is too large.");
            if ((ulong)desc.Offset + desc.CompLen > (ulong)pay.Length) throw ByteReader.Bad();
            byte[] dst = new byte[(int)desc.RawLen];
            Zstd.Decompress(pay.Slice((int)desc.Offset, (int)desc.CompLen), dst);
            return dst;
        }

        bool[]? hasTime = null;
        long[]? ts = null;
        if (needTime)
        {
            hasTime = new bool[n];
            ts = new long[n];
            if (hasAnyTime && timeDesc.RawLen > 0)
            {
                byte[] tb = DecompressSection(payload, timeDesc);
                var tr = new ByteReader(tb);
                ReadOnlySpan<byte> bits = tr.Take((n + 7) / 8);
                long prevTs = 0;
                for (int i = 0; i < n; i++)
                {
                    if ((bits[i >> 3] & (1 << (i & 7))) != 0)
                    {
                        hasTime[i] = true;
                        prevTs += tr.Zig();
                        ts[i] = prevTs;
                    }
                }
                if (!tr.End) throw ByteReader.Bad();
            }
        }

        long[]? line = null;
        byte[]? flags = null;
        if (needMeta)
        {
            line = new long[n];
            flags = new byte[n];
            if (metaDesc.RawLen > 0)
            {
                byte[] mb = DecompressSection(payload, metaDesc);
                var mr = new ByteReader(mb);
                long prevLine = 0;
                for (int i = 0; i < n; i++)
                {
                    prevLine += mr.Zig();
                    line[i] = prevLine;
                }
                mr.Take(n).CopyTo(flags);
                if (!mr.End) throw ByteReader.Bad();
            }
        }

        byte[]? rawBuf = null;
        int[]? rawStart = null;
        int[]? rawLen = null;
        if (needRaw && rawDesc.RawLen > 0)
        {
            rawBuf = DecompressSection(payload, rawDesc);
            rawStart = new int[n];
            rawLen = new int[n];
            var rr = new ByteReader(rawBuf);
            for (int i = 0; i < n; i++) rawLen[i] = rr.Int(rawBuf.Length);
            int at = rr.Position;
            for (int i = 0; i < n; i++)
            {
                rawStart[i] = at;
                at += rawLen[i];
            }
            if (at != rawBuf.Length) throw ByteReader.Bad();
        }

        var d = new SegmentData(attrs, n, hasTime, ts, line, flags, rawBuf, rawStart, rawLen);
        Span<bool> decoded = attrCount <= 64 ? stackalloc bool[attrCount] : new bool[attrCount];

        for (int idx = 0; idx < needAttrs.Length; idx++)
        {
            int a = needAttrs[idx];
            if ((uint)a >= (uint)attrCount || decoded[a]) continue;
            decoded[a] = true;
            SectionDesc desc = attrDescs[a];
            d._colKind[a] = desc.Kind;
            byte[] colBuf = DecompressSection(payload, desc);
            d._attrBuf[a] = colBuf;
            var cr = new ByteReader(colBuf);

            switch (desc.Kind)
            {
                case SegmentFormat.ColStandard:
                    DecodeStandardCol(d, a, n, ref cr);
                    if (!cr.End) throw ByteReader.Bad();
                    break;
                case SegmentFormat.ColDictString:
                    DecodeDictCol(d, a, n, ref cr);
                    if (!cr.End) throw ByteReader.Bad();
                    break;
                case SegmentFormat.ColFloat64:
                    DecodeNumericPrefix(d, a, n, ref cr);
                    if (!cr.End) throw ByteReader.Bad();
                    break;
                case SegmentFormat.ColFloat64WithText:
                    int numLen = (int)cr.U32();
                    int textStart = cr.Position + numLen;
                    if (textStart > colBuf.Length) throw ByteReader.Bad();
                    var nr = new ByteReader(colBuf.AsSpan(cr.Position, numLen));
                    DecodeNumericPrefix(d, a, n, ref nr);
                    if (!nr.End) throw ByteReader.Bad();
                    if (decodeTextForNumeric)
                    {
                        var tr = new ByteReader(colBuf) { Position = textStart };
                        DecodeStandardCol(d, a, n, ref tr);
                        if (!tr.End) throw ByteReader.Bad();
                    }
                    break;
                default:
                    throw ByteReader.Bad();
            }
        }
        return d;
    }

    private static void DecodeStandardCol(SegmentData d, int a, int n, ref ByteReader cr)
    {
        byte[] tags = d._attrTag[a] = new byte[n];
        int[] starts = d._attrStart[a] = new int[n];
        int[] lens = d._attrLen[a] = new int[n];
        for (int i = 0; i < n; i++)
        {
            byte tag = cr.Byte();
            if (tag is not (SegmentFormat.TagNull or SegmentFormat.TagString or SegmentFormat.TagJson)) throw ByteReader.Bad();
            tags[i] = tag;
            if (tag != SegmentFormat.TagNull) (starts[i], lens[i]) = cr.StrRange();
        }
    }

    private static void DecodeDictCol(SegmentData d, int a, int n, ref ByteReader cr)
    {
        int dictCount = cr.Int(SegmentFormat.MaxDictEntries);
        var ranges = d._dictRanges[a] = new (int Start, int Len)[dictCount];
        for (int k = 0; k < dictCount; k++)
        {
            ranges[k] = cr.StrRange();
        }
        ushort[] codes = d._dictCodes[a] = new ushort[n];
        if (dictCount <= 255)
        {
            ReadOnlySpan<byte> bytes = cr.Take(n);
            for (int i = 0; i < n; i++)
            {
                if (bytes[i] > dictCount) throw ByteReader.Bad();
                codes[i] = bytes[i];
            }
        }
        else
        {
            ReadOnlySpan<byte> bytes = cr.Take(n * 2);
            for (int i = 0; i < n; i++)
            {
                ushort code = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(i * 2, 2));
                if (code > dictCount) throw ByteReader.Bad();
                codes[i] = code;
            }
        }
    }

    private static void DecodeNumericPrefix(SegmentData d, int a, int n, ref ByteReader cr)
    {
        int bitLen = (n + 7) / 8;
        ReadOnlySpan<byte> bits = cr.Take(bitLen);
        bool[] valid = d._numValid[a] = new bool[n];
        double[] vals = d._numVals[a] = new double[n];
        for (int i = 0; i < n; i++)
        {
            if ((bits[i >> 3] & (1 << (i & 7))) != 0)
            {
                valid[i] = true;
                vals[i] = cr.F64();
            }
        }
    }

    private static SegmentData DecodeLegacy(ReadOnlySpan<byte> compressed, int rawLength, string[] attrs)
    {
        byte[] buf = new byte[rawLength];
        Zstd.Decompress(compressed, buf);
        var r = new ByteReader(buf);
        int n = r.Int(SegmentFormat.MaxRows);
        var d = new SegmentData(attrs, buf, n);
        bool[] hasTime = new bool[n];
        long[] tsArr = new long[n];
        long[] lineArr = new long[n];
        byte[] flagsArr = new byte[n];
        int[] rawStartArr = new int[n];
        int[] rawLenArr = new int[n];

        // Use Reflection/readonly backing? No, let's decode via private factory helper.
        ReadOnlySpan<byte> bits = r.Take((n + 7) / 8);
        for (int i = 0; i < n; i++) hasTime[i] = (bits[i >> 3] & (1 << (i & 7))) != 0;
        long ts = 0;
        for (int i = 0; i < n; i++)
        {
            if (!hasTime[i]) continue;
            ts += r.Zig();
            tsArr[i] = ts;
        }
        long line = 0;
        for (int i = 0; i < n; i++)
        {
            line += r.Zig();
            lineArr[i] = line;
        }
        r.Take(n).CopyTo(flagsArr);
        for (int i = 0; i < n; i++) rawLenArr[i] = r.Int(rawLength);
        int at = r.Position;
        for (int i = 0; i < n; i++)
        {
            rawStartArr[i] = at;
            at += rawLenArr[i];
        }
        if (at > rawLength) throw ByteReader.Bad();
        r.Position = at;

        var legacy = new SegmentData(attrs, buf, n, hasTime, tsArr, lineArr, flagsArr, rawStartArr, rawLenArr);
        for (int a = 0; a < attrs.Length; a++)
        {
            byte[] tags = legacy._attrTag[a] = new byte[n];
            int[] starts = legacy._attrStart[a] = new int[n];
            int[] lens = legacy._attrLen[a] = new int[n];
            for (int i = 0; i < n; i++)
            {
                byte tag = (byte)r.Int(SegmentFormat.TagJson);
                if (tag == SegmentFormat.TagSlice)
                {
                    int off = r.Int(rawLenArr[i]);
                    int len = r.Int(rawLenArr[i] - off);
                    tags[i] = SegmentFormat.TagString;
                    starts[i] = rawStartArr[i] + off;
                    lens[i] = len;
                }
                else
                {
                    tags[i] = tag;
                    if (tag != SegmentFormat.TagNull) (starts[i], lens[i]) = r.StrRange();
                }
            }
        }
        if (!r.End) throw ByteReader.Bad();
        return legacy;
    }

    private SegmentData(
        string[] attrs, byte[] buf, int n, bool[] hasTime, long[] ts, long[] line, byte[] flags,
        int[] rawStart, int[] rawLen) : this(attrs, buf, n)
    {
        _hasTime = hasTime;
        _ts = ts;
        _line = line;
        _flags = flags;
        _rawStart = rawStart;
        _rawLen = rawLen;
    }
}

