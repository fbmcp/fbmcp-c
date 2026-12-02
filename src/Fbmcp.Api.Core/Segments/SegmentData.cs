// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;

namespace Fbmcp.Api.Core.Segments;

/// <summary>
/// A decompressed segment: positions into one buffer, so reading a row allocates only what the caller asks for.
/// </summary>
internal sealed class SegmentData
{
    private readonly byte[] _buf;
    private readonly bool[] _hasTime;
    private readonly long[] _ts;
    private readonly long[] _line;
    private readonly byte[] _flags;
    private readonly int[] _rawStart;
    private readonly int[] _rawLen;
    private readonly byte[][] _attrTag;
    private readonly int[][] _attrStart;
    private readonly int[][] _attrLen;

    private SegmentData(string[] attrs, byte[] buf, int n)
    {
        Attrs = attrs;
        Count = n;
        _buf = buf;
        _hasTime = new bool[n];
        _ts = new long[n];
        _line = new long[n];
        _flags = new byte[n];
        _rawStart = new int[n];
        _rawLen = new int[n];
        _attrTag = new byte[attrs.Length][];
        _attrStart = new int[attrs.Length][];
        _attrLen = new int[attrs.Length][];
    }

    public string[] Attrs { get; }
    public int Count { get; }

    public bool HasTime(int i) => _hasTime[i];
    public long Ts(int i) => _ts[i];
    public long Line(int i) => _line[i];
    public byte Flags(int i) => _flags[i];
    public ReadOnlySpan<byte> Raw(int i) => _buf.AsSpan(_rawStart[i], _rawLen[i]);
    public string RawString(int i) => Encoding.UTF8.GetString(Raw(i));
    public byte AttrTag(int a, int i) => _attrTag[a][i];
    public ReadOnlySpan<byte> AttrBytes(int a, int i) => _buf.AsSpan(_attrStart[a][i], _attrLen[a][i]);

    /// <summary>The attribute's column, or -1.</summary>
    public int AttrIndex(string name) => Array.IndexOf(Attrs, name);

    /// <summary>The row's attributes as JSON: text, other JSON, or null when the row has none.</summary>
    public JsonObject AttrsJson(int i)
    {
        var o = new JsonObject();
        for (int a = 0; a < Attrs.Length; a++)
        {
            o[Attrs[a]] = _attrTag[a][i] switch
            {
                SegmentFormat.TagNull => null,
                SegmentFormat.TagJson => JsonNode.Parse(AttrBytes(a, i)),
                _ => JsonValue.Create(Encoding.UTF8.GetString(AttrBytes(a, i))),
            };
        }
        return o;
    }

    public static SegmentData Decode(ReadOnlySpan<byte> compressed, int rawLength, string[] attrs)
    {
        byte[] buf = new byte[rawLength];
        Zstd.Decompress(compressed, buf);
        var r = new ByteReader(buf);
        int n = r.Int(SegmentFormat.MaxRows);
        var d = new SegmentData(attrs, buf, n);
        ReadOnlySpan<byte> bits = r.Take((n + 7) / 8);
        for (int i = 0; i < n; i++) d._hasTime[i] = (bits[i >> 3] & (1 << (i & 7))) != 0;
        long ts = 0;
        for (int i = 0; i < n; i++)
        {
            if (!d._hasTime[i]) continue;
            ts += r.Zig();
            d._ts[i] = ts;
        }
        long line = 0;
        for (int i = 0; i < n; i++)
        {
            line += r.Zig();
            d._line[i] = line;
        }
        r.Take(n).CopyTo(d._flags);
        for (int i = 0; i < n; i++) d._rawLen[i] = r.Int(rawLength);
        int at = r.Position;
        for (int i = 0; i < n; i++)
        {
            d._rawStart[i] = at;
            at += d._rawLen[i];
        }
        if (at > rawLength) throw ByteReader.Bad();
        r.Position = at;
        for (int a = 0; a < attrs.Length; a++)
        {
            byte[] tags = d._attrTag[a] = new byte[n];
            int[] starts = d._attrStart[a] = new int[n];
            int[] lens = d._attrLen[a] = new int[n];
            for (int i = 0; i < n; i++)
            {
                byte tag = (byte)r.Int(SegmentFormat.TagJson);
                if (tag == SegmentFormat.TagSlice)
                {
                    int off = r.Int(d._rawLen[i]);
                    int len = r.Int(d._rawLen[i] - off);
                    tags[i] = SegmentFormat.TagString;
                    starts[i] = d._rawStart[i] + off;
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
        return d;
    }
}
