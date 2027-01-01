// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Internal;
using Fbmcp.Auth.Database;
using Fbmcp.Auth.Database.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>
/// The database itself keeps the users apart, whatever a query of this service asks for, and still lets every call do its
/// work: a right that is missing shows only when the call is made.
/// </summary>
public sealed class DatabaseRulesTests(ApiFactory together, SeparateUsersApi separate) : IClassFixture<ApiFactory>, IClassFixture<SeparateUsersApi>
{
    private const string Alice = "user-alice", Bob = "user-bob", Carol = "user-carol";

    /// <summary>These belong to the installation. Everything else belongs to a user; a new table has to be put on one side.</summary>
    private static readonly string[] Common =
    [
        "agent_credentials", "agents", "alert_instances", "alert_silences", "alert_transitions", "assistant_budget", "assistant_prompts",
        "audit_chains", "audit_entries", "change_events", "detection_settings", "ef_migrations_history", "home_listings", "home_markets",
        "home_pairs", "ingest_requests", "license_state", "licenses", "notification_channels", "notification_deliveries",
        "notification_routes", "portal_action_chain", "report_schedules", "row_history", "row_keys", "row_rollup_1m", "row_rollup_num_1m", "row_segments",
        "rule_rollup_1m", "run_categories", "run_events", "run_measures", "run_rule_summaries", "run_subject_dims", "run_summaries", "runs",
        "source_cursors", "sources", "topology_edges", "trace_spans", "work_items", "workflow_retention_policies", "workflow_revisions", "workflows",
    ];

    private static Task<int> Fill(ApiFactory api) => api.WithDb(db => db.Database.ExecuteSqlAsync(
        $"""
         INSERT INTO dashboards (id, owner_id, title, tiles, version, visibility, created_at, updated_at)
         SELECT gen_random_uuid(), u, k || ' of ' || u, '[]', 1, CASE k WHEN 'everyone' THEN k ELSE 'private' END, now(), now()
         FROM unnest(ARRAY['user-alice', 'user-bob']) u, unnest(ARRAY['private', 'everyone', 'viewed', 'edited']) k;
         INSERT INTO dashboard_shares (dashboard_id, user_id, access, created_at)
         SELECT id, 'user-carol', CASE WHEN title LIKE 'edited%' THEN 'edit' ELSE 'view' END, now() FROM dashboards WHERE title LIKE 'viewed%' OR title LIKE 'edited%';
         INSERT INTO workflow_groups (owner_id, groups, version, updated_at) SELECT u, '[]', 1, now() FROM unnest(ARRAY['user-alice', 'user-bob']) u;
         INSERT INTO saved_filters (owner_id, filters, version, updated_at) SELECT u, '[]', 1, now() FROM unnest(ARRAY['user-alice', 'user-bob']) u;
         INSERT INTO report_documents (id, owner_id, owner_name, visibility, title, blocks, status, version, created_at, updated_at, no_data, newer_data, ai_attempts)
         SELECT gen_random_uuid(), u, u, v, v || ' of ' || u, '[]', 'draft', 1, now(), now(), false, false, 0
         FROM unnest(ARRAY['user-alice', 'user-bob']) u, unnest(ARRAY['private', 'everyone']) v;
         INSERT INTO assistant_feedback (id, user_id, user_name, rating, question, answer, created_at) SELECT gen_random_uuid(), u, u, 'up', 'q', 'a', now() FROM unnest(ARRAY['user-alice', 'user-bob']) u;
         INSERT INTO assistant_usage (day, user_id, model, user_name, questions, input_tokens, output_tokens) SELECT current_date, u, 'm', u, 1, 1, 1 FROM unnest(ARRAY['user-alice', 'user-bob']) u;
         INSERT INTO assistant_reservations (id, day, user_id, user_name, model, tokens) SELECT gen_random_uuid(), current_date, u, u, 'm', 1 FROM unnest(ARRAY['user-alice', 'user-bob']) u;
         INSERT INTO usage_events (time, user_id, user_name, session_id, kind, page, section, name, target, seconds) SELECT now(), u, u, 's', 'view', 'home', '', '', '', 1 FROM unnest(ARRAY['user-alice', 'user-bob']) u;
         INSERT INTO portal_actions (time, user_id, user_name, action, target_type, target_id) SELECT now(), u, u, 'a', 't', 'i' FROM unnest(ARRAY['user-alice', 'user-bob']) u;
         """));

    [Fact]
    public async Task With_separate_users_a_query_without_a_filter_gets_nobody_elses_rows()
    {
        await Fill(separate);
        var checks = new RowRuleChecks(separate.Database);

        Assert.Equal(Common, await checks.CommonTablesAsync());
        string[] byUser = ["assistant_feedback", "assistant_usage", "assistant_reservations", "usage_events", "portal_actions"];
        Assert.Empty(await checks.FaultsAsync(Alice, Bob, byUser.ToDictionary(t => t, _ => "user_id")));
        // What was shared before the users were separated stays hidden too.
        Assert.Equal(0, await As(separate, Carol, "SELECT count(*) FROM dashboards"));
        Assert.Equal(0, await As(separate, Carol, "SELECT count(*) FROM dashboard_shares"));

        // The automatic reports are the installation's: everybody reads them, no user makes or changes one.
        await separate.WithDb(db => db.Database.ExecuteSqlAsync($"""
            INSERT INTO report_documents (id, owner_id, owner_name, visibility, title, blocks, status, version, created_at, updated_at, no_data, newer_data, ai_attempts, cadence, workspace, preset)
            VALUES (gen_random_uuid(), 'system', 'Automatic', 'everyone', 'Automatic', '[]', 'final', 1, now(), now(), false, false, 0, 'daily', 'W', 'general')
            """));
        Assert.Equal(1, await As(separate, Carol, "SELECT count(*) FROM report_documents"));
        Assert.Equal(0, await As(separate, Carol, "WITH x AS (UPDATE report_documents SET title = 'x' RETURNING 1) SELECT count(*) FROM x"));
        Assert.Equal(0, await As(separate, Carol, "WITH x AS (DELETE FROM report_documents RETURNING 1) SELECT count(*) FROM x"));
        PostgresException e = await Assert.ThrowsAsync<PostgresException>(() => As(separate, Alice, "WITH x AS (UPDATE report_documents SET cadence = 'daily', visibility = 'everyone' RETURNING 1) SELECT count(*) FROM x"));
        Assert.Equal(PostgresErrorCodes.CheckViolation, e.SqlState);
    }

    [Fact]
    public async Task Where_users_share_the_database_lets_through_what_was_shared_and_no_more()
    {
        await Fill(together);

        async Task<string> Titles(string user, string table) => await Text(together, user, $"SELECT string_agg(title, ', ' ORDER BY title) FROM {table}");
        Assert.Equal("edited of user-alice, edited of user-bob, everyone of user-alice, everyone of user-bob, viewed of user-alice, viewed of user-bob", await Titles(Carol, "dashboards"));
        Assert.Equal("edited of user-bob, everyone of user-alice, everyone of user-bob, private of user-bob, viewed of user-bob", await Titles(Bob, "dashboards"));
        Assert.Equal("everyone of user-alice, everyone of user-bob", await Titles(Carol, "report_documents"));
        // Only the one to edit can be changed, and nothing deleted or shared further.
        Assert.Equal(2, await As(together, Carol, "WITH x AS (UPDATE dashboards SET title = title RETURNING 1) SELECT count(*) FROM x"));
        Assert.Equal(0, await As(together, Carol, "WITH x AS (DELETE FROM dashboards RETURNING 1) SELECT count(*) FROM x"));
        Assert.Equal(0, await As(together, Carol, "WITH x AS (UPDATE dashboard_shares SET access = 'edit' RETURNING 1) SELECT count(*) FROM x"));
        PostgresException e = await Assert.ThrowsAsync<PostgresException>(() => As(together, Carol,
            "WITH x AS (INSERT INTO dashboard_shares (dashboard_id, user_id, access, created_at) SELECT id, 'user-dave', 'edit', now() FROM dashboards RETURNING 1) SELECT count(*) FROM x"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, e.SqlState);
        // An owner sees with whom they shared, a reader only that they may read.
        Assert.Equal(2, await As(together, Alice, "SELECT count(*) FROM dashboard_shares"));
        Assert.Equal(0, await As(together, "", "SELECT count(*) FROM dashboards"));
    }

    [Fact]
    public async Task Only_the_worker_makes_and_drops_the_tables_of_a_month()
    {
        foreach (string call in (string[])["fbmcpc_add_month('2031-05-07')", "fbmcpc_drop_month('2031-05-07')", "fbmcpc_analyze_rows()"])
        {
            PostgresException e = await Assert.ThrowsAsync<PostgresException>(() => As(together, Alice, $"SELECT count(*) FROM (SELECT {call}) x"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, e.SqlState);
        }
        async Task<long> Worker(string sql)
        {
            await using var db = new NpgsqlConnection(together.Database.As(TestDatabase.Worker));
            await db.OpenAsync();
            return await Count(db, sql);
        }
        const string There = "SELECT count(*) FROM pg_class WHERE relname = 'row_segments_p203105'";
        await Worker("SELECT count(*) FROM (SELECT fbmcpc_add_month('2031-05-07')) x");
        await Worker("SELECT count(*) FROM (SELECT fbmcpc_add_month('2031-05-31')) x");
        Assert.Equal(1, await Worker(There));
        await Worker("SELECT count(*) FROM (SELECT fbmcpc_analyze_rows()) x");
        await Worker("SELECT count(*) FROM (SELECT fbmcpc_drop_month('2031-05-20')) x");
        Assert.Equal(0, await Worker(There));
        await Assert.ThrowsAsync<PostgresException>(() => Worker("SELECT count(*) FROM (SELECT fbmcpc_drop_month('1970-01-01')) x"));
        await Assert.ThrowsAsync<PostgresException>(() => Worker("SELECT count(*) FROM (SELECT 1 FROM pg_class) x; DROP TABLE runs"));
    }

    /// <summary>The calls that see all users' rows. Each needs a permission or a secret of its own; a new one needs a reason here.</summary>
    [Fact]
    public void Only_these_calls_work_across_users()
    {
        List<RouteEndpoint> all = [.. together.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<WorksAcrossUsers>() is not null)];
        List<RouteEndpoint> portal = [.. all.Where(e => e.RoutePattern.RawText!.TrimStart('/').StartsWith("api/v1/", StringComparison.Ordinal))];
        Assert.Equal(["checkActivity", "getAssistantBudget", "getUsage", "listActivity", "listAssistantFeedback", "produceReport", "storeAssistantBudget"],
            portal.Select(e => e.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName).Order(StringComparer.Ordinal));
        foreach (RouteEndpoint e in all.Except(portal).Where(e => !e.RoutePattern.RawText!.StartsWith(AssistantUsageEndpoints.Path, StringComparison.Ordinal)))
        {
            Assert.Contains(e.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == Fbmcp.Api.Auth.Policies.Agent);
        }
    }

    /// <summary>The code that uses the account without row rules. A new file needs a reason here.</summary>
    [Fact]
    public void Only_these_files_ask_for_the_workers_account()
    {
        DirectoryInfo root = new(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "fbmcp-c.slnx"))) root = root.Parent!;
        string source = Path.Combine(root.FullName, "src");
        Assert.Equal(
            [
                "Fbmcp.Api.Core/AutoReports/AutoReportRunner.cs",
                "Fbmcp.Api.Core/Ingest/PortalIngestService.cs", // Files a user uploads become the installation's rows.
                "Fbmcp.Api.Core/Licensing/LicenseService.cs",
                "Fbmcp.Api.Core/ReportDocuments/ReportDocumentService.cs", // Deletes an automatic report, for operators.
                "Fbmcp.Api/Jobs/Jobs.cs",
            ],
            Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                .Where(f => File.ReadAllText(f) is { } text && (text.Contains("CreateWorkerScope(", StringComparison.Ordinal) || text.Contains("ActAsWorker(", StringComparison.Ordinal)))
                .Select(f => Path.GetRelativePath(source, f).Replace('\\', '/')).Order(StringComparer.Ordinal));
    }

    /// <summary>Alerts, silences, channels, traces and settings: every call that stores something for the installation.</summary>
    [Fact]
    public async Task Every_call_that_stores_something_shared_may_do_so()
    {
        using HttpClient admin = together.PortalClient("admin");
        async Task<JsonObject> Ok(HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, "/api/v1" + path) { Content = body is null ? null : JsonContent.Create(body) };
            using HttpResponseMessage r = await admin.SendAsync(request);
            string text = await r.Content.ReadAsStringAsync();
            Assert.True(r.IsSuccessStatusCode, $"{method} {path}: {(int)r.StatusCode} {text}");
            return (text.Length > 0 ? JsonNode.Parse(text) as JsonObject : null) ?? [];
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await together.WithDb(db => db.Database.ExecuteSqlAsync($"""
            INSERT INTO workflows (id, latest_revision, created_at, updated_at) VALUES ('wf-rights', 0, now(), now());
            INSERT INTO alert_instances (id, fingerprint, workspace, workflow_id, kind, signal_key, title, summary, severity, state, first_seen_at, firing_since, last_evaluated_at, snapshot, updated_at)
            SELECT x, x, 'monitoring', 'wf-rights', 'rule', x, 't', '', 'critical', 'firing', now(), now(), now(), jsonb_build_object(), now() FROM unnest(ARRAY['alert-a', 'alert-b']) x
            """));
        await Ok(HttpMethod.Post, "/alerts/alert-a/acknowledge", new { note = "seen" });
        await Ok(HttpMethod.Post, "/alerts/alert-b/resolve", new { note = "done" });
        JsonObject silence = await Ok(HttpMethod.Post, "/silences", new { comment = "Work", startsAt = now, endsAt = now.AddHours(1) });
        await Ok(HttpMethod.Delete, $"/silences/{silence["id"]}");
        JsonObject channel = await Ok(HttpMethod.Post, "/notifications/channels", new { name = "Hook", kind = "webhook", enabled = false, config = new { url = "https://hooks.example.test/x" } });
        await Ok(HttpMethod.Put, $"/notifications/channels/{channel["id"]}", new { name = "Hook 2", kind = "webhook", enabled = false, config = new { url = "https://hooks.example.test/x" } });
        await Ok(HttpMethod.Put, "/notifications/routes", new { routes = new[] { new { name = "All", enabled = true, channelIds = new[] { channel["id"]!.ToString() } } } });
        await Ok(HttpMethod.Put, "/notifications/routes", new { routes = Array.Empty<object>() });
        await Ok(HttpMethod.Delete, $"/notifications/channels/{channel["id"]}");
        JsonObject change = await Ok(HttpMethod.Post, "/events/changes", new { workspace = "monitoring", kind = "deploy", title = "New version" });
        await Ok(HttpMethod.Delete, $"/events/changes/{change["id"]}");
        await Ok(HttpMethod.Post, "/traces/spans", new
        {
            workspace = "monitoring",
            spans = new object[]
            {
                new { spanId = "s1", traceId = "t1", service = "web", operation = "get", startedAt = now, durationMs = 5 },
                new { spanId = "s2", traceId = "t1", parentSpanId = "s1", service = "db", operation = "read", startedAt = now, durationMs = 2 },
            },
        });
        JsonObject edge = await Ok(HttpMethod.Post, "/topology/edges", new { workspace = "monitoring", sourceNode = "web", targetNode = "cache", kind = "calls" });
        await Ok(HttpMethod.Delete, $"/topology/edges/{edge["id"]}");
        foreach (int days in (int[])[30, 60]) await Ok(HttpMethod.Put, "/settings/retention/wf-rights", new { runResultsDays = days });
        await Ok(HttpMethod.Delete, "/settings/retention/wf-rights");
        JsonObject detection = await Ok(HttpMethod.Get, "/settings/detection");
        for (int i = 0; i < 2; i++) await Ok(HttpMethod.Put, "/settings/detection", detection);
        await Ok(HttpMethod.Delete, "/workflows/wf-rights");
    }

    private static async Task<long> As(ApiFactory api, string user, string sql) => (long)(await Ask(api, user, sql))!;

    private static async Task<string> Text(ApiFactory api, string user, string sql) => await Ask(api, user, sql) as string ?? "";

    private static async Task<object?> Ask(ApiFactory api, string user, string sql)
    {
        await using var db = new NpgsqlConnection(api.Database.As(TestDatabase.User));
        await db.OpenAsync();
        await using (var me = new NpgsqlCommand($"SELECT set_config('{RowRules.UserSetting}', $1, false)", db) { Parameters = { new() { Value = user } } })
        {
            await me.ExecuteNonQueryAsync();
        }
#pragma warning disable CA2100 // Written here.
        await using var command = new NpgsqlCommand(sql, db);
#pragma warning restore CA2100
        return await command.ExecuteScalarAsync();
    }

    private static async Task<long> Count(NpgsqlConnection db, string sql)
    {
#pragma warning disable CA2100 // Written here.
        await using var command = new NpgsqlCommand(sql, db);
#pragma warning restore CA2100
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
