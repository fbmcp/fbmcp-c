// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Agents;
using Fbmcp.Auth;
using Fbmcp.Api.Core.Licensing;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>Real time plus an offset the tests can move, so lease and session rules can be tested without waiting.</summary>
public sealed class ShiftedTime : TimeProvider
{
    public TimeSpan Offset { get; set; }

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Offset;
}

/// <summary>
/// The API on its own throwaway database. The server is FBMCPC_TEST_POSTGRES (default: localhost),
/// for example a local PostgreSQL 17+.
/// Keycloak tokens are signed with a test key instead of fetched keys.
/// </summary>
public class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string Issuer = "https://keycloak.test/realms/fbmcp";
    private static readonly SymmetricSecurityKey SigningKey = new(Encoding.UTF8.GetBytes("fbmcp-c-integration-tests-signing-key-0123456789"));

    private readonly string _database = "fbmcpc_test_" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _server = Environment.GetEnvironmentVariable("FBMCPC_TEST_POSTGRES") ?? "Host=localhost";

    public ShiftedTime Time { get; } = new();

    /// <summary>False: the host starts without fbmcp-c and daph licenses (the licensing tests).</summary>
    protected virtual bool Licensed => true;

    private readonly string _licenseDir = Path.Combine(Path.GetTempPath(), "fbmcpc_test_licenses_" + Guid.NewGuid().ToString("N")[..12]);

    public string ConnectionString => new NpgsqlConnectionStringBuilder(_server) { Database = _database }.ConnectionString;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Database", ConnectionString);
        builder.UseSetting("Database:MigrateOnStartup", "true");
        builder.UseSetting("Auth:ServiceUrl", "http://fbmcp-a.test");
        builder.UseSetting("Auth:ServiceSecret", TestAuthApiClient.Secret);
        builder.UseSetting("Auth:Audience", "fbmcp-c");
        builder.UseSetting("Work:ExpiryCheckSeconds", "3600");
        builder.UseSetting("Work:PollCheckMilliseconds", "100");
        // No reports by themselves: the tests of automatic reports run a round when they need one.
        builder.UseSetting("AutoReports:Enabled", "false");
        // Alerts are evaluated when a test asks for it.
        builder.UseSetting("Alerts:Enabled", "false");
        // Runs are deduped when a test asks for it: the job would get to them first.
        builder.UseSetting("Dedupe:IntervalSeconds", "86400");
        // Homes are matched when a test asks for it.
        builder.UseSetting("Homes:IntervalSeconds", "86400");
        // Licenses from a fresh folder, never ./licenses. TestLicenses clears FBMCP_C_LICENSE / DAPH_LICENSE at start.
        Directory.CreateDirectory(_licenseDir);
        builder.UseSetting("License:Dir", _licenseDir);
        builder.UseSetting("License:RefreshSeconds", "3600");
        if (Licensed)
        {
            File.WriteAllText(Path.Combine(_licenseDir, "fbmcp-c.lic"), TestLicenses.Real("fbmcp-c"));
            File.WriteAllText(Path.Combine(_licenseDir, "daph.lic"), TestLicenses.Real("daph"));
        }
        builder.ConfigureServices(s =>
        {
            s.RemoveAll<TimeProvider>();
            s.AddSingleton<TimeProvider>(Time);
            // fbmcp-a, in memory: the portal tokens the tests sign are the ones it would check.
            s.RemoveAll<AuthApiClient>();
            s.AddSingleton<AuthApiClient, TestAuthApiClient>();
        });
    }

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_server) { Database = "postgres" }.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"CREATE DATABASE {_database}", conn);
        await cmd.ExecuteNonQueryAsync();
        _ = Server; // Starts the host: migrations run, partitions are made.
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_server) { Database = "postgres" }.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS {_database} WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
        if (Directory.Exists(_licenseDir))
        {
            Directory.Delete(_licenseDir, recursive: true);
        }
    }

    /// <summary>Runs <paramref name="work"/> with services from a fresh scope.</summary>
    public async Task<T> WithScope<T>(Func<IServiceProvider, Task<T>> work)
    {
        await using AsyncServiceScope scope = Services.CreateAsyncScope();
        return await work(scope.ServiceProvider);
    }

    public Task<T> WithDb<T>(Func<FbmcpDbContext, Task<T>> work) => WithScope(sp => work(sp.GetRequiredService<FbmcpDbContext>()));

    /// <summary>Creates an agent and a token for it, and returns a client that sends the token.</summary>
    public async Task<HttpClient> AgentClient(string agentId, bool apiKeyHeader = false)
    {
        string token = await NewAgentToken(agentId);
        HttpClient c = CreateClient();
        if (apiKeyHeader)
        {
            c.DefaultRequestHeaders.Add(AgentTokenHandler.ApiKeyHeader, token);
        }
        else
        {
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return c;
    }

    /// <summary>
    /// An agent client whose agent has registered <paramref name="workflows"/> plus Rows' default "wf-rows", as
    /// <c>POST /agents/{id}/register</c> would record them. fbmcp-c refuses ingest for any other workflow.
    /// </summary>
    public async Task<HttpClient> IngestClient(string agentId, params string[] workflows)
    {
        HttpClient c = await AgentClient(agentId);
        List<string> list = [.. workflows.Append("wf-rows").Distinct(StringComparer.Ordinal)];
        await WithDb(db => db.Agents.Where(a => a.Id == agentId).ExecuteUpdateAsync(x => x.SetProperty(a => a.Workflows, list)));
        return c;
    }

    public Task<string> NewAgentToken(string agentId) => WithScope(async sp =>
    {
        await sp.GetRequiredService<AgentRegistry>().CreateAsync(agentId, null, "tests", default);
        var created = await sp.GetRequiredService<CredentialService>().CreateAsync(agentId, "test", null, "tests", default);
        return created!.Value.Token;
    });

    /// <summary>A client with a Keycloak-style access token carrying these client roles.</summary>
    public HttpClient PortalClient(params string[] roles)
    {
        HttpClient c = CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", PortalToken(roles));
        return c;
    }

    public static string PortalToken(string[] roles, string user = "alice") => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = Issuer,
        Audience = "fbmcp-c",
        Expires = DateTime.UtcNow.AddHours(1),
        SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
        Subject = new ClaimsIdentity([new Claim("sub", "user-" + user), new Claim("preferred_username", user)]),
        Claims = new Dictionary<string, object>
        {
            ["resource_access"] = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["fbmcp-c"] = new { roles } }),
        },
    });
}
