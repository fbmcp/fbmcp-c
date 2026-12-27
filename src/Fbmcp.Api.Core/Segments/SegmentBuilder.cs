// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Globalization;

namespace Fbmcp.Api.Core.Segments;

/// <summary>
/// Builds one segment from JSON rows: emits FC2\0 per-column Zstd containers
/// with dictionary encoding, typed float64 numeric columns, and numeric min/max zone maps.
/// </summary>
internal sealed class SegmentBuilder
{
    private readonly string[] _attrs;
    private readonly bool _decimalComma;
    private readonly ByteWriter _ts = new(8 * 1024);
    private readonly ByteWriter _line = new(4 * 1024);
    private readonly ByteWriter _flags = new(1024);
    private readonly ByteWriter _rawLens = new(2 * 1024);
    private readonly ByteWriter _raw = new(256 * 1024);
    private readonly ByteWriter[] _attrCols;
    private readonly ColAcc[] _colAcc;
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

    public SegmentBuilder(string[] attrs, bool decimalComma = false)
    {
        _decimalComma = decimalComma;
        _attrs = attrs;
        _attrCols = new ByteWriter[attrs.Length];
        _colAcc = new ColAcc[attrs.Length];
        _sets = new List<byte[]?>?[attrs.Length];
        for (int a = 0; a < attrs.Length; a++)
        {
            _attrCols[a] = new ByteWriter(16 * 1024);
            _colAcc[a] = new ColAcc();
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

        Span<byte> canonical = stackalloc byte[32];
        for (int a = 0; a < _attrs.Length; a++)
        {
            byte tag = values[a].Tag;
            ReadOnlySpan<byte> v = values[a].Bytes;
            ByteWriter col = _attrCols[a];
            ColAcc acc = _colAcc[a];
            if (tag == SegmentFormat.TagNull)
            {
                col.Byte(SegmentFormat.TagNull);
                if (_sets[a] is { } nullSet) Track(a, nullSet, default, tag);
                continue;
            }
            col.Byte(tag);
            col.Str(v);
            if (_sets[a] is { } set) Track(a, set, v, tag);

            if (tag == SegmentFormat.TagJson)
            {
                if (SegmentFormat.TryNumber(v, false, out double jnum))
                {
                    acc.AddJsonNumeric(pos, jnum);
                    if (hasTime) AddMinuteNum(a, minute, jnum, ts, pos);
                }
                else
                {
                    acc.AddJson();
                }
                continue;
            }

            if (SegmentFormat.TryNumber(v, _decimalComma, out double number))
            {
                bool lossless = number.TryFormat(canonical, out int written, default, CultureInfo.InvariantCulture)
                    && v.SequenceEqual(canonical[..written]);
                acc.AddNumeric(pos, number, lossless, v);
                if (hasTime) AddMinuteNum(a, minute, number, ts, pos);
            }
            else
            {
                acc.AddString(pos, v);
            }
        }
    }

    private void AddMinuteNum(int a, long minute, double number, long ts, int pos)
    {
        var key = (a, minute);
        if (!_numbers.TryGetValue(key, out NumberAcc? acc))
        {
            acc = new NumberAcc { Min = number, Max = number, FirstTs = ts, FirstPos = pos, First = number, LastTs = ts, LastPos = pos, Last = number };
            _numbers[key] = acc;
        }
        acc.Add(number, ts, pos);
    }

    private void Track(int a, List<byte[]?> set, ReadOnlySpan<byte> value, byte tag)
    {
        bool isNull = tag == SegmentFormat.TagNull;
        foreach (byte[]? known in set)
        {
            if (isNull ? known is null : known is not null && value.SequenceEqual(known)) return;
        }
        if (tag == SegmentFormat.TagJson || set.Count >= SegmentFormat.MaxValueSet)
        {
            _sets[a] = null;
            return;
        }
        set.Add(isNull ? null : value.ToArray());
    }

    /// <summary>The segment so far, encoded as FC2\0; then starts over for the same attributes.</summary>
    public SegmentMeta Finish(string terminal, string archive, string innerArchive, string file, int level = 1)
    {
        int n = Count;
        byte[] timeBytes = [];
        if (_timed > 0)
        {
            var tw = new ByteWriter((n + 7) / 8 + _ts.Length);
            byte bits = 0;
            for (int i = 0; i < n; i++)
            {
                if (_hasTime[i]) bits |= (byte)(1 << (i & 7));
                if ((i & 7) == 7 || i == n - 1)
                {
                    tw.Byte(bits);
                    bits = 0;
                }
            }
            tw.Bytes(_ts.Span);
            timeBytes = tw.ToArray();
        }
        var mw = new ByteWriter(_line.Length + _flags.Length);
        mw.Bytes(_line.Span);
        mw.Bytes(_flags.Span);
        byte[] metaBytes = mw.ToArray();

        var rw = new ByteWriter(_rawLens.Length + _raw.Length);
        rw.Bytes(_rawLens.Span);
        rw.Bytes(_raw.Span);
        byte[] rawBytes = rw.ToArray();

        var attrCols = new (byte Kind, byte[] Bytes, double Min, double Max)[_attrs.Length];
        int totalRaw = timeBytes.Length + metaBytes.Length + rawBytes.Length;
        for (int a = 0; a < _attrs.Length; a++)
        {
            attrCols[a] = _colAcc[a].Build(n, _attrCols[a].Span);
            totalRaw += attrCols[a].Bytes.Length;
        }
        if (totalRaw < 1) totalRaw = 1;

        var header = new ByteWriter(64 + _attrs.Length * 32);
        header.Bytes(SegmentFormat.Fc2Magic);
        header.Var((ulong)n);
        header.Var((ulong)_attrs.Length);
        header.Byte((byte)((_timed > 0 ? 1 : 0) | (_decimalComma ? 2 : 0)));

        var payload = new ByteWriter(Math.Max(256, totalRaw / 2));
        void WriteSec(ReadOnlySpan<byte> sec)
        {
            if (sec.IsEmpty)
            {
                header.U32(0);
                header.U32(0);
                header.U32(0);
                return;
            }
            uint off = (uint)payload.Length;
            byte[] comp = Zstd.Compress(sec, level);
            payload.Bytes(comp);
            header.U32(off);
            header.U32((uint)comp.Length);
            header.U32((uint)sec.Length);
        }

        WriteSec(timeBytes);
        WriteSec(metaBytes);
        WriteSec(rawBytes);
        for (int a = 0; a < _attrs.Length; a++)
        {
            header.Byte(attrCols[a].Kind);
            WriteSec(attrCols[a].Bytes);
            if (attrCols[a].Kind is SegmentFormat.ColFloat64 or SegmentFormat.ColFloat64WithText)
            {
                header.F64(attrCols[a].Min);
                header.F64(attrCols[a].Max);
            }
        }

        var blob = new byte[header.Length + payload.Length];
        header.Span.CopyTo(blob);
        payload.Span.CopyTo(blob.AsSpan(header.Length));

        var meta = new SegmentMeta
        {
            Terminal = terminal,
            Archive = archive,
            InnerArchive = innerArchive,
            File = file,
            Rows = n,
            TimedRows = _timed,
            TsMin = _timed > 0 ? _tsMin : 0,
            TsMax = _timed > 0 ? _tsMax : 0,
            Attrs = _attrs,
            ValueSets = [.. _sets.Select(s => s?.Select(b => b is null ? null : System.Text.Encoding.UTF8.GetString(b)).ToList())],
            Minutes = [.. _minutes.OrderBy(m => m.Key).Select(m => (m.Key, m.Value))],
            Numbers = [.. _numbers.OrderBy(x => x.Key.Attr).ThenBy(x => x.Key.Minute).Select(x => x.Value.ToStat(x.Key.Attr, x.Key.Minute))],
            RawLength = totalRaw,
            Data = blob,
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
            _colAcc[a].Clear();
            _sets[a] = [];
        }
        _prevTs = 0;
        _prevLine = 0;
        _day = long.MinValue;
        _tsMin = long.MaxValue;
        _tsMax = long.MinValue;
        _timed = 0;
    }

    private sealed class ColAcc
    {
        private readonly List<byte[]> _dict = [];
        private readonly Dictionary<int, List<int>> _dictBuckets = [];
        private readonly ushort[] _codes = new ushort[SegmentFormat.MaxRows];
        private readonly byte[] _numBits = new byte[(SegmentFormat.MaxRows + 7) / 8];
        private readonly double[] _numVals = new double[SegmentFormat.MaxRows];
        private int _numCount;
        private bool _allStrings = true;
        private bool _allNumeric = true;
        private bool _losslessFloat = true;
        private bool _dictOverflow;
        private double _min = double.MaxValue, _max = double.MinValue;

        public void AddJson()
        {
            _allStrings = false;
            _allNumeric = false;
            _losslessFloat = false;
            _dictOverflow = true;
        }

        public void AddJsonNumeric(int pos, double number)
        {
            _allStrings = false;
            _dictOverflow = true;
            _losslessFloat = false; // Must preserve TagJson in text tail for AttrsJson exact fidelity.
            if (_allNumeric)
            {
                _numBits[pos >> 3] |= (byte)(1 << (pos & 7));
                _numVals[_numCount++] = number;
                if (number < _min) _min = number;
                if (number > _max) _max = number;
            }
        }

        public void AddNumeric(int pos, double number, bool lossless, ReadOnlySpan<byte> bytes)
        {
            if (_allNumeric)
            {
                _numBits[pos >> 3] |= (byte)(1 << (pos & 7));
                _numVals[_numCount++] = number;
                if (number < _min) _min = number;
                if (number > _max) _max = number;
                if (!lossless) _losslessFloat = false;
            }
            if (!_dictOverflow && _allStrings) TrackDict(pos, bytes);
        }

        public void AddString(int pos, ReadOnlySpan<byte> bytes)
        {
            _allNumeric = false;
            _losslessFloat = false;
            if (!_dictOverflow && _allStrings) TrackDict(pos, bytes);
        }

        private void TrackDict(int pos, ReadOnlySpan<byte> bytes)
        {
            int h = HashBytes(bytes);
            if (_dictBuckets.TryGetValue(h, out List<int>? list))
            {
                for (int k = 0; k < list.Count; k++)
                {
                    int id = list[k];
                    if (bytes.SequenceEqual(_dict[id])) { _codes[pos] = (ushort)(id + 1); return; }
                }
            }
            if (_dict.Count >= SegmentFormat.MaxDictEntries) { _dictOverflow = true; return; }
            int newId = _dict.Count;
            _dict.Add(bytes.ToArray());
            if (list is null) _dictBuckets[h] = list = new List<int>(1);
            list.Add(newId);
            _codes[pos] = (ushort)(newId + 1);
        }

        public (byte Kind, byte[] Bytes, double Min, double Max) Build(int n, ReadOnlySpan<byte> standardBytes)
        {
            if (_allNumeric && _numCount > 0)
            {
                int bitLen = (n + 7) / 8;
                int numLen = bitLen + _numCount * 8;
                if (_losslessFloat)
                {
                    byte[] buf = new byte[numLen];
                    _numBits.AsSpan(0, bitLen).CopyTo(buf);
                    Span<byte> dst = buf.AsSpan(bitLen);
                    for (int i = 0; i < _numCount; i++) BinaryPrimitives.WriteDoubleLittleEndian(dst.Slice(i * 8, 8), _numVals[i]);
                    return (SegmentFormat.ColFloat64, buf, _min, _max);
                }
                else
                {
                    byte[] buf = new byte[4 + numLen + standardBytes.Length];
                    BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)numLen);
                    _numBits.AsSpan(0, bitLen).CopyTo(buf.AsSpan(4));
                    Span<byte> dst = buf.AsSpan(4 + bitLen);
                    for (int i = 0; i < _numCount; i++) BinaryPrimitives.WriteDoubleLittleEndian(dst.Slice(i * 8, 8), _numVals[i]);
                    standardBytes.CopyTo(buf.AsSpan(4 + numLen));
                    return (SegmentFormat.ColFloat64WithText, buf, _min, _max);
                }
            }
            if (_allStrings && !_dictOverflow)
            {
                int dictCount = _dict.Count;
                var w = new ByteWriter(64 + dictCount * 24 + n * (dictCount <= 255 ? 1 : 2));
                w.Var((ulong)dictCount);
                for (int d = 0; d < dictCount; d++) w.Str(_dict[d]);
                if (dictCount <= 255)
                {
                    for (int i = 0; i < n; i++) w.Byte((byte)_codes[i]);
                }
                else
                {
                    byte[] tmp = new byte[n * 2];
                    for (int i = 0; i < n; i++) BinaryPrimitives.WriteUInt16LittleEndian(tmp.AsSpan(i * 2, 2), _codes[i]);
                    w.Bytes(tmp);
                }
                return (SegmentFormat.ColDictString, w.ToArray(), 0, 0);
            }
            return (SegmentFormat.ColStandard, standardBytes.ToArray(), 0, 0);
        }

        public void Clear()
        {
            _dict.Clear();
            _dictBuckets.Clear();
            Array.Clear(_codes);
            Array.Clear(_numBits);
            _numCount = 0;
            _allStrings = true;
            _allNumeric = true;
            _losslessFloat = true;
            _dictOverflow = false;
            _min = double.MaxValue;
            _max = double.MinValue;
        }

        private static int HashBytes(ReadOnlySpan<byte> bytes)
        {
            var hc = new HashCode();
            hc.AddBytes(bytes);
            return hc.ToHashCode();
        }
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

