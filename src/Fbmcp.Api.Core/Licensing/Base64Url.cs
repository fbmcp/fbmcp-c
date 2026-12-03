// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Api.Core.Licensing;

/// <summary>Strict RFC 4648 §5 unpadded base64url decoder.</summary>
internal static class Base64Url
{
    public static bool TryDecode(ReadOnlySpan<char> encoded, out byte[] bytes)
    {
        bytes = [];
        if (encoded.IsEmpty || encoded.Length % 4 == 1)
        {
            return false;
        }

        Span<char> padded = encoded.Length <= 2048
            ? stackalloc char[encoded.Length + 3]
            : new char[encoded.Length + 3];

        for (int i = 0; i < encoded.Length; i++)
        {
            char c = encoded[i];
            if (c is '+' or '/' or '=' || char.IsWhiteSpace(c))
            {
                return false;
            }
            padded[i] = c switch
            {
                '-' => '+',
                '_' => '/',
                _ => c,
            };
        }

        int padCount = (4 - (encoded.Length % 4)) % 4;
        for (int i = 0; i < padCount; i++)
        {
            padded[encoded.Length + i] = '=';
        }

        int totalLen = encoded.Length + padCount;
        byte[] buffer = new byte[(totalLen / 4) * 3];
        if (!Convert.TryFromBase64Chars(padded[..totalLen], buffer, out int written))
        {
            return false;
        }

        bytes = buffer.AsSpan(0, written).ToArray();
        return true;
    }
}
