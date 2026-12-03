// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Fbmcp.Api.Core.Segments;

namespace Fbmcp.Api.Operator;

/// <summary>
/// Chart answers (histograms, series) until new rows arrive (docs/performance/chart-rollups.md). The ETag is the store's version and
/// the query, so a live page that asks again gets 304 Not Modified, and the same question from another page is
/// answered from memory instead of from the rows.
/// </summary>
internal sealed class ChartCache(SegmentCatalog catalog)
{
    private const int MaxEntries = 512;
    private readonly ConcurrentDictionary<string, object> _answers = new(StringComparer.Ordinal);
    private long _version = -1;

    public string ETag(HttpRequest request)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(request.Path + request.QueryString));
        return $"\"{catalog.Version:x}-{Convert.ToHexStringLower(hash.AsSpan(0, 8))}\"";
    }

    /// <summary>True when the client already holds this answer.</summary>
    public static bool NotModified(HttpContext http, string etag)
    {
        http.Response.Headers.ETag = etag;
        // Browsers must ask again every time; the ETag makes asking cheap.
        http.Response.Headers.CacheControl = "no-cache";
        return http.Request.Headers.IfNoneMatch.Contains(etag);
    }

    public async Task<T> GetAsync<T>(string etag, Func<Task<T>> load)
        where T : class
    {
        long version = catalog.Version;
        if (Interlocked.Exchange(ref _version, version) != version || _answers.Count > MaxEntries) _answers.Clear();
        if (_answers.TryGetValue(etag, out object? hit) && hit is T answer) return answer;
        T value = await load();
        _answers[etag] = value;
        return value;
    }
}
