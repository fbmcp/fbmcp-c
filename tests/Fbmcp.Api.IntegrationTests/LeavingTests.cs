// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Leaving;
using Fbmcp.Api.Core.Maintenance;
using Fbmcp.Api.Data;
using Fbmcp.Auth.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>A person who deletes their account, the copy of what belongs to a user, and what is kept for a while only.</summary>
public sealed class LeavingTests(ApiFactory api) : IClassFixture<ApiFactory>
{
    private Task<int> Sql(FormattableString sql) => api.WithDb(db => db.Database.ExecuteSqlAsync(sql));

    /// <summary>The same for two people: one leaves, the other stays.</summary>
    private Task<int> Fill(string leaves, string stays) => Sql(
        $"""
         INSERT INTO dashboards (id, owner_id, owner_name, title, tiles, version, visibility, created_at, updated_at)
            SELECT gen_random_uuid(), u, 'name-' || u, 'Board of ' || u, '[]', 1, 'private', now(), now() FROM unnest(ARRAY[{leaves}, {stays}]) u;
         INSERT INTO dashboard_shares (dashboard_id, user_id, user_name, access, created_at)
            SELECT id, CASE owner_id WHEN {leaves} THEN {stays} ELSE {leaves} END, 'x', 'view', now() FROM dashboards WHERE owner_id IN ({leaves}, {stays});
         INSERT INTO workflow_groups (owner_id, groups, version, updated_at) SELECT u, '[]', 1, now() FROM unnest(ARRAY[{leaves}, {stays}]) u;
         INSERT INTO saved_filters (owner_id, filters, version, updated_at) SELECT u, '[]', 1, now() FROM unnest(ARRAY[{leaves}, {stays}]) u;
         INSERT INTO report_documents (id, owner_id, owner_name, visibility, title, blocks, status, version, created_at, updated_at, no_data, newer_data, ai_attempts)
            SELECT gen_random_uuid(), u, 'name-' || u, 'everyone', 'Report of ' || u, '[]', 'draft', 1, now(), now(), false, false, 0 FROM unnest(ARRAY[{leaves}, {stays}]) u;
         INSERT INTO assistant_feedback (id, user_id, user_name, rating, question, answer, created_at)
            SELECT gen_random_uuid(), u, 'name-' || u, 'up', 'Question of ' || u, 'a', now() FROM unnest(ARRAY[{leaves}, {stays}]) u;
         INSERT INTO assistant_usage (day, user_id, model, user_name, questions, input_tokens, output_tokens)
            SELECT current_date, u, 'm', 'name-' || u, 1, 10, 5 FROM unnest(ARRAY[{leaves}, {stays}]) u;
         INSERT INTO assistant_reservations (id, day, user_id, user_name, model, tokens) SELECT gen_random_uuid(), current_date, u, 'name-' || u, 'm', 7 FROM unnest(ARRAY[{leaves}, {stays}]) u;
         INSERT INTO usage_events (time, user_id, user_name, session_id, kind, page, section, name, target, seconds)
            SELECT now(), u, 'name-' || u, 's', 'view', 'home', '', '', '', 1 FROM unnest(ARRAY[{leaves}, {stays}]) u;
         INSERT INTO portal_actions (time, user_id, user_name, action, target_type, target_id, data)
            SELECT now(), u, 'name-' || u, 'dashboard.shared', 'dashboard', 'i', jsonb_build_object('shares', jsonb_build_array(jsonb_build_object('userId', CASE u WHEN {leaves} THEN {stays} ELSE {leaves} END)))
            FROM unnest(ARRAY[{leaves}, {stays}]) u;
         INSERT INTO workflows (id, latest_revision, created_at, updated_at) SELECT 'wf-' || u, 1, now(), now() FROM unnest(ARRAY[{leaves}, {stays}]) u;
         INSERT INTO workflow_revisions (workflow_id, revision, config, source, updated_by, user_id, updated_at) SELECT 'wf-' || u, 1, jsonb_build_object(), 'portal', 'name-' || u, u, now() FROM unnest(ARRAY[{leaves}, {stays}]) u;
         INSERT INTO agents (id, created_by, created_at, workflows, disabled) SELECT 'agent-' || u, 'name-' || u, now(), ARRAY[]::text[], false FROM unnest(ARRAY[{leaves}, {stays}]) u;
         """);

    /// <summary>The tables with <paramref name="text"/> in any column.</summary>
    private Task<List<string>> Found(string text) => api.WithDb(async db =>
    {
        List<string> found = [];
        foreach (string table in await db.Database.SqlQuery<string>($"SELECT relname::text AS \"Value\" FROM pg_class WHERE relnamespace = 'public'::regnamespace AND relkind IN ('r', 'p') AND NOT relispartition ORDER BY relname").ToListAsync())
        {
#pragma warning disable EF1002 // The name comes from the database's own list.
            if (await db.Database.SqlQueryRaw<int>($"SELECT count(*)::int AS \"Value\" FROM \"{table}\" t WHERE strpos(t::text, {{0}}) > 0", text).SingleAsync() > 0)
#pragma warning restore EF1002
            {
                found.Add(table);
            }
        }
        return found;
    });

    private Task<string?> Forget(string user) => api.WithScope(async sp =>
    {
        await using AsyncServiceScope scope = sp.GetRequiredService<IServiceScopeFactory>().CreateWorkerScope();
        return await ActivatorUtilities.CreateInstance<PortalLeaver>(scope.ServiceProvider).ForgetAsync(user, default);
    });

    private async Task<List<JsonNode>> Copy(string user)
    {
        using HttpClient c = api.CreateClient();
        c.DefaultRequestHeaders.Authorization = new("Bearer", ApiFactory.PortalToken(["viewer"], user));
        using HttpResponseMessage r = await c.PostAsync("/api/v1/own-data", null);
        string text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, text);
        return [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!)];
    }

    [Fact]
    public async Task Someone_who_leaves_is_nowhere_any_more_and_nothing_changes_for_the_others()
    {
        await Fill("gone-1", "stays-1");
        Assert.NotEmpty(await Found("gone-1"));
        List<string> others = await Found("stays-1");

        Assert.Null(await Forget("gone-1"));
        await Forget("gone-1"); // Again, as after a restart.

        // The workflow and the agent have their own ids, which this test made from the name.
        await Sql($"DELETE FROM agents WHERE id = 'agent-gone-1'");
        await Sql($"DELETE FROM workflow_revisions WHERE workflow_id = 'wf-gone-1'");
        await Sql($"DELETE FROM workflows WHERE id = 'wf-gone-1'");
        Assert.Empty(await Found("gone-1"));
        // They had shared a board with each other, and that is over.
        Assert.Equal(others.Where(t => t != "dashboard_shares"), await Found("stays-1"));
        await api.WithDb(async db =>
        {
            // The month's tokens and what was changed are still counted and known.
            AssistantUsage used = await db.AssistantUsage.AsNoTracking().SingleAsync(u => u.UserId == "deleted");
            Assert.Equal((1, 10, 5), (used.Questions, used.InputTokens, used.OutputTokens));
            Assert.Equal(1, await db.PortalActions.CountAsync(a => a.UserId == "deleted"));
            Assert.Equal("name-stays-1", (await db.Agents.AsNoTracking().SingleAsync(a => a.Id == "agent-stays-1")).CreatedBy);
            return 0;
        });
        // Nobody else can change what was noted.
        await Assert.ThrowsAnyAsync<Exception>(() => Sql($"UPDATE portal_actions SET user_name = 'x'"));
    }

    [Fact]
    public async Task The_name_goes_out_of_what_the_installation_remembers()
    {
        await Fill("gone-2", "stays-2");
        await Forget("gone-2");
        await api.WithDb(async db =>
        {
            Assert.Equal("deleted", (await db.Agents.AsNoTracking().SingleAsync(a => a.Id == "agent-gone-2")).CreatedBy);
            WorkflowRevision r = await db.WorkflowRevisions.AsNoTracking().SingleAsync(x => x.WorkflowId == "wf-gone-2");
            Assert.Equal(("deleted", null), (r.UpdatedBy, r.UserId));
            return 0;
        });
    }

    [Fact]
    public async Task The_copy_has_everything_of_the_user_and_nothing_of_others()
    {
        await Fill("user-copy-1", "user-other-1");
        List<JsonNode> rows = await Copy("copy-1");
        Assert.Equal(
            ["Boards", "Boards you share", "Reports", "Groups", "Saved filters", "Ratings of the assistant's answers", "Use of the assistant", "What you changed", "Visits", "Boards shared with you"],
            rows.Select(r => r["part"]!.ToString()).Distinct());
        Assert.Equal("Board of user-other-1", rows.Single(r => r["part"]!.ToString() == "Boards shared with you")["row"]!["title"]!.ToString());
        Assert.DoesNotContain("name-user-other-1", string.Concat(rows.Select(r => r.ToJsonString())), StringComparison.Ordinal);
        Assert.Empty(PortalOwnData.All.Undecided(await api.WithDb(db => Task.FromResult(db.Model))));
    }

    [Fact]
    public async Task What_is_old_is_deleted()
    {
        await Sql(
            $"""
             INSERT INTO assistant_usage (day, user_id, model, user_name, questions, input_tokens, output_tokens) SELECT current_date - d, 'old', 'm', 'x', 1, 1, 1 FROM unnest(ARRAY[300, 400]) d;
             INSERT INTO assistant_feedback (id, user_id, user_name, rating, question, answer, created_at) SELECT gen_random_uuid(), 'old', 'x', 'up', 'q', 'a', now() - d * interval '1 day' FROM unnest(ARRAY[300, 400]) d;
             INSERT INTO portal_actions (time, user_id, user_name, action, target_type, target_id) SELECT now() - d * interval '1 day', 'old', 'x', 'a', 't', 'i' FROM unnest(ARRAY[300, 400]) d;
             """);
        await api.WithScope(async sp =>
        {
            await using AsyncServiceScope scope = sp.GetRequiredService<IServiceScopeFactory>().CreateWorkerScope();
            return await scope.ServiceProvider.GetRequiredService<RetentionService>().RunAsync(default);
        });
        await api.WithDb(async db =>
        {
            Assert.Equal((1, 1, 1), (await db.AssistantUsage.CountAsync(x => x.UserId == "old"), await db.AssistantFeedback.CountAsync(x => x.UserId == "old"), await db.PortalActions.CountAsync(x => x.UserId == "old")));
            return 0;
        });
        using HttpClient c = api.PortalClient("viewer");
        Assert.Equal([new("visits", 365), new("actions", 365), new("assistant", 365)], await c.GetFromJsonAsync<List<KeepingPeriod>>("/api/v1/keeping-periods"));
    }
}
