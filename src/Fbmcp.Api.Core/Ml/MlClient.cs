// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Core.Ml;

/// <summary>Result of a single call to fbmcp-ml. Never throws for network or service-down errors.</summary>
public sealed record MlCallResult(int StatusCode, JsonNode? Body, string? Error)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;
}

/// <summary>Availability of the optional fbmcp-ml service.</summary>
public sealed record MlStatusResult(bool Configured, bool Reachable, string? Version);

/// <summary>
/// Internal HTTP client for the optional fbmcp-ml engine. Only fbmcp-c calls fbmcp-ml; daph reads results through
/// fbmcp-c's operator API so auth, RBAC, and aggregates-only boundaries stay enforced.
/// </summary>
public sealed class MlClient(HttpClient http, IOptions<MlOptions> options)
{
    private sealed record HealthBody(string? Status, string? Version);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(options.Value.BaseUrl);

    public async Task<MlStatusResult> GetStatusAsync(CancellationToken ct)
    {
        if (!IsConfigured) return new MlStatusResult(false, false, null);
        MlOptions o = options.Value;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, BuildUri(o.BaseUrl, "healthz"));
            using HttpResponseMessage resp = await http.SendAsync(req, timeout.Token);
            if (!resp.IsSuccessStatusCode) return new MlStatusResult(true, false, null);
            HealthBody? body = await resp.Content.ReadFromJsonAsync<HealthBody>(timeout.Token);
            return new MlStatusResult(true, true, body?.Version);
        }
        catch (Exception e) when (e is OperationCanceledException or HttpRequestException or JsonException or UriFormatException)
        {
            return new MlStatusResult(true, false, null);
        }
    }

    public Task<MlCallResult> GetAsync(string relativePath, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, relativePath, null, ct);

    public Task<MlCallResult> PostAsync(string relativePath, JsonNode payload, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, relativePath, payload, ct);

    public Task<MlCallResult> DeleteAsync(string relativePath, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, relativePath, null, ct);

    private async Task<MlCallResult> SendAsync(HttpMethod method, string relativePath, JsonNode? payload, CancellationToken ct)
    {
        if (!IsConfigured)
        {
            return new MlCallResult((int)HttpStatusCode.ServiceUnavailable, null, "The ML engine (fbmcp-ml) is not configured.");
        }

        MlOptions o = options.Value;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, o.TimeoutSeconds)));

        try
        {
            using var req = new HttpRequestMessage(method, BuildUri(o.BaseUrl, relativePath));
            if (!string.IsNullOrWhiteSpace(o.Secret))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", o.Secret);
            }
            if (payload is not null)
            {
                req.Content = JsonContent.Create(payload);
            }

            using HttpResponseMessage resp = await http.SendAsync(req, timeout.Token);
            int code = (int)resp.StatusCode;
            if (resp.StatusCode == HttpStatusCode.NoContent)
            {
                return new MlCallResult(code, null, null);
            }

            string raw = await resp.Content.ReadAsStringAsync(timeout.Token);
            JsonNode? parsed = null;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try { parsed = JsonNode.Parse(raw); }
                catch (JsonException) { parsed = null; }
            }

            if (resp.IsSuccessStatusCode)
            {
                return new MlCallResult(code, parsed, null);
            }

            string? detail = parsed?["detail"]?.ToString();
            return new MlCallResult(code, parsed, detail ?? $"fbmcp-ml answered with HTTP {code}.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new MlCallResult((int)HttpStatusCode.GatewayTimeout, null, "The ML engine timed out.");
        }
        catch (Exception e) when (e is HttpRequestException or UriFormatException)
        {
            return new MlCallResult((int)HttpStatusCode.BadGateway, null, "The ML engine could not be reached.");
        }
    }

    private static Uri BuildUri(string baseUrl, string relativePath) =>
        new(new Uri(baseUrl.TrimEnd('/') + "/"), relativePath.TrimStart('/'));
}
