// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Hashing;
using Fbmcp.Api.Core.Search;

namespace Fbmcp.Api.Tests;

public class RowHashTests
{
    private static RowEvent Event(JsonObject e) => new(
        (JsonObject)e["attrs"]!.DeepClone(), e["date"]?.GetValue<string>(), e["file"]!.GetValue<string>(), e["inner"]!.GetValue<string>(),
        e["line"]!.GetValue<long>(), e["raw"]!.GetValue<string>(), e["terminal"]!.GetValue<string>(), e["time"]?.GetValue<string>(),
        e["ts"]?.GetValue<long>());

    [Fact]
    public void Vectors_give_the_recorded_values()
    {
        var doc = (JsonObject)JsonNode.Parse(File.ReadAllText(TestData.Path("row-hash-vectors.json")))!;
        bool update = Environment.GetEnvironmentVariable("FBMCPC_UPDATE_VECTORS") == "1";
        foreach (JsonObject v in doc["vectors"]!.AsArray().Cast<JsonObject>())
        {
            RowEvent e = Event((JsonObject)v["event"]!);
            string hash = RowHashes.RowHash(e);
            string sim = RowHashes.Describe(RowHashes.SimHash(e));
            string text = RowHashes.EmbeddingText(e);
            if (update)
            {
                v["rowHash"] = hash;
                v["rowSimhash"] = sim;
                v["embeddingText"] = text;
                continue;
            }
            Assert.Equal(v["rowHash"]!.GetValue<string>(), hash);
            Assert.Equal(v["rowSimhash"]!.GetValue<string>(), sim);
            Assert.Equal(v["embeddingText"]!.GetValue<string>(), text);
        }
        if (update)
        {
            File.WriteAllText(TestData.SourcePath("row-hash-vectors.json"),
                doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
        }
    }

    [Fact]
    public void Row_hash_is_sha256_of_sorted_compact_json()
    {
        // Built by hand, independent of CanonicalJson: keys in ordinal order, no whitespace.
        var e = new RowEvent(new JsonObject { ["b"] = "2", ["a"] = "1" }, "2026-11-30", "f.log", "", 7, "x \"q\" é", "T1", "10:00:00.000", 5);
        const string expected = "{\"attrs\":{\"a\":\"1\",\"b\":\"2\"},\"date\":\"2026-11-30\",\"file\":\"f.log\",\"inner\":\"\",\"line\":7," +
                                "\"raw\":\"x \\\"q\\\" é\",\"terminal\":\"T1\",\"time\":\"10:00:00.000\",\"ts\":5}";
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(expected))), RowHashes.RowHash(e));
    }

    [Fact]
    public void Run_context_is_not_part_of_the_hash_but_every_detail_is()
    {
        var a = new RowEvent([], "2026-11-30", "f.log", "", 1, "boom", "T1", "10:00:00.000", 1);
        Assert.Equal(RowHashes.RowHash(a), RowHashes.RowHash(a with { Attrs = [] }));
        Assert.NotEqual(RowHashes.RowHash(a), RowHashes.RowHash(a with { Terminal = "T2" }));
        Assert.NotEqual(RowHashes.RowHash(a), RowHashes.RowHash(a with { Time = "10:00:00.001" }));
        Assert.NotEqual(RowHashes.RowHash(a), RowHashes.RowHash(a with { Inner = "x.cab" }));
        Assert.NotEqual(RowHashes.RowHash(a), RowHashes.RowHash(a with { Attrs = new JsonObject { ["k"] = "v" } }));
    }

    [Fact]
    public void Same_statement_is_near_and_unrelated_line_is_far()
    {
        var doc = (JsonObject)JsonNode.Parse(File.ReadAllText(TestData.Path("row-hash-vectors.json")))!;
        List<RowEvent> v = doc["vectors"]!.AsArray().Select(x => Event((JsonObject)x!["event"]!)).ToList();
        int near = RowSearchService.BitDistance(RowHashes.SimHash(v[0]), RowHashes.SimHash(v[1]));
        int far = RowSearchService.BitDistance(RowHashes.SimHash(v[0]), RowHashes.SimHash(v[4]));
        Assert.True(near <= RowSearchService.MaxSimhashDistance, $"same statement differs in {near} bits");
        Assert.True(far > 12, $"unrelated line differs in only {far} bits");
    }

    [Theory]
    [InlineData("2026-11-30T10:00:00.123+02:00 ok", "<ts> ok")]
    [InlineData("at 10:00:01,5 done", "at <ts> done")]
    [InlineData("id 5f2b1c9e-0a41-4c3e-9d1b-7e2f6a8b9c0d", "id <guid>")]
    [InlineData("from 192.168.1.20 and fe80:0:0:0:1:2:3:4", "from <ip> and <ip>")]
    [InlineData("code 0x80070005 hash DEADBEEF12", "code <hex> hash <hex>")]
    [InlineData("Took 1.5 s, retry 3", "took <num> s, retry <num>")]
    [InlineData("worker-3", "worker-<num>")]
    public void Masker_replaces_changing_parts(string input, string expected) => Assert.Equal(expected, Masker.Mask(input));

    [Fact]
    public void Embedding_text_leaves_out_date_and_time()
    {
        var e = new RowEvent(new JsonObject { ["level"] = "WARN" }, "2026-11-30", "a/b/app.log", "", 1, "disk 91% full", "T1", "10:00:00.000", 1);
        Assert.Equal("terminal: T1 | file: app.log | level: warn | disk <num>% full", RowHashes.EmbeddingText(e));
    }
}
