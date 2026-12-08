// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Fbmcp.Api.Hosting;

/// <summary>
/// Behind a reverse proxy every request comes from the proxy's address. <c>ForwardedHeaders:KnownProxies</c> lists the
/// proxies whose <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c> fbmcp-c believes, so the security log and the
/// rate limit see the real client address. Only the last hop is read, and only from a listed proxy: anyone else who
/// sends the header is ignored, so it cannot be used to hide or fake an address. Empty (the default): the headers are
/// never read (docs/features/auth.md).
/// </summary>
internal static class ProxyHeaders
{
    public static IPAddress[] Proxies(IConfiguration config) =>
        (config.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [])
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(p => IPAddress.TryParse(p.Trim(), out IPAddress? ip)
            ? ip
            : throw new InvalidOperationException($"ForwardedHeaders:KnownProxies: '{p}' is not an IP address."))
        .ToArray();

    public static void Add(IServiceCollection services, IConfiguration config)
    {
        IPAddress[] proxies = Proxies(config);
        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.ForwardLimit = 1;
            o.KnownProxies.Clear();
            o.KnownIPNetworks.Clear();
            foreach (IPAddress ip in proxies)
            {
                o.KnownProxies.Add(ip);
                // A proxy on an IPv4 network can reach a dual-stack listener as ::ffff:a.b.c.d.
                if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    o.KnownProxies.Add(ip.MapToIPv6());
                }
            }
        });
    }

    /// <summary>Reads the headers only when a proxy is listed: with an empty list ASP.NET would trust everyone.</summary>
    public static IApplicationBuilder UseProxyHeaders(this IApplicationBuilder app, IConfiguration config) =>
        Proxies(config).Length == 0 ? app : app.UseForwardedHeaders();
}
