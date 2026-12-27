// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Dedupe;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>Dedupe workflows: a row read again is stored once; a changed keyed row replaces its old version.</summary>
public class DedupeTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private static async Task<string> NewRun()
    {
        await Task.Delay(3); // ULIDs of one millisecond are not ordered.
        return Ids.NewUlid(DateTimeOffset.UtcNow);
    }

    private async Task Store(string id, JsonNode? key = null, Action<JsonObject>? more = null)
    {
        JsonObject config = Helpers.Workflow(id);
        config["schemaVersion"] = 10;
        config["report"]!["attributes"] = new JsonArray("student_id", "subject", "grade", "name");
        config["dataset"] = new JsonObject
        {
            ["shape"] = "records",
            ["dedupe"] = true,
            ["key"] = key,
            ["fields"] = new JsonObject { ["student_id"] = "id", ["subject"] = "dimension", ["grade"] = "measure", ["name"] = "personal" },
            ["subject"] = new JsonObject { ["field"] = "student_id", ["label"] = "Student" },
        };
        more?.Invoke(config);
        using HttpClient portal = api.PortalClient("operator");
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/workflows/{id}/config") { Content = JsonContent.Create(new { config }) };
        req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        Assert.Equal(HttpStatusCode.OK, (await portal.SendAsync(req)).StatusCode);
    }

    /// <summary>One export: (student, subject, grade) per row. Lines differ between reads, as in a new file.</summary>
    private static Task Read(HttpClient a, string agent, string workflow, string runId, long request, int lineBase,
        params (string Student, string Subject, double Grade)[] rows) => Read(a, agent, workflow, runId, request, lineBase, null, rows);

    /// <summary>As above; <paramref name="exportFile"/> names the file and sets the attribute derived from it.</summary>
    private static async Task Read(HttpClient a, string agent, string workflow, string runId, long request, int lineBase,
        string? exportFile, params (string Student, string Subject, double Grade)[] rows)
    {
        JsonObject[] detail = [.. rows.Select((r, i) =>
        {
            JsonObject row = Rows.Detail(agent, runId, $"{r.Student},{r.Subject},{r.Grade}", line: lineBase + i, attrs: new JsonObject
            {
                ["student_id"] = r.Student, ["subject"] = r.Subject, ["grade"] = r.Grade.ToString(System.Globalization.CultureInfo.InvariantCulture), ["name"] = "Ann",
            });
            row["workflow"] = workflow;
            row["msg"] = null;
            if (exportFile is not null)
            {
                row["file"] = exportFile;
                row["export_day"] = exportFile[..10];
                row["level"] = r.Grade >= 12 ? "pass" : "low";
            }
            return row;
        })];
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(request, detail))).StatusCode);
        // The agent's own totals are ignored: fbmcp-c counts the rows it keeps.
        JsonObject summary = Rows.Summary(agent, runId, "T42", 999);
        summary["workflow"] = workflow;
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/summaries", Rows.Batch(request, summary))).StatusCode);
    }

    private static async Task End(HttpClient a, string agent, string workflow, string runId, string status = "succeeded") =>
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/runs", new JsonObject
        {
            ["run_id"] = runId,
            ["instance"] = agent,
            ["workflow"] = workflow,
            ["status"] = status,
            ["started_at"] = DateTimeOffset.UtcNow.AddSeconds(-1),
            ["finished_at"] = DateTimeOffset.UtcNow,
        })).StatusCode);

    private Task<int> Dedupe(string workflow) =>
        api.WithScope(sp => sp.GetRequiredService<DedupeService>().ProcessWorkflowAsync(workflow, default));

    private async Task<long> RowTotal(string workflow)
    {
        using HttpClient viewer = api.PortalClient("viewer");
        return (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows?workflow={workflow}"))!["total"]!.GetValue<long>();
    }

    private async Task<long> MatchedTotal(string workflow)
    {
        using HttpClient viewer = api.PortalClient("viewer");
        JsonArray totals = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/summaries/totals?workflow={workflow}&by=workflow"))!;
        return totals.Sum(t => t!["matched"]!.GetValue<long>());
    }

    private async Task<JsonObject> Grade(string workflow, string subject)
    {
        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject page = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/measures?workflow={workflow}&dimension=subject&measure=grade"))!;
        return page["items"]!.AsArray().Single(i => i!["value"].S() == subject)!.AsObject();
    }

    [Fact]
    public async Task Totals_of_a_decimal_comma_workflow_are_counted_from_its_stored_rows()
    {
        const string wf = "wf-dedupe-comma";
        await Store(wf, more: c => c["parse"] = new JsonObject { ["parser"] = "csv", ["decimal"] = "," });
        using HttpClient a = await api.IngestClient("dd-comma", wf);

        // The second read repeats a row, so fbmcp-c rebuilds its segment without it.
        for (int read = 0; read < 2; read++)
        {
            string run = await NewRun();
            JsonObject[] rows = [.. (read == 0 ? new[] { ("S1", "1.050,50 €") } : [("S1", "1.050,50 €"), ("S2", "1,5")]).Select((r, i) =>
            {
                JsonObject row = Rows.Detail("dd-comma", run, $"{r.Item1};{r.Item2}", line: read * 100 + i + 1,
                    attrs: new JsonObject { ["student_id"] = r.Item1, ["subject"] = "Math", ["grade"] = r.Item2, ["name"] = "Ann" });
                row["workflow"] = wf;
                row["msg"] = null;
                return row;
            })];
            Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(1, rows))).StatusCode);
            await End(a, "dd-comma", wf, run);
            Assert.Equal(1, await Dedupe(wf));
        }

        Assert.Equal(2, await RowTotal(wf));
        JsonObject math = await Grade(wf, "Math");
        Assert.Equal(2, math["n"]!.GetValue<long>());
        Assert.Equal(1052, math["sum"]!.GetValue<double>(), 6);
    }

    [Fact]
    public async Task With_source_and_time_as_the_key_a_changed_day_replaces_the_stored_day()
    {
        // Rows without an id, as the Abu Dhabi sales: a plug sends every changed day whole.
        const string wf = "wf-dedupe-day";
        await Store(wf, new JsonArray("@source", "@time"), c => c["dataset"]!["shape"] = "events");
        using HttpClient a = await api.IngestClient("dd-day", wf);
        async Task Days(params (int Day, string Id, double Grade)[] rows)
        {
            string run = await NewRun();
            JsonObject[] detail = [.. rows.Select((r, i) =>
            {
                JsonObject row = Rows.Detail("dd-day", run, $"{r.Id},{r.Grade}", ts: new DateTimeOffset(2026, 12, r.Day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000, line: i + 1,
                    attrs: new JsonObject { ["student_id"] = r.Id, ["subject"] = "Math", ["grade"] = r.Grade.ToString(System.Globalization.CultureInfo.InvariantCulture), ["name"] = "Ann" });
                row["workflow"] = wf;
                row["msg"] = null;
                return row;
            })];
            Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(1, detail))).StatusCode);
            await End(a, "dd-day", wf, run);
            Assert.Equal(1, await Dedupe(wf));
        }

        await Days((1, "a", 10), (1, "b", 20), (2, "c", 30));
        Assert.Equal(3, await RowTotal(wf));
        // Day 1 again: one row corrected, one gone. Day 2 is not sent and stays.
        await Days((1, "a", 11));
        Assert.Equal(2, await RowTotal(wf));
        Assert.Equal(41, (await Grade(wf, "Math"))["sum"]!.GetValue<double>(), 6);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(200_000)]
    public async Task Many_waiting_runs_give_the_same_rows_in_small_batches_as_at_once(long maxRows)
    {
        // Three reads wait. Each version of booking b has nights on two days, and a later read moves one of them.
        string wf = $"wf-dedupe-batch-{maxRows}", agent = $"dd-batch-{maxRows}";
        await Store(wf, new JsonArray("student_id"));
        using HttpClient a = await api.IngestClient(agent, wf);
        (int Day, string Id, double Grade)[][] reads =
        [
            [(1, "a", 1), (1, "b", 10), (5, "b", 20)],
            [(1, "a", 1), (1, "b", 10), (6, "b", 30), (2, "c", 5)],
            [(1, "b", 10), (6, "b", 30), (2, "c", 7)],
        ];
        foreach ((int Day, string Id, double Grade)[] read in reads)
        {
            string run = await NewRun();
            JsonObject[] detail = [.. read.Select((r, i) =>
            {
                JsonObject row = Rows.Detail(agent, run, $"{r.Id},{r.Grade}", ts: new DateTimeOffset(2026, 12, r.Day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000, line: i + 1,
                    attrs: new JsonObject { ["student_id"] = r.Id, ["subject"] = "Math", ["grade"] = r.Grade.ToString(System.Globalization.CultureInfo.InvariantCulture), ["name"] = "Ann" });
                row["workflow"] = wf;
                row["msg"] = null;
                return row;
            })];
            Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(1, detail))).StatusCode);
            await End(a, agent, wf, run);
        }

        Assert.Equal(3, await api.WithScope(sp => new DedupeService(sp.GetRequiredService<FbmcpDbContext>(), sp.GetRequiredService<SegmentCatalog>(),
            sp.GetRequiredService<TimeProvider>(), Microsoft.Extensions.Options.Options.Create(new DedupeOptions { MaxRows = maxRows })).ProcessWorkflowAsync(wf, default)));

        Assert.Equal(4, await RowTotal(wf)); // a, b twice, c.
        Assert.Equal(1 + 10 + 30 + 7, (await Grade(wf, "Math"))["sum"]!.GetValue<double>(), 6);
        Assert.Equal(4, await MatchedTotal(wf));
        // The first version of b (two rows) and of c (one) are history.
        Assert.Equal(3, await api.WithDb(db => db.Database.SqlQuery<int>($"SELECT sum(row_count)::int AS \"Value\" FROM row_history WHERE workflow = {wf}").SingleAsync()));
        Assert.Equal(0, await api.WithDb(db => db.Runs.CountAsync(r => r.WorkflowId == wf && r.Dedupe == DedupeStates.Pending)));
    }

    [Fact]
    public async Task Rows_without_a_time_between_days_are_counted_once_in_the_totals()
    {
        // The totals are written day by day; rows without a time share segments with several days.
        const string wf = "wf-dedupe-untimed", agent = "dd-untimed";
        await Store(wf, new JsonArray("student_id"), c => c["categories"] = new JsonObject { ["entries"] = new JsonArray(new JsonObject { ["name"] = "subject", ["attr"] = "subject" }) });
        using HttpClient a = await api.IngestClient(agent, wf);
        string run = await NewRun();
        (int? Day, string Id, double Grade)[] rows = [(null, "u1", 1), (1, "a", 2), (null, "u2", 4), (2, "b", 8), (null, "u3", 16)];
        JsonObject[] detail = [.. rows.Select((r, i) =>
        {
            JsonObject row = Rows.Detail(agent, run, r.Id, line: i + 1,
                ts: r.Day is { } d ? new DateTimeOffset(2026, 12, d, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000 : null,
                attrs: new JsonObject { ["student_id"] = r.Id, ["subject"] = "Math", ["grade"] = r.Grade.ToString(System.Globalization.CultureInfo.InvariantCulture), ["name"] = "Ann" });
            row["workflow"] = wf;
            row["msg"] = null;
            return row;
        })];
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(1, detail))).StatusCode);
        await End(a, agent, wf, run);
        Assert.Equal(1, await Dedupe(wf));

        JsonObject math = await Grade(wf, "Math");
        Assert.Equal(5, math["n"]!.GetValue<long>());
        Assert.Equal(31, math["sum"]!.GetValue<double>(), 6);
        Assert.Equal(["", "2026-12-01", "2026-12-02"], await api.WithDb(db => db.RunMeasures
            .Where(m => m.RunId == run && m.Dimension == "" && m.Measure == "").OrderBy(m => m.Day).Select(m => m.Day).ToListAsync()));
        Assert.Equal(5, await api.WithDb(db => db.RunCategories.Where(c => c.RunId == run).SumAsync(c => c.Matched)));
        Assert.Equal(5, await api.WithDb(db => db.RunSubjectDims.Where(c => c.RunId == run).SumAsync(c => c.N)));
    }

    [Fact]
    public async Task A_row_read_again_is_stored_once()
    {
        const string wf = "wf-dedupe-again";
        await Store(wf);
        using HttpClient a = await api.IngestClient("dd-a", wf);
        string first = await NewRun();
        await Read(a, "dd-a", wf, first, 1, 1, ("S1", "Math", 10), ("S2", "Math", 12));
        await End(a, "dd-a", wf, first);
        Assert.Equal(1, await Dedupe(wf));
        Assert.Equal(2, await RowTotal(wf));
        Assert.Equal(2, await MatchedTotal(wf));

        // The next export holds the same two rows, on other lines, and one new row.
        string second = await NewRun();
        await Read(a, "dd-a", wf, second, 1, 101, ("S1", "Math", 10), ("S2", "Math", 12), ("S3", "Math", 14));
        Assert.Equal(5, await RowTotal(wf)); // Before the run ends, every row shows.
        await End(a, "dd-a", wf, second);
        Assert.Equal(1, await Dedupe(wf));
        Assert.Equal(0, await Dedupe(wf)); // Nothing waits any more.

        Assert.Equal(3, await RowTotal(wf));
        Assert.Equal(3, await MatchedTotal(wf));
        JsonObject math = await Grade(wf, "Math");
        Assert.Equal(3, math["n"]!.GetValue<long>());
        Assert.Equal(36, math["sum"]!.GetValue<double>(), 6);
        Dictionary<string, (string? State, long Rows)> runs = await api.WithDb(db => db.Runs.AsNoTracking().Where(r => r.WorkflowId == wf)
            .ToDictionaryAsync(r => r.RunId, r => (r.Dedupe, r.RowCount)));
        Assert.Equal((DedupeStates.Done, 2L), runs[first]);
        Assert.Equal((DedupeStates.Done, 1L), runs[second]);

        using HttpClient viewer = api.PortalClient("viewer");
        JsonArray workflows = (await viewer.GetFromJsonAsync<JsonObject>("/api/v1/workflows?pageSize=200"))!["items"]!.AsArray();
        JsonObject dedupe = workflows.Single(w => w!["id"].S() == wf)!["dedupe"]!.AsObject();
        Assert.Equal(second, dedupe["runId"].S());
        Assert.Equal(3, dedupe["rows"]!.GetValue<long>());
    }

    [Fact]
    public async Task A_changed_row_with_a_key_replaces_its_old_version()
    {
        const string wf = "wf-dedupe-key";
        await Store(wf, new JsonArray("student_id", "subject"));
        using HttpClient a = await api.IngestClient("dd-b", wf);
        string first = await NewRun();
        await Read(a, "dd-b", wf, first, 1, 1, ("S1", "Math", 10), ("S2", "Math", 12), ("S1", "Art", 15));
        await End(a, "dd-b", wf, first);
        await Dedupe(wf);

        // S1's Math grade was corrected from 10 to 14; the rest is read again unchanged.
        string second = await NewRun();
        await Read(a, "dd-b", wf, second, 1, 1, ("S1", "Math", 14), ("S2", "Math", 12), ("S1", "Art", 15));
        await End(a, "dd-b", wf, second);
        await Dedupe(wf);

        Assert.Equal(3, await RowTotal(wf));
        Assert.Equal(3, await MatchedTotal(wf));
        JsonObject math = await Grade(wf, "Math");
        Assert.Equal(2, math["n"]!.GetValue<long>());
        Assert.Equal(26, math["sum"]!.GetValue<double>(), 6);
        Assert.Equal(1, await api.WithDb(db => db.Database.SqlQuery<int>($"SELECT sum(row_count)::int AS \"Value\" FROM row_history WHERE workflow = {wf}").SingleAsync()));
        Assert.Equal(3, await api.WithDb(db => db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM row_keys WHERE workflow = {wf}").SingleAsync()));

        // As it stood: after the first read Math averaged 11, after the second 13; before any read there was nothing.
        DateTimeOffset firstAt = await api.WithDb(db => db.Runs.Where(r => r.RunId == first).Select(r => r.FinishedAt!.Value).SingleAsync());
        DateTimeOffset secondAt = await api.WithDb(db => db.Runs.Where(r => r.RunId == second).Select(r => r.FinishedAt!.Value).SingleAsync());
        async Task<JsonArray> AsOf(DateTimeOffset at, string dimension = "subject", string measure = "grade")
        {
            using HttpClient v = api.PortalClient("viewer");
            string q = $"workflow={wf}&asOf={Uri.EscapeDataString(at.ToString("O"))}&dimension={dimension}&measure={measure}&from=2026-11-30&to=2026-11-30";
            return (await v.GetFromJsonAsync<JsonObject>($"/api/v1/measures/asof?{q}"))!["items"]!.AsArray();
        }
        Assert.Empty(await AsOf(firstAt.AddSeconds(-1)));
        Assert.Equal(11, (await AsOf(firstAt)).Single(i => i!["value"].S() == "Math")!["mean"]!.GetValue<double>(), 6);
        Assert.Equal(11, (await AsOf(secondAt.AddTicks(-1))).Single(i => i!["value"].S() == "Math")!["mean"]!.GetValue<double>(), 6);
        Assert.Equal(13, (await AsOf(secondAt)).Single(i => i!["value"].S() == "Math")!["mean"]!.GetValue<double>(), 6);
        Assert.Equal(3, (await AsOf(secondAt, "", ""))!.Single()!["n"]!.GetValue<long>());
        using (HttpClient v = api.PortalClient("viewer"))
        {
            string q = $"workflow={wf}&asOf=2026-12-01T00:00:00Z&from=2026-11-30&to=2026-11-30";
            Assert.Equal(HttpStatusCode.BadRequest, (await v.GetAsync($"/api/v1/measures/asof?{q}&dimension=name")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await v.GetAsync($"/api/v1/measures/asof?workflow={wf}&asOf=2026-12-01T00:00:00Z&from=2026-11-30&to=2028-06-01")).StatusCode);
        }

        // What the last read changed: Math's average went from 11 to 13; Art did not change.
        using HttpClient viewer = api.PortalClient("viewer");
        JsonObject changes = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/measures/changes?workflow={wf}&minRows=1"))!;
        Assert.Equal(first, changes["previous"]!["runId"].S());
        Assert.Equal(second, changes["current"]!["runId"].S());
        JsonObject grade = changes["items"]!.AsArray().Single(i => i!["dimension"].S() == "subject" && i["value"].S() == "Math" && i["measure"].S() == "grade")!.AsObject();
        Assert.Equal(11, grade["beforeMean"]!.GetValue<double>(), 6);
        Assert.Equal(13, grade["afterMean"]!.GetValue<double>(), 6);
        Assert.DoesNotContain(changes["items"]!.AsArray(), i => i!["value"].S() == "Art");
    }

    [Fact]
    public async Task A_failed_read_keeps_nothing()
    {
        const string wf = "wf-dedupe-failed";
        await Store(wf);
        using HttpClient a = await api.IngestClient("dd-c", wf);
        string kept = await NewRun();
        await Read(a, "dd-c", wf, kept, 1, 1, ("S1", "Math", 10));
        await End(a, "dd-c", wf, kept);
        await Dedupe(wf);

        string failed = await NewRun();
        await Read(a, "dd-c", wf, failed, 1, 1, ("S2", "Math", 12), ("S3", "Math", 13));
        await End(a, "dd-c", wf, failed, "failed");
        Assert.Equal(1, await RowTotal(wf));
        Assert.Equal(DedupeStates.Dropped, await api.WithDb(db => db.Runs.Where(r => r.RunId == failed).Select(r => r.Dedupe).SingleAsync()));

        // A request that was still in flight when the run failed: the job deletes its rows.
        await Read(a, "dd-c", wf, failed, 2, 1, ("S4", "Math", 9));
        Assert.Equal(2, await RowTotal(wf));
        await api.WithScope(sp => sp.GetRequiredService<DedupeService>().ProcessPendingAsync(default));
        Assert.Equal(1, await RowTotal(wf));
        Assert.Equal(1, await MatchedTotal(wf));
    }

    [Fact]
    public async Task The_rows_of_one_key_in_one_read_are_one_version()
    {
        // Keyed by student: a read lists every grade of a student, as an export lists every night of a booking.
        const string wf = "wf-dedupe-group";
        await Store(wf, JsonValue.Create("student_id"));
        using HttpClient a = await api.IngestClient("dd-g", wf);
        string first = await NewRun();
        await Read(a, "dd-g", wf, first, 1, 1, ("S1", "Math", 10), ("S1", "Art", 15), ("S1", "Art", 15), ("S2", "Math", 12));
        await End(a, "dd-g", wf, first);
        await Dedupe(wf);
        Assert.Equal(3, await RowTotal(wf)); // Every row of S1 stays; the same row twice in one read is stored once.

        // Read again unchanged: nothing is added.
        string again = await NewRun();
        await Read(a, "dd-g", wf, again, 1, 1, ("S2", "Math", 12), ("S1", "Art", 15), ("S1", "Math", 10));
        await End(a, "dd-g", wf, again);
        await Dedupe(wf);
        Assert.Equal(3, await RowTotal(wf));

        // S1 now has only Math, corrected: both old rows go to the history, the new version is one row.
        string shorter = await NewRun();
        await Read(a, "dd-g", wf, shorter, 1, 1, ("S1", "Math", 11), ("S2", "Math", 12));
        await End(a, "dd-g", wf, shorter);
        await Dedupe(wf);
        Assert.Equal(2, await RowTotal(wf));
        JsonObject math = await Grade(wf, "Math");
        Assert.Equal(23, math["sum"]!.GetValue<double>(), 6);
        Assert.Equal(2, await api.WithDb(db => db.Database.SqlQuery<int>($"SELECT sum(row_count)::int AS \"Value\" FROM row_history WHERE workflow = {wf}").SingleAsync()));
        Assert.Equal(2, await api.WithDb(db => db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM row_keys WHERE workflow = {wf}").SingleAsync()));
    }

    [Fact]
    public async Task Run_retention_keeps_a_deduped_run_whose_rows_are_still_the_data()
    {
        const string wf = "wf-dedupe-retention";
        await Store(wf);
        using HttpClient a = await api.IngestClient("dd-r", wf);
        string kept = await NewRun();
        await Read(a, "dd-r", wf, kept, 1, 1, ("S1", "Math", 10));
        await End(a, "dd-r", wf, kept);
        await Dedupe(wf);
        string failed = await NewRun();
        await Read(a, "dd-r", wf, failed, 1, 1, ("S2", "Math", 12));
        await End(a, "dd-r", wf, failed, "failed");

        DateTimeOffset old = DateTimeOffset.UtcNow.AddDays(-400);
        await api.WithDb(db => db.Runs.Where(r => r.RunId == kept || r.RunId == failed)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.FinishedAt, old)));
        await api.WithScope(sp => ActivatorUtilities.CreateInstance<Fbmcp.Api.Core.Maintenance.RetentionService>(sp,
            Microsoft.Extensions.Options.Options.Create(new RetentionOptions { RunResultsDays = 365 })).RunAsync(default));

        // The run holds the only copy of S1's row: deleting it would make the next read store S1 as new.
        Assert.True(await api.WithDb(db => db.Runs.AnyAsync(r => r.RunId == kept)));
        Assert.False(await api.WithDb(db => db.Runs.AnyAsync(r => r.RunId == failed)));
        Assert.Equal(1, await RowTotal(wf));
    }

    [Fact]
    public async Task Rows_that_arrive_after_a_run_was_deduped_are_deduped_too()
    {
        const string wf = "wf-dedupe-late";
        await Store(wf);
        using HttpClient a = await api.IngestClient("dd-d", wf);
        string run = await NewRun();
        await Read(a, "dd-d", wf, run, 1, 1, ("S1", "Math", 10));
        await End(a, "dd-d", wf, run);
        await Dedupe(wf);
        await Read(a, "dd-d", wf, run, 2, 2, ("S1", "Math", 10), ("S2", "Math", 11));
        Assert.Equal(DedupeStates.Pending, await api.WithDb(db => db.Runs.Where(r => r.RunId == run).Select(r => r.Dedupe).SingleAsync()));
        await Dedupe(wf);
        Assert.Equal(2, await RowTotal(wf));
        Assert.Equal(2, await MatchedTotal(wf));
    }

    [Fact]
    public async Task A_dropped_run_never_takes_a_row_from_a_good_one()
    {
        const string wf = "wf-dedupe-dropped-first";
        await Store(wf);
        using HttpClient a = await api.IngestClient("dd-e", wf);
        string failed = await NewRun();
        string good = await NewRun();
        await End(a, "dd-e", wf, failed, "failed");
        await Read(a, "dd-e", wf, failed, 1, 1, ("S1", "Math", 10)); // Still in flight when the run failed.
        await Read(a, "dd-e", wf, good, 1, 1, ("S1", "Math", 10));
        await End(a, "dd-e", wf, good);
        await Dedupe(wf);
        await api.WithScope(sp => sp.GetRequiredService<DedupeService>().ProcessPendingAsync(default));
        Assert.Equal(1, await RowTotal(wf));
        Assert.Equal(1L, await api.WithDb(db => db.Runs.Where(r => r.RunId == good).Select(r => r.RowCount).SingleAsync()));
    }

    [Fact]
    public async Task A_work_result_ends_a_run_and_its_totals_come_from_the_rows()
    {
        const string wf = "wf-dedupe-work";
        await Store(wf);
        using HttpClient a = await api.AgentClient("dd-f");
        await Helpers.Register(a, "dd-f", "s", wf, "wf-rows");
        async Task<string> Work(string status, params (string, string, double)[] rows)
        {
            string workId = (await Helpers.CreateWork(api.PortalClient("operator"), wf))["workId"].S();
            await Helpers.Poll(a, "dd-f");
            Assert.Equal(HttpStatusCode.OK, (await Helpers.Claim(a, "dd-f", workId)).Status);
            string runId = await NewRun();
            await Read(a, "dd-f", wf, runId, 1, 1, rows);
            var result = new JsonObject
            {
                ["runId"] = runId,
                ["status"] = status,
                ["instanceId"] = "dd-f",
                ["summary"] = new JsonArray(new JsonObject { ["group"] = new JsonObject { ["terminal"] = "T42" }, ["matched"] = 999 }),
                ["categories"] = new JsonArray(new JsonObject { ["name"] = "level", ["value"] = "x", ["matched"] = 999 }),
            };
            Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/runs/{runId}/events", new
            {
                agentId = "dd-f",
                workId,
                events = new[] { new { seq = 1L, type = "run.result", time = DateTimeOffset.UtcNow, data = result } },
            })).StatusCode);
            return runId;
        }
        await Work("succeeded", ("S1", "Math", 10), ("S2", "Math", 12));
        string partly = await Work("partiallySucceeded", ("S1", "Math", 10), ("S3", "Math", 11));
        string failed = await Work("failed", ("S4", "Math", 9));
        await Dedupe(wf);

        Assert.Equal(3, await RowTotal(wf));
        Assert.Equal(3, await MatchedTotal(wf)); // Not the 999 the results said.
        Assert.Equal(0, await api.WithDb(db => db.RunCategories.CountAsync(c => c.Workflow == wf)));
        Assert.Equal(DedupeStates.Done, await api.WithDb(db => db.Runs.Where(r => r.RunId == partly).Select(r => r.Dedupe).SingleAsync()));
        Assert.Equal(DedupeStates.Dropped, await api.WithDb(db => db.Runs.Where(r => r.RunId == failed).Select(r => r.Dedupe).SingleAsync()));
    }

    [Fact]
    public async Task Summary_groups_categories_and_rollups_follow_the_kept_rows_and_file_values_are_not_compared()
    {
        const string wf = "wf-dedupe-config";
        await Store(wf, more: c =>
        {
            c["report"]!["attributes"]!.AsArray().Add("export_day");
            c["report"]!["attributes"]!.AsArray().Add("level");
            c["derive"] = new JsonArray(new JsonObject { ["name"] = "export_day", ["fromFile"] = @"^(?<value>\d{4}-\d{2}-\d{2})" });
            c["summary"] = new JsonObject { ["groupBy"] = new JsonArray("attrs.subject", "day") };
            c["categories"] = new JsonObject { ["entries"] = new JsonArray(new JsonObject { ["name"] = "level", ["attr"] = "grade" }) };
        });
        using HttpClient a = await api.IngestClient("dd-g", wf);
        string first = await NewRun();
        await Read(a, "dd-g", wf, first, 1, 1, "2026-11-30-grades.csv", ("S1", "Math", 10), ("S2", "Art", 12));
        await End(a, "dd-g", wf, first);
        await Dedupe(wf);
        // Tomorrow's export: another file name, the same two rows and one new one.
        string second = await NewRun();
        await Read(a, "dd-g", wf, second, 1, 1, "2026-12-01-grades.csv", ("S1", "Math", 10), ("S2", "Art", 12), ("S3", "Math", 14));
        await End(a, "dd-g", wf, second);
        await Dedupe(wf);

        Assert.Equal(3, await RowTotal(wf));
        using HttpClient viewer = api.PortalClient("viewer");
        // The summary groups by subject and day, as the agent would: Math 1 + 1, Art 1.
        List<(string GroupValues, long Matched)> groups = await api.WithDb(db => db.RunSummaries.AsNoTracking()
            .Where(x => x.Workflow == wf).Select(x => new { x.GroupValues, x.Matched }).ToListAsync())
            .ContinueWith(t => t.Result.Select(x => (x.GroupValues, x.Matched)).ToList());
        long Subject(string name) => groups.Where(g => JsonNode.Parse(g.GroupValues)!["subject"].S() == name).Sum(g => g.Matched);
        Assert.Equal(2, Subject("Math"));
        Assert.Equal(1, Subject("Art"));
        Assert.All(groups, g => Assert.Equal("2026-11-30", JsonNode.Parse(g.GroupValues)!["day"].S()));
        JsonArray levels = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/categories?workflow={wf}&name=level"))!["items"]!.AsArray();
        Assert.Equal(2, levels.Single(t => t!["value"].S() == "pass")!["matched"]!.GetValue<long>());
        Assert.Equal(1, levels.Single(t => t!["value"].S() == "low")!["matched"]!.GetValue<long>());
        string range = $"workflow={wf}&from=2026-11-30T09:00:00Z&to=2026-11-30T12:00:00Z&buckets=3";
        JsonObject h = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/histogram?{range}"))!;
        Assert.Equal(3, h["total"]!.GetValue<long>());
    }

    private const long At10 = 1796032800000000000; // 2026-11-30T10:00:00Z
    private const long Second = 1_000_000_000;

    /// <summary>
    /// A flow instance of rule "pay" as fbmcp-w sends it: its first line (the same text in every read) with the rule
    /// columns. <paramref name="line"/> and <paramref name="file"/> say where the steps were read: they change between reads.
    /// </summary>
    private static JsonObject Flow(string agent, string workflow, string runId, long ts, string outcome, long? durationMs, int line, string file)
    {
        static string S(long v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var attrs = new JsonObject
        {
            ["outcome"] = outcome,
            ["start_ms"] = "0",
            ["start_file"] = file,
            ["start_line"] = S(line),
            ["start_amount"] = "40",
        };
        if (durationMs is { } d)
        {
            attrs["duration_ms"] = S(d);
            attrs["end_ts"] = S(ts / 1_000_000 + d);
            attrs["end_ms"] = S(d);
            attrs["end_file"] = file;
            attrs["end_line"] = S(line + 5);
        }
        // Its length so far, which the next read finds longer or finished: never part of what identifies it.
        if (outcome == "open") attrs["open_ms"] = "9000";
        JsonObject row = Rows.Detail(agent, runId, "PAY START", terminal: "T1", line: line, ts: ts, attrs: attrs);
        row["workflow"] = workflow;
        row["file"] = file;
        return row;
    }

    private static async Task PostFlows(HttpClient a, string agent, string workflow, string runId, long request, params JsonObject[] rows)
    {
        List<SegmentMeta> segments = IngestService.ToSegments([.. rows.Select(r => JsonSerializer.SerializeToElement(r))])!;
        foreach (SegmentMeta m in segments) m.RuleStats = RuleTotals.StatsOf(m);
        var header = new SegmentRequestHeader(request, runId, agent, "", "/backup", workflow, 1, "cfg123", "pay");
        using var content = new ByteArrayContent(SegmentRequest.Write(header, segments));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.fbmcp.segments");
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsync("/ingest/segments", content)).StatusCode);
    }

    [Fact]
    public async Task A_flow_read_again_counts_once_and_a_flow_that_finished_since_replaces_its_open_version()
    {
        const string wf = "wf-dedupe-flows";
        await Store(wf, more: c => c["rules"] = new JsonObject
        {
            ["entries"] = new JsonArray(new JsonObject
            {
                ["name"] = "pay",
                ["kind"] = "duration",
                ["steps"] = new JsonArray(new JsonObject { ["name"] = "start" }, new JsonObject { ["name"] = "end" }),
                ["capture"] = new JsonArray(new JsonObject { ["step"] = "start", ["attr"] = "amount" }),
            }),
        });
        using HttpClient a = await api.IngestClient("dd-h", wf);
        string first = await NewRun();
        await PostFlows(a, "dd-h", wf, first, 0,
            Flow("dd-h", wf, first, At10 + 10 * Second, "completed", 1000, 1, "2026-11-30.log"),
            Flow("dd-h", wf, first, At10 + 20 * Second, "open", null, 2, "2026-11-30.log"));
        await End(a, "dd-h", wf, first);
        await Dedupe(wf);

        // The next export: the same completed flow on other lines of another file, the open one finished, one new.
        string second = await NewRun();
        await PostFlows(a, "dd-h", wf, second, 0,
            Flow("dd-h", wf, second, At10 + 10 * Second, "completed", 1000, 11, "2026-12-01.log"),
            Flow("dd-h", wf, second, At10 + 20 * Second, "completed", 4000, 12, "2026-12-01.log"),
            Flow("dd-h", wf, second, At10 + 30 * Second, "completed", 2000, 13, "2026-12-01.log"));
        await End(a, "dd-h", wf, second);
        await Dedupe(wf);

        // Two cases of the same moment are two cases when their lines differ (sales have a date only).
        const string dated = "wf-dedupe-dated";
        await Store(dated, more: c => c["rules"] = new JsonObject
        {
            ["entries"] = new JsonArray(new JsonObject { ["name"] = "pay", ["steps"] = new JsonArray(new JsonObject { ["name"] = "start" }, new JsonObject { ["name"] = "end" }) }),
        });
        using HttpClient b = await api.IngestClient("dd-i", dated);
        for (int read = 0; read < 2; read++)
        {
            string run = await NewRun();
            JsonObject one = Flow("dd-i", dated, run, At10, "completed", 1000, 1, "a.log"), two = Flow("dd-i", dated, run, At10, "completed", 1000, 2, "a.log");
            two["raw"] = "PAY START of another house";
            await PostFlows(b, "dd-i", dated, run, 0, one, two);
            await End(b, "dd-i", dated, run);
            await Dedupe(dated);
        }
        Assert.Equal(2, await api.WithDb(db => db.RunRuleSummaries.AsNoTracking().Where(x => x.Workflow == dated).SumAsync(x => x.Count)));
        using (HttpClient reader = api.PortalClient("viewer"))
        {
            // "name" is personal here, and a rule row has nothing to find a name by, so its text is hidden from viewers.
            JsonNode hidden = (await reader.GetFromJsonAsync<JsonObject>($"/api/v1/rows?workflow={dated}&rule=pay"))!["items"]![0]!;
            Assert.Equal("•••", hidden["raw"].S());
        }

        List<RunRuleSummary> summaries = await api.WithDb(db => db.RunRuleSummaries.AsNoTracking().Where(x => x.Workflow == wf).ToListAsync());
        Assert.Equal(3, summaries.Where(x => x.Outcome == "completed").Sum(x => x.Count));
        Assert.Equal(7000, summaries.Where(x => x.Outcome == "completed").Sum(x => x.DurSumMs));
        Assert.DoesNotContain(summaries, x => x.Outcome == "open");
        Assert.Equal(1, await api.WithDb(db => db.Database.SqlQuery<int>($"SELECT sum(row_count)::int AS \"Value\" FROM row_history WHERE workflow = {wf} AND rule = 'pay'").SingleAsync()));

        using HttpClient viewer = api.PortalClient("viewer");
        string range = "from=2026-11-30T10:00:00Z&to=2026-11-30T10:05:00Z";
        JsonObject flows = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows?workflow={wf}&rule=pay"))!;
        Assert.Equal(3, flows["total"]!.GetValue<int>());
        JsonObject hist = (await viewer.GetFromJsonAsync<JsonObject>($"/api/v1/rows/histogram?workflow={wf}&rule=pay&{range}"))!;
        Assert.Equal(3, hist["total"]!.GetValue<long>());
        JsonArray totals = (await viewer.GetFromJsonAsync<JsonArray>($"/api/v1/rules/totals?workflow={wf}&by=outcome"))!;
        Assert.Equal(3, totals.Where(t => t!["outcome"].S() == "completed").Sum(t => t!["count"]!.GetValue<long>()));
    }
}
