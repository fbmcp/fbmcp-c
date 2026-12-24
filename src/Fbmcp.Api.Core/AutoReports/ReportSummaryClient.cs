// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Fbmcp.Api.Data;
using Microsoft.Extensions.Options;

namespace Fbmcp.Api.Core.AutoReports;

/// <summary>What fbmcp-assist answered: a text, or why there is none. <see cref="State"/> is one of <see cref="ReportAiStates"/>.</summary>
internal sealed record ReportSummaryAnswer(string State, string? Text, string? Note);

/// <summary>
/// Asks fbmcp-assist to write a report's summary from the report's own text. It sends no rows and no user's token, and
/// it never throws for a service that is off or fails: the report is complete without the summary.
/// </summary>
internal sealed class ReportSummaryClient(HttpClient http, IOptions<AssistOptions> options)
{
    public const string SecretHeader = "X-Fbmcp-Internal-Secret";
    public const int MaxText = 4000;

    private sealed record Request(string Preset, string Title, string Facts, string Notes);

    private sealed record Answer(string? Text);

    private sealed record Problem(string? Detail);

    public bool IsConfigured => options.Value is { BaseUrl.Length: > 0, Secret.Length: > 0 };

    public async Task<ReportSummaryAnswer> WriteAsync(string preset, string title, string facts, string notes, CancellationToken ct)
    {
        if (!IsConfigured) return new ReportSummaryAnswer(ReportAiStates.Off, null, "The AI assistant is not connected.");
        AssistOptions o = options.Value;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, o.TimeoutSeconds)));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(o.BaseUrl.TrimEnd('/') + "/"), "internal/v1/report-summary"))
            {
                Content = JsonContent.Create(new Request(preset, title, facts, notes)),
            };
            request.Headers.Add(SecretHeader, o.Secret);
            using HttpResponseMessage r = await http.SendAsync(request, timeout.Token);
            if (r.StatusCode == HttpStatusCode.Conflict) return new ReportSummaryAnswer(ReportAiStates.Off, null, "AI mode was off.");
            if (r.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                string? why = (await r.Content.ReadFromJsonAsync<Problem>(timeout.Token))?.Detail;
                return Failed(why ?? "The AI text did not match the report's numbers.");
            }
            if (!r.IsSuccessStatusCode) return Failed($"The AI assistant answered with {(int)r.StatusCode}.");
            string text = (await r.Content.ReadFromJsonAsync<Answer>(timeout.Token))?.Text?.Trim() ?? "";
            return text.Length is 0 or > MaxText ? Failed("The AI assistant sent no usable text.") : new ReportSummaryAnswer(ReportAiStates.Added, text, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failed("The AI assistant took too long.");
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or UriFormatException)
        {
            return Failed("The AI assistant could not be reached.");
        }
    }

    private static ReportSummaryAnswer Failed(string note) => new(ReportAiStates.Failed, null, note.Length <= 300 ? note : note[..300]);
}
