// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>
/// The API with a small rate limit, every log line captured, and the reverse proxy at 10.0.0.5. The test server has
/// no network, so the header <c>X-Test-Peer</c> sets the address a request comes from.
/// </summary>
public sealed class LimitedApiFactory : ApiFactory
{
    public const string Proxy = "10.0.0.5";

    public ConcurrentQueue<string> Logs { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("RateLimit:ApiPerMinute", "3");
        builder.UseSetting("ForwardedHeaders:KnownProxies:0", Proxy);
        builder.ConfigureLogging(l => l.AddProvider(new CapturingLogs(Logs)));
        builder.ConfigureServices(s => s.AddSingleton<IStartupFilter, PeerAddress>());
    }

    private sealed class PeerAddress : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, n) =>
            {
                if (http.Request.Headers.TryGetValue("X-Test-Peer", out var peer))
                {
                    http.Connection.RemoteIpAddress = IPAddress.Parse(peer.ToString());
                }
                return n(http);
            });
            next(app);
        };
    }
}

public class SecurityTests(LimitedApiFactory api) : IClassFixture<LimitedApiFactory>
{
    [Fact]
    public async Task Each_portal_user_may_send_only_so_many_requests_a_minute()
    {
        using HttpClient bob = api.PortalClient("viewer");
        bob.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.PortalToken(["viewer"], "bob"));
        for (int i = 0; i < 3; i++)
        {
            using HttpResponseMessage ok = await bob.GetAsync("/api/v1/licenses");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
        using HttpResponseMessage over = await bob.GetAsync("/api/v1/licenses");
        Assert.Equal(HttpStatusCode.TooManyRequests, over.StatusCode);
        Assert.Equal("60", over.Headers.GetValues("Retry-After").Single());
        Assert.Contains(api.Logs, l => l.StartsWith("Fbmcp.Security security rate-limited GET /api/v1/licenses user=user-bob", StringComparison.Ordinal));

        // Another user has a limit of their own.
        using HttpClient carol = api.CreateClient();
        carol.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.PortalToken(["viewer"], "carol"));
        using HttpResponseMessage other = await carol.GetAsync("/api/v1/licenses");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task Refused_requests_are_logged_as_security_events_without_the_query()
    {
        using HttpClient anonymous = api.CreateClient();
        using HttpResponseMessage r = await anonymous.GetAsync("/api/v1/workflows?secret=abc");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);

        using HttpClient dave = api.CreateClient();
        dave.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiFactory.PortalToken(["viewer"], "dave"));
        using HttpResponseMessage f = await dave.GetAsync("/api/v1/usage");
        Assert.Equal(HttpStatusCode.Forbidden, f.StatusCode);

        Assert.Contains(api.Logs, l => l.StartsWith("Fbmcp.Security security unauthenticated GET /api/v1/workflows user=-", StringComparison.Ordinal));
        Assert.Contains(api.Logs, l => l.StartsWith("Fbmcp.Security security forbidden GET /api/v1/usage user=user-dave", StringComparison.Ordinal));
        Assert.DoesNotContain(api.Logs, l => l.Contains("secret=abc", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_client_address_comes_from_the_trusted_proxy_only()
    {
        using HttpClient c = api.CreateClient();

        using var viaProxy = new HttpRequestMessage(HttpMethod.Get, "/api/v1/agents");
        viaProxy.Headers.Add("X-Test-Peer", LimitedApiFactory.Proxy);
        viaProxy.Headers.Add("X-Forwarded-For", "203.0.113.9");
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(viaProxy)).StatusCode);
        Assert.Contains(api.Logs, l => l.Contains("GET /api/v1/agents user=- agent=- ip=203.0.113.9", StringComparison.Ordinal));

        // Anyone else who sends the header is logged with their own address.
        using var direct = new HttpRequestMessage(HttpMethod.Get, "/api/v1/dashboards");
        direct.Headers.Add("X-Test-Peer", "192.0.2.77");
        direct.Headers.Add("X-Forwarded-For", "198.51.100.1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.SendAsync(direct)).StatusCode);
        Assert.Contains(api.Logs, l => l.Contains("GET /api/v1/dashboards user=- agent=- ip=192.0.2.77", StringComparison.Ordinal));
        Assert.DoesNotContain(api.Logs, l => l.Contains("198.51.100.1", StringComparison.Ordinal));
    }
}
