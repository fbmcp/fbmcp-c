// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.Core.Search;

/// <summary>Where a numeric value is read from: the workflow's own fields, or the parsed attributes.</summary>
internal enum SeriesSource
{
    Fields,
    Attrs,
}

/// <summary>
/// A numeric value over time, one entry per bucket. Empty buckets have a count of 0 and null values.
/// <c>First</c> and <c>Last</c> are the values of the bucket's earliest and latest row.
/// </summary>
internal sealed record RowSeries(
    DateTimeOffset Start, long BucketSeconds, int Buckets, long Total,
    long[] Counts, double?[] Min, double?[] Max, double?[] Avg, double?[] First, double?[] Last);

/// <summary>
/// A numeric field of the rows over time, reduced to a few numbers per bucket in the database (the M4
/// method: first, last, min and max per pixel column draw the same line as every row would). The portal
/// asks for about one bucket per pixel, so millions of rows become a few thousand numbers.
/// </summary>
internal sealed partial class RowSeriesService(FbmcpDbContext db)
{
    public const int MaxBuckets = 4000;

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,128}$")]
    public static partial Regex FieldName();

    public async Task<RowSeries> ReadAsync(RowFilter f, string field, SeriesSource source, int buckets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(f);
        if (!FieldName().IsMatch(field)) throw new ArgumentException("Not a field name.", nameof(field));
        DateTimeOffset from = f.From?.ToUniversalTime() ?? throw new ArgumentException("From is required.", nameof(f));
        DateTimeOffset to = f.To?.ToUniversalTime() ?? throw new ArgumentException("To is required.", nameof(f));

        long width = RowHistogramService.WidthFor(to - from, buckets);
        long widthNs = width * 1_000_000_000L;
        long fromNs = from.ToUnixTimeMilliseconds() * 1_000_000L;
        long startNs = (long)Math.Floor((double)fromNs / widthNs) * widthNs;
        long endNs = to.ToUnixTimeMilliseconds() * 1_000_000L;
        int n = (int)Math.Max(1, (endNs - startNs + widthNs - 1) / widthNs);

        string? text = string.IsNullOrEmpty(f.Text) ? null : "%" + RowSearchService.EscapeLike(f.Text) + "%";
        bool attrs = source == SeriesSource.Attrs;
        // Values may be JSON numbers or numeric text (parsed log attributes are text); anything else is skipped.
        // The casts give each optional filter a type when its value is null.
        List<Bucket> rows = await db.Database.SqlQuery<Bucket>($$"""
            WITH v AS (
                SELECT (r.event_ts - {{startNs}}) / {{widthNs}} AS b, r.event_ts, r.id,
                       (CASE WHEN {{attrs}} THEN r.attrs ELSE r.fields END) ->> {{field}} AS t
                FROM report_rows r
                WHERE r.ts >= {{from}} AND r.ts < {{to}} AND r.event_ts IS NOT NULL
                  AND ({{f.RunId}}::text IS NULL OR r.run_id = {{f.RunId}}::text)
                  AND ({{f.Workflow}}::text IS NULL OR r.workflow = {{f.Workflow}}::text)
                  AND ({{f.Terminal}}::text IS NULL OR r.terminal = {{f.Terminal}}::text)
                  AND ({{f.Archive}}::text IS NULL OR r.archive = {{f.Archive}}::text)
                  AND ({{f.File}}::text IS NULL OR r.file = {{f.File}}::text)
                  AND ({{text}}::text IS NULL OR r.raw ILIKE {{text}}::text ESCAPE '\')
                  AND ({{f.Attrs}}::jsonb IS NULL OR r.attrs @> {{f.Attrs}}::jsonb)
                  AND ({{f.Fields}}::jsonb IS NULL OR r.fields @> {{f.Fields}}::jsonb)
                  AND ({{f.HashFailed == true}} = false OR r.hash_ok = false)
            ), x AS (
                SELECT b, event_ts, id, t::double precision AS val FROM v
                WHERE t ~ '^\s*-?[0-9]+(\.[0-9]+)?([eE][-+]?[0-9]+)?\s*$'
            )
            SELECT b AS "B", count(*) AS "N", min(val) AS "Min", max(val) AS "Max", avg(val) AS "Avg",
                   (array_agg(val ORDER BY event_ts, id))[1] AS "First",
                   (array_agg(val ORDER BY event_ts DESC, id DESC))[1] AS "Last"
            FROM x GROUP BY b
            """).ToListAsync(ct);

        var counts = new long[n];
        var min = new double?[n];
        var max = new double?[n];
        var avg = new double?[n];
        var first = new double?[n];
        var last = new double?[n];
        foreach (Bucket r in rows)
        {
            if (r.B < 0 || r.B >= n) continue;
            int i = (int)r.B;
            (counts[i], min[i], max[i], avg[i], first[i], last[i]) = (r.N, r.Min, r.Max, r.Avg, r.First, r.Last);
        }
        return new RowSeries(DateTimeOffset.FromUnixTimeMilliseconds(startNs / 1_000_000L), width, n, counts.Sum(),
            counts, min, max, avg, first, last);
    }

    private sealed record Bucket(long B, long N, double? Min, double? Max, double? Avg, double? First, double? Last);
}
