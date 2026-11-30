// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Embeddings;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace Fbmcp.Api.IntegrationTests;

/// <summary>
/// The real ONNX model (all-MiniLM-L6-v2, docs/deploy.md 6). It is not in the repository: these tests run
/// when FBMCPC_TEST_MODEL, or models/all-minilm-l6-v2 in the repository, holds model.onnx and vocab.txt,
/// and pass with a note otherwise.
/// </summary>
internal static class RealModel
{
    public static string? Path
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("FBMCPC_TEST_MODEL");
            if (env is not null)
            {
                return Directory.Exists(env) ? env : null;
            }
            DirectoryInfo? d = new(AppContext.BaseDirectory);
            while (d is not null && !File.Exists(System.IO.Path.Combine(d.FullName, "fbmcp-c.slnx")))
            {
                d = d.Parent;
            }
            string p = System.IO.Path.Combine(d?.FullName ?? "", "models", "all-minilm-l6-v2");
            return File.Exists(System.IO.Path.Combine(p, "model.onnx")) ? p : null;
        }
    }

    internal static OnnxEmbedder? Load() => Path is { } p ? new OnnxEmbedder(new EmbeddingsOptions { ModelPath = p }) : null;
}

public sealed class RealModelApi : ApiFactory
{
    public RealModelApi() => Embedder = RealModel.Load();
}

public class RealModelTests(RealModelApi api, ITestOutputHelper output) : IClassFixture<RealModelApi>
{
    private static double Cos(float[] a, float[] b) => a.Zip(b, (x, y) => (double)x * y).Sum();

    [Fact]
    public void The_model_gives_unit_vectors_that_put_alike_lines_near()
    {
        if (api.Embedder is not OnnxEmbedder e)
        {
            output.WriteLine("No model: set FBMCPC_TEST_MODEL or put it in models/all-minilm-l6-v2 (docs/deploy.md 6).");
            return;
        }
        Assert.Equal(384, e.Dimensions);
        float[][] v = e.Embed([
            "terminal: T1 | file: setup.log | level: error | timeout after <num>s waiting for printer spooler",
            "terminal: T2 | file: setup.log | level: warn | printer spooler did not answer within <num> seconds",
            "terminal: T1 | file: pos.log | level: info | cash drawer opened by operator <num>",
        ]);
        Assert.All(v, x => Assert.Equal(1.0, Math.Sqrt(x.Sum(f => (double)f * f)), 3));
        double near = Cos(v[0], v[1]), far = Cos(v[0], v[2]);
        output.WriteLine($"cos(timeout, spooler) = {near:F3}, cos(timeout, cash drawer) = {far:F3}");
        Assert.True(near > far + 0.1, $"near {near:F3} is not clearly above far {far:F3}");

        // Same input, same vector: indexing is repeatable.
        Assert.Equal(v[0], e.Embed([
            "terminal: T1 | file: setup.log | level: error | timeout after <num>s waiting for printer spooler"])[0]);

        var texts = Enumerable.Range(0, 256).Select(i => $"terminal: T{i % 9} | file: app.log | level: warn | event {i} took longer than expected on queue {i % 7}").ToList();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < texts.Count; i += 64)
        {
            e.Embed(texts.Skip(i).Take(64).ToList());
        }
        output.WriteLine($"256 texts in {sw.ElapsedMilliseconds} ms ({texts.Count * 1000.0 / Math.Max(1, sw.ElapsedMilliseconds):F0} texts/s, batches of 64)");
    }

    [Fact]
    public async Task Questions_find_the_rows_that_mean_the_same()
    {
        if (api.Embedder is null)
        {
            output.WriteLine("No model: skipped.");
            return;
        }
        using HttpClient a = await api.AgentClient("rm-a");
        string run = Ids.NewUlid(DateTimeOffset.UtcNow);
        await a.PostAsJsonAsync("/ingest/rows", Rows.Batch(0,
            Rows.Detail("rm-a", run, "printer spooler did not respond, print job 4711 timed out", line: 1),
            Rows.Detail("rm-a", run, "cash drawer opened by operator 17", line: 2),
            Rows.Detail("rm-a", run, "card reader firmware update finished", line: 3)));
        for (int i = 0; i < 200 && await api.WithDb(db => db.EmbeddingTexts.AnyAsync(t => !db.Embeddings.Any(x => x.TextId == t.Id))); i++)
        {
            await Task.Delay(100);
        }
        using HttpClient v = api.PortalClient("viewer");
        JsonObject r = (await (await v.PostAsJsonAsync("/api/v1/rows/ask", new { question = "printing problems", limit = 3 })).Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("found", r["outcome"].S());
        Assert.Contains("printer", r["rows"]![0]!["raw"].S(), StringComparison.Ordinal);
        output.WriteLine(string.Join("\n", r["rows"]!.AsArray().Select(x => $"{x!["distance"]}: {x["raw"]}")));
    }
}
