// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Runtime.InteropServices;

namespace Fbmcp.Api.Core.Segments;

/// <summary>
/// The system's libzstd (docs/performance/segment-storage.md). Segments are compressed by the agent and only decompressed here
/// on reads; rows that arrive as JSON are compressed here.
/// </summary>
internal static unsafe partial class Zstd
{
    private const string Library = "zstd";

    static Zstd() => NativeLibrary.SetDllImportResolver(typeof(Zstd).Assembly, Resolve);

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Library) return IntPtr.Zero;
        // Runtime packages ship only the versioned name; Homebrew keeps it outside the default search path.
        foreach (string candidate in new[] { "libzstd.so.1", "libzstd.so", "libzstd.1.dylib", "/opt/homebrew/lib/libzstd.1.dylib", "/usr/local/lib/libzstd.1.dylib", "libzstd.dll", "zstd.dll" })
        {
            if (NativeLibrary.TryLoad(candidate, assembly, path, out IntPtr handle)) return handle;
        }
        return IntPtr.Zero;
    }

    [LibraryImport(Library, EntryPoint = "ZSTD_compressBound")]
    private static partial nuint CompressBound(nuint srcSize);

    [LibraryImport(Library, EntryPoint = "ZSTD_compress")]
    private static partial nuint CompressNative(byte* dst, nuint dstCapacity, byte* src, nuint srcSize, int level);

    [LibraryImport(Library, EntryPoint = "ZSTD_decompress")]
    private static partial nuint DecompressNative(byte* dst, nuint dstCapacity, byte* src, nuint srcSize);

    [LibraryImport(Library, EntryPoint = "ZSTD_isError")]
    private static partial uint IsError(nuint code);

    /// <summary>Compresses <paramref name="source"/> into a new array.</summary>
    public static byte[] Compress(ReadOnlySpan<byte> source, int level = 1)
    {
        nuint bound = CompressBound((nuint)source.Length);
        byte[] dst = new byte[(int)bound];
        nuint n;
        fixed (byte* s = source)
        fixed (byte* d = dst)
        {
            n = CompressNative(d, bound, s, (nuint)source.Length, level);
        }
        if (IsError(n) != 0) throw new InvalidDataException("zstd could not compress the segment.");
        Array.Resize(ref dst, (int)n);
        return dst;
    }

    /// <summary>Decompresses into <paramref name="destination"/>, which must be exactly the original size.</summary>
    public static void Decompress(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        nuint n;
        fixed (byte* s = source)
        fixed (byte* d = destination)
        {
            n = DecompressNative(d, (nuint)destination.Length, s, (nuint)source.Length);
        }
        if (IsError(n) != 0 || n != (nuint)destination.Length)
        {
            throw new InvalidDataException("A segment does not decompress to its stated size.");
        }
    }
}
