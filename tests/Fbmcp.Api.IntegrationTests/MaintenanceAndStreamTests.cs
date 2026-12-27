// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Maintenance;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fbmcp.Api.IntegrationTests;

public class MaintenanceAndStreamTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Ingest_creates_one_partition_for_the_month_of_an_event_day()
    {
        using HttpClient a = await api.IngestClient("part-a");
        string runId = Ids.NewUlid(DateTimeOffset.UtcNow);
        const long March3 = 1551571200000000000; // 2019-03-03T00:00:00Z
        Assert.Equal(System.Net.HttpStatusCode.NoContent,
            (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, Rows.Detail("part-a", runId, "old line", ts: March3)))).StatusCode);
        List<string> names = await api.WithDb(db => db.Database.SqlQueryRaw<string>(
            "SELECT relname AS \"Value\" FROM pg_class WHERE relname ~ '^row_segments_p201903[0-9]*$' ORDER BY 1").ToListAsync());
        Assert.Equal(["row_segments_p201903"], names);
        Assert.Equal(1, await api.WithDb(db => Helpers.StoredRows(db, runId)));
    }

    [Fact]
    public async Task Retention_deletes_old_events_and_audit_copies_but_keeps_results()
    {
        using HttpClient a = await api.IngestClient("ret-a");
        string runId = Ids.NewUlid(DateTimeOffset.UtcNow);
        await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, Rows.Detail("ret-a", runId, "old line")));
        await a.PostAsJsonAsync("/audit/batches", new
        {
            agentId = "ret-a",
            entries = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "TestData", "audit", "fbmcp-w-trail.ndjson"))
                .Take(2).Select(l => JsonNode.Parse(l)),
        });
        await api.WithDb(db => db.Database.ExecuteSqlAsync($"""
            INSERT INTO run_events (run_id, seq, type, time, data, received_at)
            VALUES ({runId}, 1, 'run.started', now(), {"{}"}::jsonb, now() - interval '100 days')
            """));
        await api.WithDb(db => db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE audit_entries DISABLE TRIGGER tr_audit_entries_append_only; " +
            "UPDATE audit_entries SET received_at = now() - interval '400 days' WHERE agent_id = 'ret-a'; " +
            "ALTER TABLE audit_entries ENABLE TRIGGER tr_audit_entries_append_only;"));

        RetentionReport r = await api.WithScope(sp => ActivatorUtilities.CreateInstance<RetentionService>(sp,
            Microsoft.Extensions.Options.Options.Create(new RetentionOptions { RunEventsDays = 90, AuditDays = 365 })).RunAsync(default));
        Assert.True(r.RunEvents >= 1);
        Assert.Equal(2, r.AuditEntries);
        Assert.Equal(0, await api.WithDb(db => db.RunEvents.CountAsync(e => e.RunId == runId)));
        Assert.Equal(1, await api.WithDb(db => Helpers.StoredRows(db, runId)));
        Assert.Equal(2, await api.WithDb(db => db.AuditChains.Where(c => c.AgentId == "ret-a").Select(c => c.VerifiedThroughSeq).FirstAsync()));
    }

    [Fact]
    public async Task Retention_drops_old_months_whole_and_only_the_old_days_of_the_month_it_cuts()
    {
        using HttpClient a = await api.IngestClient("cut-a");
        string runId = Ids.NewUlid(DateTimeOffset.UtcNow);
        JsonObject On(string raw, int line, DateTimeOffset? when)
        {
            JsonObject row = Rows.Detail("cut-a", runId, raw, line: line, ts: when?.ToUnixTimeMilliseconds() * 1_000_000L);
            row["event_date"] = when?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            row["event_time"] = when?.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
            return row;
        }
        static DateTimeOffset Day(int month, int day) => new(2015, month, day, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0,
            On("january", 2, Day(1, 31)), On("march 14", 3, Day(3, 14)), On("march 15", 4, Day(3, 15)),
            On("april", 5, Day(4, 1))))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NoContent,
            (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(1, On("untimed", 1, null)))).StatusCode);

        IReadOnlyList<string> dropped = await api.WithScope(sp => sp.GetRequiredService<PartitionService>()
            .DropBeforeAsync(new DateTimeOffset(2015, 3, 15, 8, 0, 0, TimeSpan.Zero), default));

        Assert.Equal(["row_segments_p201501"], dropped);
        List<DateOnly> left = await api.WithDb(db => db.Database.SqlQuery<DateOnly>(
            $"""SELECT event_day AS "Value" FROM row_segments WHERE run_id = {runId} ORDER BY 1""").ToListAsync());
        Assert.Equal([new DateOnly(1970, 1, 1), new DateOnly(2015, 3, 15), new DateOnly(2015, 4, 1)], left);
        // A late row of a dropped month gets its partition again.
        Assert.Equal(System.Net.HttpStatusCode.NoContent,
            (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(2, On("late", 6, Day(1, 31))))).StatusCode);
    }

    [Fact]
    public async Task The_run_stream_resumes_after_the_last_event_id_and_ends_with_the_result()
    {
        using HttpClient a = await api.AgentClient("sse-a");
        await Helpers.CreateWorkflow(api, "wf-sse");
        await Helpers.Register(a, "sse-a", "s", "wf-sse");
        string workId = (await Helpers.CreateWork(api.PortalClient("operator"), "wf-sse"))["workId"].S();
        await Helpers.Poll(a, "sse-a");
        await Helpers.Claim(a, "sse-a", workId);
        string runId = Ids.NewUlid(DateTimeOffset.UtcNow);
        await a.PostAsJsonAsync($"/runs/{runId}/events", new
        {
            agentId = "sse-a",
            workId,
            events = new object[]
            {
                new { seq = 1, type = "run.started", time = DateTimeOffset.UtcNow, data = new { } },
                new { seq = 2, type = "stage.started", time = DateTimeOffset.UtcNow, data = new { } },
                new { seq = 3, type = "run.result", time = DateTimeOffset.UtcNow, data = new { status = "succeeded" } },
            },
        });

        using HttpClient v = api.PortalClient("viewer");
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/stream/runs/{runId}");
        req.Headers.Add("Last-Event-ID", "1");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using HttpResponseMessage r = await v.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal("text/event-stream", r.Content.Headers.ContentType!.MediaType);
        string body = await r.Content.ReadAsStringAsync(cts.Token); // Ends because the stream ends after run.result.
        Assert.DoesNotContain("id: 1\n", body, StringComparison.Ordinal);
        Assert.Contains("id: 2", body, StringComparison.Ordinal);
        Assert.Contains("id: 3", body, StringComparison.Ordinal);
        Assert.Contains("event: run-event", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_alert_stream_sends_every_alert_of_one_moment()
    {
        DateTimeOffset start = DateTimeOffset.UtcNow.AddMinutes(-1);
        DateTimeOffset moment = start.AddSeconds(30);
        await api.WithDb(async db =>
        {
            db.AlertInstances.AddRange(Enumerable.Range(0, 1200).Select(i => new AlertInstance
            {
                Id = Ids.NewUlid(DateTimeOffset.UtcNow),
                Fingerprint = $"stream-{i}",
                Workspace = "stream",
                Kind = "test",
                SignalKey = "test",
                Title = $"stream-{i}",
                FirstSeenAt = moment,
                LastEvaluatedAt = moment,
                UpdatedAt = i < 300 ? moment.AddSeconds(-1) : moment,
            }));
            return await db.SaveChangesAsync();
        });

        // The first reader breaks off in the middle of that moment; the second goes on from the last id it got.
        (HashSet<string> first, string id) = await ReadAlerts(start.ToString("O", System.Globalization.CultureInfo.InvariantCulture), 700);
        (HashSet<string> second, _) = await ReadAlerts(id, 900);
        Assert.Equal(1200, first.Union(second).Count());
    }

    /// <summary>Reads until <paramref name="count"/> alerts came, each of them once. Returns the last id too.</summary>
    private async Task<(HashSet<string> Seen, string LastId)> ReadAlerts(string after, int count)
    {
        using HttpClient v = api.PortalClient("viewer");
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/stream/alerts");
        req.Headers.Add("Last-Event-ID", after);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using HttpResponseMessage r = await v.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        using var reader = new StreamReader(await r.Content.ReadAsStreamAsync(cts.Token));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string title = "", id = after;
        while (seen.Count < count && await reader.ReadLineAsync(cts.Token) is { } line)
        {
            if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                title = JsonNode.Parse(line[6..])!["title"]!.GetValue<string>();
            }
            else if (line.StartsWith("id: ", StringComparison.Ordinal))
            {
                id = line[4..];
            }
            else if (line.Length == 0 && title.StartsWith("stream-", StringComparison.Ordinal))
            {
                Assert.True(seen.Add(title), $"{title} was sent twice");
            }
        }
        return (seen, id);
    }
}
