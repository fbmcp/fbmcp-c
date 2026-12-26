// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>
/// Row search over many month partitions (docs/performance/row-search.md). The search reads the partitions in windows of
/// SegmentQuery.WindowPartitions months, so a history longer than one window must still page in order, once per row.
/// </summary>
public class RowSearchWindowTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private const int Days = 70;
    private const int StepDays = 11; // 70 rows over 25 months: three windows.
    private static readonly DateTimeOffset Start = new(2024, 1, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Paging_across_month_windows_keeps_newest_first_and_counts_every_row_once()
    {
        const string workflow = "wf-row-windows";
        const string agent = "win-a";
        await Helpers.CreateWorkflow(api, workflow);
        using HttpClient a = await api.IngestClient(agent, workflow);

        string runId = Ids.NewUlid(DateTimeOffset.UtcNow);
        var rows = new List<JsonObject>
        {
            // One row without a time: the search lists those before the timed rows.
            Rows.Detail(agent, runId, "untimed", line: 1, ts: null),
        };
        for (int i = 0; i < Days; i++)
        {
            DateTimeOffset when = Start.AddDays(i * StepDays);
            JsonObject row = Rows.Detail(agent, runId, $"day-{i:000}", line: i + 2, ts: when.ToUnixTimeMilliseconds() * 1_000_000L);
            row["event_date"] = when.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            row["event_time"] = when.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
            row["workflow"] = workflow;
            rows.Add(row);
        }
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, rows.ToArray()))).StatusCode);

        // The expected order: the untimed row, then the days newest first.
        var expected = new List<string> { "untimed" };
        expected.AddRange(Enumerable.Range(0, Days).Reverse().Select(i => $"day-{i:000}"));

        using HttpClient viewer = api.PortalClient("viewer");
        var seen = new List<string>();
        int total = -1;
        for (int page = 1; page <= 20; page++)
        {
            JsonObject body = (await viewer.GetFromJsonAsync<JsonObject>(
                $"/api/v1/rows?runId={runId}&Page={page}&PageSize=10"))!;
            total = body["total"]!.GetValue<int>();
            JsonArray items = body["items"]!.AsArray();
            if (items.Count == 0) break;
            seen.AddRange(items.Select(i => i!["raw"]!.GetValue<string>()));
        }

        Assert.Equal(expected.Count, total);
        Assert.Equal(expected, seen);

        // A range that starts and ends inside a month still reads those months, and only the days asked for.
        DateTimeOffset from = Start.AddDays(3 * StepDays), to = Start.AddDays(20 * StepDays);
        Assert.NotEqual(1, from.Day);
        JsonObject part = (await viewer.GetFromJsonAsync<JsonObject>(
            $"/api/v1/rows?runId={runId}&from={from:yyyy-MM-ddTHH:mm:ssZ}&to={to:yyyy-MM-ddTHH:mm:ssZ}&PageSize=50"))!;
        Assert.Equal(17, part["total"]!.GetValue<int>());
        Assert.Equal(Enumerable.Range(3, 17).Reverse().Select(i => $"day-{i:000}"),
            part["items"]!.AsArray().Select(i => i!["raw"]!.GetValue<string>()));
    }
}
