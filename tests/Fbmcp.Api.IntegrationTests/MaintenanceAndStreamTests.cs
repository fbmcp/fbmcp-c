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
    public async Task Partitions_exist_for_today_and_the_next_two_months()
    {
        DateTime now = DateTime.UtcNow;
        var today = new DateTime(now.Year, now.Month, now.Day, 0, 0, 0, DateTimeKind.Utc);
        // The maintenance job creates the partitions one by one after startup, so wait for the last one.
        List<string> names = [];
        for (int i = 0; i < 100 && !names.Contains(PartitionService.Name(today.AddMonths(2))); i++)
        {
            if (i > 0)
            {
                await Task.Delay(100);
            }
            names = await api.WithDb(db => db.Database.SqlQueryRaw<string>(
                "SELECT relname AS \"Value\" FROM pg_class WHERE relname ~ '^report_rows_p[0-9]{{8}}$' ORDER BY 1").ToListAsync());
        }
        Assert.Contains(PartitionService.Name(today), names);
        Assert.Contains(PartitionService.Name(today.AddDays(1)), names);
        Assert.Contains(PartitionService.Name(today.AddMonths(2)), names);
    }

    [Fact]
    public async Task Retention_deletes_old_events_and_audit_copies_but_keeps_results()
    {
        using HttpClient a = await api.AgentClient("ret-a");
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
        Assert.Equal(1, await api.WithDb(db => db.ReportRows.CountAsync(x => x.RunId == runId)));
        Assert.Equal(2, await api.WithDb(db => db.AuditChains.Where(c => c.AgentId == "ret-a").Select(c => c.VerifiedThroughSeq).FirstAsync()));
    }

    [Fact]
    public async Task Old_row_partitions_are_dropped_whole()
    {
        await api.WithDb(db => db.Database.ExecuteSqlRawAsync(
            "CREATE TABLE report_rows_p20200131 PARTITION OF report_rows FOR VALUES FROM ('2020-01-31T00:00:00Z') TO ('2020-02-01T00:00:00Z');" +
            "CREATE TABLE report_rows_p20200201 PARTITION OF report_rows FOR VALUES FROM ('2020-02-01T00:00:00Z') TO ('2020-02-02T00:00:00Z')"));
        IReadOnlyList<string> dropped = await api.WithScope(sp => sp.GetRequiredService<PartitionService>()
            .DropBeforeAsync(new DateTimeOffset(2020, 3, 1, 0, 0, 0, TimeSpan.Zero), default));
        Assert.Equal(["report_rows_p20200131", "report_rows_p20200201"], dropped);
    }

    [Fact]
    public async Task The_run_stream_resumes_after_the_last_event_id_and_ends_with_the_result()
    {
        using HttpClient a = await api.AgentClient("sse-a");
        await Helpers.CreateWorkflow(a, "wf-sse");
        await Helpers.Register(a, "sse-a", "s", "wf-sse");
        string workId = (await Helpers.CreateWork(api.PortalClient("operator"), "wf-sse"))["workId"].S();
        await Helpers.Poll(a, "sse-a");
        await Helpers.Claim(a, "sse-a", workId);
        string runId = Ids.NewUlid(DateTimeOffset.UtcNow);
        await a.PostAsJsonAsync($"/runs/{runId}/events", new
        {
            agentId = "sse-a", workId,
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
}
