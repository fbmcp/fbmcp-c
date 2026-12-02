// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace Fbmcp.Api.Core.Segments;

/// <summary>A growing byte buffer with LEB128 varints, the segment format's only integer encoding besides fixed u32 and f64.</summary>
internal sealed class ByteWriter(int capacity = 4096)
{
    private byte[] _buf = new byte[Math.Max(16, capacity)];

    public int Length { get; private set; }

    public ReadOnlySpan<byte> Span => _buf.AsSpan(0, Length);

    public void Clear() => Length = 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Ensure(int more)
    {
        if (Length + more > _buf.Length) Grow(more);
    }

    private void Grow(int more) => Array.Resize(ref _buf, Math.Max(_buf.Length * 2, Length + more));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Byte(byte b)
    {
        Ensure(1);
        _buf[Length++] = b;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Var(ulong v)
    {
        Ensure(10);
        byte[] b = _buf;
        int i = Length;
        while (v >= 0x80)
        {
            b[i++] = (byte)(v | 0x80);
            v >>= 7;
        }
        b[i++] = (byte)v;
        Length = i;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Zig(long v) => Var((ulong)((v << 1) ^ (v >> 63)));

    public void U32(uint v)
    {
        Ensure(4);
        BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(Length), v);
        Length += 4;
    }

    /// <summary>Reserves a u32 to be filled later with <see cref="PatchU32"/>; returns its position.</summary>
    public int ReserveU32()
    {
        Ensure(4);
        int at = Length;
        Length += 4;
        return at;
    }

    public void PatchU32(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(_buf.AsSpan(at), v);

    public void F64(double v)
    {
        Ensure(8);
        BinaryPrimitives.WriteDoubleLittleEndian(_buf.AsSpan(Length), v);
        Length += 8;
    }

    public void Bytes(ReadOnlySpan<byte> s)
    {
        Ensure(s.Length);
        s.CopyTo(_buf.AsSpan(Length));
        Length += s.Length;
    }

    /// <summary>A varint length, then the bytes.</summary>
    public void Str(ReadOnlySpan<byte> s)
    {
        Var((ulong)s.Length);
        Bytes(s);
    }

    public void Str(string s)
    {
        int max = Encoding.UTF8.GetMaxByteCount(s.Length);
        Ensure(max + 10);
        int n = Encoding.UTF8.GetByteCount(s);
        Var((ulong)n);
        Encoding.UTF8.GetBytes(s, _buf.AsSpan(Length));
        Length += n;
    }

    public byte[] ToArray() => Span.ToArray();
}

/// <summary>Reads what <see cref="ByteWriter"/> wrote. Throws <see cref="InvalidDataException"/> past the end.</summary>
internal ref struct ByteReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;

    public int Position { get; set; }

    public readonly bool End => Position >= _data.Length;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong Var()
    {
        ulong v = 0;
        int shift = 0;
        ReadOnlySpan<byte> d = _data;
        int i = Position;
        while (true)
        {
            if ((uint)i >= (uint)d.Length || shift > 63) throw Bad();
            byte b = d[i++];
            v |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) break;
            shift += 7;
        }
        Position = i;
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long Zig()
    {
        ulong u = Var();
        return (long)(u >> 1) ^ -(long)(u & 1);
    }

    public int Int(int max)
    {
        ulong v = Var();
        if (v > (ulong)max) throw Bad();
        return (int)v;
    }

    public byte Byte()
    {
        if (Position >= _data.Length) throw Bad();
        return _data[Position++];
    }

    public uint U32()
    {
        if (Position + 4 > _data.Length) throw Bad();
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(_data[Position..]);
        Position += 4;
        return v;
    }

    public double F64()
    {
        if (Position + 8 > _data.Length) throw Bad();
        double v = BinaryPrimitives.ReadDoubleLittleEndian(_data[Position..]);
        Position += 8;
        return v;
    }

    public ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || Position + n > _data.Length) throw Bad();
        ReadOnlySpan<byte> s = _data.Slice(Position, n);
        Position += n;
        return s;
    }

    /// <summary>The start and length of the next length-prefixed string, without reading it.</summary>
    public (int Start, int Length) StrRange()
    {
        int n = Int(int.MaxValue);
        int start = Position;
        Take(n);
        return (start, n);
    }

    public string Str() => Encoding.UTF8.GetString(Take(Int(int.MaxValue)));

    public static InvalidDataException Bad() => new("The segment data is truncated or malformed.");
}
