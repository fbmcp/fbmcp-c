// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Maintenance;
using Fbmcp.Api.Core.Portal;
using Fbmcp.Auth.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>Whoever gets into the database can change the record of what users changed, but not without leaving a trace.</summary>
public class SealedActionsTests(ApiFactory api) : IClassFixture<ApiFactory>, IAsyncLifetime
{
    public Task InitializeAsync() => Raw($"DELETE FROM portal_actions; UPDATE portal_action_chain SET seq = 0, seal = repeat('0', 64), deleted_through = 0, deleted_seal = NULL");

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>As the owner of the tables, who can switch the trigger off.</summary>
    private Task<int> Raw(FormattableString sql) => api.WithDb(async db =>
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"ALTER TABLE portal_actions DISABLE TRIGGER USER");
        await db.Database.ExecuteSqlAsync(sql);
        await db.Database.ExecuteSqlAsync($"ALTER TABLE portal_actions ENABLE TRIGGER USER");
        await tx.CommitAsync();
        return 0;
    });

    private Task<int> Record(string user, string action = "workflow.saved", string target = "w", JsonObject? data = null) => api.WithScope(async sp =>
    {
        await sp.GetRequiredService<PortalActionLog>().RecordAsync(new PortalUser(user, "name-" + user), action, "workflow", target, data, default);
        return 0;
    });

    private Task<ActivityCheck> Check() => api.WithScope(sp => sp.GetRequiredService<PortalActionLog>().CheckAsync(default));

    private async Task Three()
    {
        await Record("ada", data: new JsonObject { ["z"] = 1.50, ["a"] = "Ελλάδα 'x'", ["at"] = 1e3 });
        await Record("bob");
        await Record("ada", target: "last");
    }

    [Fact]
    public async Task What_was_recorded_fits_its_seals()
    {
        Assert.Equal((0, null), ((await Check()).Entries, (await Check()).Problem));
        await Three();
        ActivityCheck c = await Check();
        Assert.Equal((3, 3, null), (c.Entries, c.Last, c.Problem));
        Assert.Matches("^[0-9a-f]{64}$", c.Seal);
    }

    [Theory]
    [InlineData("UPDATE portal_actions SET user_id = 'eve' WHERE seq = 2", 2)]
    [InlineData("UPDATE portal_actions SET user_name = 'eve' WHERE seq = 2", 2)]
    [InlineData("UPDATE portal_actions SET action = 'x' WHERE seq = 2", 2)]
    [InlineData("UPDATE portal_actions SET target_id = 'x' WHERE seq = 2", 2)]
    [InlineData("UPDATE portal_actions SET time = time - interval '1 second' WHERE seq = 2", 2)]
    [InlineData("UPDATE portal_actions SET data = '{\"z\": 2}' WHERE seq = 1", 1)]
    [InlineData("UPDATE portal_actions SET data = '{\"z\": 2}', data_salt = NULL WHERE seq = 1", 1)]
    [InlineData("UPDATE portal_actions SET user_id = 'eve', who_salt = NULL WHERE seq = 2", 2)]
    [InlineData("DELETE FROM portal_actions WHERE seq = 2", 2)]
    [InlineData("DELETE FROM portal_actions WHERE seq = 1", 1)]
    [InlineData("DELETE FROM portal_actions WHERE seq = 3", 3)]
    [InlineData("DELETE FROM portal_actions", 1)]
    [InlineData("DELETE FROM portal_actions WHERE seq = 1; UPDATE portal_action_chain SET deleted_through = 1, deleted_seal = repeat('a', 64)", 2)]
    [InlineData("INSERT INTO portal_actions (time, user_id, user_name, action, target_type, target_id) VALUES (now(), 'eve', 'eve', 'a', 't', 'i')", 4)]
    public async Task A_change_in_the_database_shows(string sql, long at)
    {
        await Three();
        await Raw(System.Runtime.CompilerServices.FormattableStringFactory.Create(sql.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal)));
        ActivityCheck c = await Check();
        Assert.NotNull(c.Problem);
        Assert.Equal(at, c.ProblemAt);
    }

    [Fact]
    public async Task Only_what_is_kept_elsewhere_shows_that_the_newest_entry_was_taken_back()
    {
        await Three();
        ActivityCheck before = await Check();
        await Raw($"UPDATE portal_action_chain SET seq = 2, seal = (SELECT seal FROM portal_actions WHERE seq = 2); DELETE FROM portal_actions WHERE seq = 3");
        ActivityCheck after = await Check();
        Assert.Null(after.Problem);
        Assert.True(after.Last < before.Last);
    }

    [Fact]
    public async Task Somebody_who_leaves_goes_out_of_it_and_the_seals_still_fit()
    {
        await Three();
        await Record("bob", "dashboard.shared", data: new JsonObject { ["with"] = "ada" });
        await api.WithDb(db => db.Database.ExecuteSqlAsync($"SELECT fbmcpc_forget_person('ada')"));
        ActivityCheck c = await Check();
        Assert.Equal((4, null), (c.Entries, c.Problem));
        Assert.Equal(0, await api.WithDb(db => db.PortalActions.CountAsync(a => a.UserId == "ada" || a.UserName == "name-ada" || (a.UserId == "deleted" && a.WhoSalt != null))));
    }

    [Fact]
    public async Task Old_entries_go_and_the_rest_still_fits()
    {
        api.Time.Offset = TimeSpan.FromDays(-400);
        await Three();
        api.Time.Offset = TimeSpan.Zero;
        await Record("bob");
        await api.WithScope(async sp => await sp.GetRequiredService<RetentionService>().RunAsync(default));
        ActivityCheck c = await Check();
        Assert.Equal((1, 4, null), (c.Entries, c.Last, c.Problem));
        await Record("bob");
        Assert.Equal((2, 5, null), ((await Check()).Entries, (await Check()).Last, (await Check()).Problem));
    }

    [Fact]
    public async Task Many_at_once_stand_in_one_row()
    {
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Record("u" + i)));
        ActivityCheck c = await Check();
        Assert.Equal((20, 20, null), (c.Entries, c.Last, c.Problem));
    }

    [Fact]
    public async Task An_admin_can_ask()
    {
        await Three();
        using HttpClient admin = api.PortalClient("admin"), viewer = api.PortalClient("viewer");
        var c = await admin.GetFromJsonAsync<JsonObject>("/api/v1/activity/check");
        Assert.True(c!["ok"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(new Uri("/api/v1/activity/check", UriKind.Relative))).StatusCode);
    }
}
