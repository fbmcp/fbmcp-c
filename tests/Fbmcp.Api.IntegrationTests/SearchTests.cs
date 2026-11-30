// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>The API with the test embedder turned on.</summary>
public sealed class EmbeddingApi : ApiFactory
{
    public EmbeddingApi() => Embedder = new BagOfWordsEmbedder();
}

public class SearchTests(EmbeddingApi api) : IClassFixture<EmbeddingApi>
{
    private async Task<string> Seed()
    {
        using HttpClient a = await api.AgentClient("se-" + Guid.NewGuid().ToString("N")[..6]);
        string agent = (await api.WithDb(db => db.Agents.OrderByDescending(x => x.CreatedAt).Select(x => x.Id).FirstAsync()));
        string run1 = Ids.NewUlid(DateTimeOffset.UtcNow), run2 = Ids.NewUlid(DateTimeOffset.UtcNow);
        await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0,
            Rows.Detail(agent, run1, "worker-3: timeout after 30s waiting for printer spooler", line: 1),
            Rows.Detail(agent, run1, "worker-7: timeout after 45s waiting for printer spooler", line: 2),
            Rows.Detail(agent, run1, "cash drawer opened by operator 17", line: 3, terminal: "T07")));
        // The same event again in another run (another workflow found it).
        await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0, Rows.Detail(agent, run2, "worker-3: timeout after 30s waiting for printer spooler", line: 1)));
        return run1;
    }

    private async Task<long> RowId(string runId, long line) =>
        await api.WithDb(db => db.ReportRows.Where(r => r.RunId == runId && r.Line == line).Select(r => r.Id).FirstAsync());

    private async Task WaitForVectors()
    {
        for (int i = 0; i < 100; i++)
        {
            long missing = await api.WithDb(db => db.EmbeddingTexts.LongCountAsync(t => !db.Embeddings.Any(e => e.TextId == t.Id)));
            if (missing == 0 && await api.WithDb(db => db.EmbeddingModels.AnyAsync(m => m.Status == EmbeddingModelStatus.Active)))
            {
                return;
            }
            await Task.Delay(100);
        }
        Assert.Fail("the embedding job did not index the texts");
    }

    [Fact]
    public async Task Same_event_and_similar_text_find_their_rows()
    {
        string run = await Seed();
        using HttpClient v = api.PortalClient("viewer");
        long first = await RowId(run, 1);

        JsonObject same = (await v.GetFromJsonAsync<JsonObject>($"/api/v1/rows/{first}/same-event"))!;
        Assert.Single(same["rows"]!.AsArray());
        Assert.NotEqual(run, same["rows"]![0]!["runId"].S());

        JsonObject similar = (await v.GetFromJsonAsync<JsonObject>($"/api/v1/rows/{first}/similar-text?runId={run}"))!;
        Assert.Equal("found", similar["outcome"].S());
        JsonArray rows = similar["rows"]!.AsArray();
        Assert.Contains(rows, r => r!["line"]!.GetValue<long>() == 2);
        Assert.DoesNotContain(rows, r => r!["line"]!.GetValue<long>() == 3);

        Assert.Equal(HttpStatusCode.NotFound, (await v.GetAsync("/api/v1/rows/999999999/similar-text")).StatusCode);
    }

    [Fact]
    public async Task Similar_meaning_and_questions_use_the_embeddings()
    {
        string run = await Seed();
        await WaitForVectors();
        using HttpClient v = api.PortalClient("viewer");

        JsonObject near = (await v.GetFromJsonAsync<JsonObject>($"/api/v1/rows/{await RowId(run, 1)}/similar-meaning?runId={run}&limit=5"))!;
        Assert.Equal("found", near["outcome"].S());
        Assert.Equal(2, near["rows"]![0]!["line"]!.GetValue<long>()); // Shares the text: distance 0.

        using HttpResponseMessage r = await v.PostAsJsonAsync("/api/v1/rows/ask", new { question = "cash drawer opened", limit = 3 });
        JsonObject ask = (await r.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("found", ask["outcome"].S());
        Assert.Contains("cash drawer", ask["rows"]![0]!["raw"].S(), StringComparison.Ordinal);

        JsonArray models = (await v.GetFromJsonAsync<JsonArray>("/api/v1/embeddings/models"))!;
        Assert.Equal("active", models.Single()!["status"].S());
    }
}
