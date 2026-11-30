// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Fbmcp.Api.Core;

/// <summary>Id formats of the contract and of fbmcp-c.</summary>
internal static partial class Ids
{
    private const string Crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static bool IsWorkflowId(string? id) => id is not null && WorkflowIdPattern().IsMatch(id);

    /// <summary>The instanceId: 1-128 letters, digits, ".", "_", "-".</summary>
    public static bool IsAgentId(string? id) => id is not null && AgentIdPattern().IsMatch(id);

    public static bool IsUlid(string? id) => id is not null && UlidPattern().IsMatch(id);

    public static bool IsWorkId(string? id) => !string.IsNullOrEmpty(id) && id.Length <= 128;

    /// <summary>A new ULID: 48 bits of milliseconds, 80 random bits, Crockford base32.</summary>
    public static string NewUlid(DateTimeOffset now)
    {
        Span<byte> bytes = stackalloc byte[16];
        long ms = now.ToUnixTimeMilliseconds();
        for (int i = 5; i >= 0; i--)
        {
            bytes[i] = (byte)(ms & 0xFF);
            ms >>= 8;
        }
        RandomNumberGenerator.Fill(bytes[6..]);
        UInt128 value = 0;
        foreach (byte b in bytes)
        {
            value = (value << 8) | b;
        }
        Span<char> chars = stackalloc char[26];
        for (int i = 25; i >= 0; i--)
        {
            chars[i] = Crockford[(int)(value & 31)];
            value >>= 5;
        }
        return new string(chars);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")] private static partial Regex WorkflowIdPattern();
    [GeneratedRegex("^[A-Za-z0-9._-]{1,128}$")] private static partial Regex AgentIdPattern();
    [GeneratedRegex("^[0-9A-HJKMNP-TV-Z]{26}$")] private static partial Regex UlidPattern();
}

/// <summary>ETags of workflow revisions: "&lt;workflowId&gt;.&lt;revision&gt;", quoted and strong.</summary>
internal static class ETags
{
    public static string For(string workflowId, long revision) =>
        "\"" + workflowId + "." + revision.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"";

    /// <summary>True when an If-Match header value names this ETag (one tag, or a list).</summary>
    public static bool Matches(string? header, string etag)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }
        foreach (string part in header.Split(','))
        {
            string tag = part.Trim();
            if (tag.StartsWith("W/", StringComparison.Ordinal))
            {
                continue; // If-Match needs a strong comparison.
            }
            if (tag == etag)
            {
                return true;
            }
        }
        return false;
    }
}
