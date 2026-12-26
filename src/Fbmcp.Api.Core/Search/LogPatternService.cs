// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Data;

namespace Fbmcp.Api.Core.Search;

/// <summary>Samples matching log rows (and an optional prior baseline window) and groups them into Drain templates.</summary>
internal sealed class LogPatternService(RowSearchService search)
{
    public async Task<LogPatternResult> ClusterAsync(RowFilter filter, int maxClusters, int sampleLimit, CancellationToken ct)
    {
        int limit = Math.Clamp(sampleLimit, 50, 2000);
        (IReadOnlyList<ReportRow> currentRows, _) = await search.SearchAsync(filter, 1, limit, ct);
        if (currentRows.Count == 0) return new(0, []);

        List<PatternInputLine> current = [.. currentRows
            .Where(r => !string.IsNullOrWhiteSpace(r.Raw))
            .Select(r => new PatternInputLine(r.Ts, r.Raw!, r.Terminal))];

        List<PatternInputLine> baseline = [];
        if (filter.From is { } f && filter.To is { } t && t > f)
        {
            TimeSpan span = t - f;
            RowFilter baseFilter = filter with { From = f - span, To = f };
            (IReadOnlyList<ReportRow> baseRows, _) = await search.SearchAsync(baseFilter, 1, Math.Min(limit, 1000), ct);
            baseline = [.. baseRows
                .Where(r => !string.IsNullOrWhiteSpace(r.Raw))
                .Select(r => new PatternInputLine(r.Ts, r.Raw!, r.Terminal))];
        }

        return DrainClusterer.Cluster(current, baseline, Math.Clamp(maxClusters, 1, 100));
    }
}
