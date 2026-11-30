// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Fbmcp.Api.Auth;
using Fbmcp.Api.Core.Agents;
using Fbmcp.Api.Core.Embeddings;
using Fbmcp.Api.Data;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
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
/// for example a local PostgreSQL 17+ with pgvector (docs/plan.md 3.3).
/// Keycloak tokens are signed with a test key instead of fetched keys.
/// </summary>
public class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string Issuer = "https://keycloak.test/realms/fbmcp";
    private static readonly SymmetricSecurityKey SigningKey = new(Encoding.UTF8.GetBytes("fbmcp-c-integration-tests-signing-key-0123456789"));

    private readonly string _database = "fbmcpc_test_" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _server = Environment.GetEnvironmentVariable("FBMCPC_TEST_POSTGRES") ?? "Host=localhost";

    public ShiftedTime Time { get; } = new();

    public string ConnectionString => new NpgsqlConnectionStringBuilder(_server) { Database = _database }.ConnectionString;

    /// <summary>Embedder for the tests; set before the host starts to turn embeddings on.</summary>
    public IEmbedder? Embedder { get; set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Database", ConnectionString);
        builder.UseSetting("Database:MigrateOnStartup", "true");
        builder.UseSetting("Keycloak:Authority", "");
        builder.UseSetting("Keycloak:RequireHttpsMetadata", "false");
        builder.UseSetting("Work:ExpiryCheckSeconds", "3600");
        builder.UseSetting("Work:PollCheckMilliseconds", "100");
        builder.UseSetting("Embeddings:IdleSeconds", "1");
        builder.ConfigureServices(s =>
        {
            s.RemoveAll<TimeProvider>();
            s.AddSingleton<TimeProvider>(Time);
            s.RemoveAll<IEmbedderProvider>();
            s.AddSingleton<IEmbedderProvider>(new FixedEmbedderProvider(Embedder));
            s.PostConfigure<JwtBearerOptions>(KeycloakSetup.Scheme, o =>
            {
                o.Authority = null;
                o.Configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
                o.TokenValidationParameters.ValidIssuer = Issuer;
                o.TokenValidationParameters.IssuerSigningKey = SigningKey;
                o.TokenValidationParameters.ValidAudience = "fbmcp-c";
            });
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

    private sealed class FixedEmbedderProvider(IEmbedder? embedder) : IEmbedderProvider
    {
        public IEmbedder? Embedder => embedder;
    }
}

/// <summary>A deterministic embedder for tests: hashed bag of words, unit length. Shared words make texts near.</summary>
public sealed class BagOfWordsEmbedder : IEmbedder
{
    public string ModelId => "test-bow";
    public int Dimensions => 64;
    public string FileSha256 => new('0', 64);

    public float[][] Embed(IReadOnlyList<string> texts) => texts.Select(t =>
    {
        float[] v = new float[Dimensions];
        foreach (string w in t.ToLowerInvariant().Split([' ', '|', ':', ',', '.'], StringSplitOptions.RemoveEmptyEntries))
        {
            v[(int)(System.IO.Hashing.XxHash32.HashToUInt32(Encoding.UTF8.GetBytes(w)) % (uint)Dimensions)] += 1;
        }
        float n = MathF.Sqrt(v.Sum(x => x * x));
        return n == 0 ? v : v.Select(x => x / n).ToArray();
    }).ToArray();
}
