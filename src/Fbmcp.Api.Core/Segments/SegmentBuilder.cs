// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Api.Core.Segments;

/// <summary>
/// Builds one segment from rows (docs/segment-format.md): the columns, the value sets, and the per-minute counts and
/// numbers. The agent has its own copy of this encoder; fbmcp-c uses this one for rows that arrive as JSON.
/// An attribute whose text is part of the raw line is stored as an offset into it, so it costs a few bytes.
/// </summary>
internal sealed class SegmentBuilder
{
    private readonly string[] _attrs;
    private readonly ByteWriter _ts = new(8 * 1024);
    private readonly ByteWriter _line = new(4 * 1024);
    private readonly ByteWriter _flags = new(1024);
    private readonly ByteWriter _rawLens = new(2 * 1024);
    private readonly ByteWriter _raw = new(256 * 1024);
    private readonly ByteWriter[] _attrCols;
    private readonly List<byte[]?>?[] _sets;
    private readonly List<bool> _hasTime = new(SegmentFormat.MaxRows);
    private readonly Dictionary<long, int> _minutes = [];
    private readonly Dictionary<(int Attr, long Minute), NumberAcc> _numbers = [];
    private long _prevTs;
    private long _prevLine;
    private long _day = long.MinValue;
    private long _tsMin = long.MaxValue;
    private long _tsMax = long.MinValue;
    private int _timed;

    public SegmentBuilder(string[] attrs)
    {
        _attrs = attrs;
        _attrCols = new ByteWriter[attrs.Length];
        _sets = new List<byte[]?>?[attrs.Length];
        for (int a = 0; a < attrs.Length; a++)
        {
            _attrCols[a] = new ByteWriter(16 * 1024);
            _sets[a] = [];
        }
    }

    public int Count { get; private set; }

    /// <summary>False when the row must start a new segment: this one is full, or the row is of another day.</summary>
    public bool Fits(bool hasTime, long ts) =>
        Count < SegmentFormat.MaxRows && (!hasTime || _day == long.MinValue || SegmentFormat.DayOf(ts) == _day);

    public void Add(bool hasTime, long ts, long line, byte flags, ReadOnlySpan<byte> raw, ReadOnlySpan<AttrValueBox> values)
    {
        int pos = Count++;
        _hasTime.Add(hasTime);
        long minute = 0;
        if (hasTime)
        {
            _ts.Zig(ts - _prevTs);
            _prevTs = ts;
            _day = SegmentFormat.DayOf(ts);
            _tsMin = Math.Min(_tsMin, ts);
            _tsMax = Math.Max(_tsMax, ts);
            _timed++;
            minute = SegmentFormat.MinuteOf(ts);
            _minutes[minute] = _minutes.GetValueOrDefault(minute) + 1;
        }
        _line.Zig(line - _prevLine);
        _prevLine = line;
        _flags.Byte(flags);
        _rawLens.Var((ulong)raw.Length);
        _raw.Bytes(raw);

        for (int a = 0; a < _attrs.Length; a++)
        {
            byte tag = values[a].Tag;
            ReadOnlySpan<byte> v = values[a].Bytes;
            ByteWriter col = _attrCols[a];
            if (tag == SegmentFormat.TagNull)
            {
                col.Var(SegmentFormat.TagNull);
            }
            else if (tag == SegmentFormat.TagString && v.Length > 0 && raw.IndexOf(v) is int at and >= 0)
            {
                col.Var(SegmentFormat.TagSlice);
                col.Var((ulong)at);
                col.Var((ulong)v.Length);
            }
            else
            {
                col.Var(tag);
                col.Str(v);
            }
            if (_sets[a] is { } set) Track(a, set, tag == SegmentFormat.TagNull ? null : v, tag);
            // JSON numbers count like numeric text, as attrs ->> did.
            if (hasTime && tag is SegmentFormat.TagString or SegmentFormat.TagJson && SegmentFormat.TryNumber(v, out double number))
            {
                var key = (a, minute);
                if (!_numbers.TryGetValue(key, out NumberAcc? acc))
                {
                    acc = new NumberAcc { Min = number, Max = number, FirstTs = ts, FirstPos = pos, First = number, LastTs = ts, LastPos = pos, Last = number };
                    _numbers[key] = acc;
                }
                acc.Add(number, ts, pos);
            }
        }
    }

    private void Track(int a, List<byte[]?> set, ReadOnlySpan<byte> value, byte tag)
    {
        bool isNull = tag == SegmentFormat.TagNull;
        foreach (byte[]? known in set)
        {
            if (isNull ? known is null : known is not null && value.SequenceEqual(known)) return;
        }
        // Only text values can be named by a tag; other JSON makes the attribute open.
        if (tag == SegmentFormat.TagJson || set.Count >= SegmentFormat.MaxValueSet)
        {
            _sets[a] = null;
            return;
        }
        set.Add(isNull ? null : value.ToArray());
    }

    /// <summary>The segment so far, compressed; then starts over for the same attributes.</summary>
    public SegmentMeta Finish(string terminal, string archive, string innerArchive, string file, int level = 1)
    {
        int n = Count;
        var data = new ByteWriter(_raw.Length + _ts.Length + _line.Length + _flags.Length + _rawLens.Length + 1024);
        data.Var((ulong)n);
        byte bits = 0;
        for (int i = 0; i < n; i++)
        {
            if (_hasTime[i]) bits |= (byte)(1 << (i & 7));
            if ((i & 7) == 7 || i == n - 1)
            {
                data.Byte(bits);
                bits = 0;
            }
        }
        data.Bytes(_ts.Span);
        data.Bytes(_line.Span);
        data.Bytes(_flags.Span);
        data.Bytes(_rawLens.Span);
        data.Bytes(_raw.Span);
        foreach (ByteWriter col in _attrCols) data.Bytes(col.Span);

        var meta = new SegmentMeta
        {
            Terminal = terminal, Archive = archive, InnerArchive = innerArchive, File = file, Rows = n, TimedRows = _timed,
            TsMin = _timed > 0 ? _tsMin : 0, TsMax = _timed > 0 ? _tsMax : 0, Attrs = _attrs,
            ValueSets = [.. _sets.Select(s => s?.Select(b => b is null ? null : System.Text.Encoding.UTF8.GetString(b)).ToList())],
            Minutes = [.. _minutes.OrderBy(m => m.Key).Select(m => (m.Key, m.Value))],
            Numbers = [.. _numbers.OrderBy(x => x.Key.Attr).ThenBy(x => x.Key.Minute).Select(x => x.Value.ToStat(x.Key.Attr, x.Key.Minute))],
            RawLength = data.Length,
            Data = Zstd.Compress(data.Span, level),
        };
        Reset();
        return meta;
    }

    private void Reset()
    {
        Count = 0;
        _ts.Clear();
        _line.Clear();
        _flags.Clear();
        _rawLens.Clear();
        _raw.Clear();
        _hasTime.Clear();
        _minutes.Clear();
        _numbers.Clear();
        for (int a = 0; a < _attrs.Length; a++)
        {
            _attrCols[a].Clear();
            _sets[a] = [];
        }
        _prevTs = 0;
        _prevLine = 0;
        _day = long.MinValue;
        _tsMin = long.MaxValue;
        _tsMax = long.MinValue;
        _timed = 0;
    }

    private sealed class NumberAcc
    {
        public int Count;
        public double Min, Max, Sum, First, Last;
        public long FirstTs, LastTs;
        public int FirstPos, LastPos;

        public void Add(double v, long ts, int pos)
        {
            Count++;
            Sum += v;
            Min = Math.Min(Min, v);
            Max = Math.Max(Max, v);
            // Rows are in segment order; ties in time keep the first and the last row.
            if (ts < FirstTs) (FirstTs, FirstPos, First) = (ts, pos, v);
            if (ts >= LastTs) (LastTs, LastPos, Last) = (ts, pos, v);
        }

        public NumberStat ToStat(int attr, long minute) =>
            new(attr, minute, Count, Min, Max, Sum, FirstTs, FirstPos, First, LastTs, LastPos, Last);
    }
}

/// <summary>An attribute value that can live in an array (<see cref="AttrValue"/> is a ref struct).</summary>
internal readonly struct AttrValueBox(byte tag, ReadOnlyMemory<byte> bytes)
{
    public byte Tag { get; } = tag;
    public ReadOnlySpan<byte> Bytes => bytes.Span;

    public static AttrValueBox Null => new(SegmentFormat.TagNull, default);
}
