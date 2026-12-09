// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core;
using Fbmcp.Api.Core.Audit;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Maintenance;
using Fbmcp.Api.Core.Runs;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Tests;

public class AuditChainCheckTests
{
    private static List<JsonObject> Trail() =>
        File.ReadAllLines(TestData.Path("audit/fbmcp-w-trail.ndjson")).Where(l => l.Length > 0)
            .Select(l => (JsonObject)JsonNode.Parse(l)!).ToList();

    [Fact]
    public void Every_entry_of_a_real_fbmcp_w_trail_chains()
    {
        string prev = AuditGenesis.Hash;
        foreach (JsonObject e in Trail())
        {
            Assert.Null(AuditChainService.Check(e, prev));
            prev = e["hash"]!.GetValue<string>();
        }
    }

    [Fact]
    public void Changed_content_and_wrong_link_are_found()
    {
        List<JsonObject> t = Trail();
        JsonObject changed = (JsonObject)t[1].DeepClone();
        changed["data"]!["errors"] = 1;
        Assert.Equal("the entry's content does not match its hash", AuditChainService.Check(changed, t[0]["hash"]!.GetValue<string>()));
        Assert.Equal("the entry's prevHash is not the previous entry's hash", AuditChainService.Check(t[2], t[0]["hash"]!.GetValue<string>()));
    }

    [Fact]
    public void Stored_raw_line_is_the_line_fbmcp_w_wrote()
    {
        string line = File.ReadAllLines(TestData.Path("audit/fbmcp-w-trail.ndjson"))[0];
        Assert.Equal(line, Fbmcp.Api.Core.Json.CanonicalJson.ToText(JsonNode.Parse(line)));
    }
}

public class ConfigEnvelopeTests
{
    private static EnvelopeResult Check(string json) => ConfigEnvelope.Check("driver-logs", JsonNode.Parse(json), 1, 1024 * 1024);

    [Fact]
    public void A_full_workflow_passes_with_its_unknown_keys_as_warnings()
    {
        EnvelopeResult r = Check("""{"schemaVersion":1,"id":"driver-logs","revision":7,"$schema":"x","parse":{"parser":"pattern"},"future":{}}""");
        Assert.True(r.Ok);
        Assert.False(r.Config.ContainsKey("revision"));
        Assert.False(r.Config.ContainsKey("$schema"));
        Assert.Contains(r.Warnings, w => w.Contains("\"future\"", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""[]""", "config must be a JSON object")]
    [InlineData("""{"id":"other"}""", "id must be the string \"driver-logs\"")]
    [InlineData("""{"schemaVersion":0}""", "schemaVersion must be an integer of 1 or more")]
    [InlineData("""{"extract":[]}""", "extract must be an object")]
    [InlineData("""{"description":5}""", "description must be a string or null")]
    [InlineData("""{"categories":[]}""", "categories must be an object")]
    public void Shape_errors_are_refused(string json, string error) => Assert.Contains(error, Check(json).Errors);

    [Fact]
    public void Categories_are_an_object_with_entries_and_reporters_as_fbmcp_w_has_them()
    {
        EnvelopeResult r = Check("""{"schemaVersion":2,"categories":{"entries":[{"name":"exception","attr":"detail"}],"reporters":[]}}""");
        Assert.True(r.Ok);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("categories", StringComparison.Ordinal));
    }

    [Fact]
    public void A_newer_schema_version_is_kept_with_a_warning()
    {
        EnvelopeResult r = Check("""{"schemaVersion":3}""");
        Assert.True(r.Ok);
        Assert.Equal(3, r.SchemaVersion);
        Assert.Contains(r.Warnings, w => w.StartsWith("schemaVersion 3", StringComparison.Ordinal));
    }

    [Fact]
    public void Schema_version_5_with_derive_array_is_accepted_without_warning()
    {
        EnvelopeResult ok = ConfigEnvelope.Check(
            "driver-logs",
            JsonNode.Parse("""{"schemaVersion":5,"derive":[{"name":"sym","fromFile":"^([A-Z]+)-"}]}"""),
            maxSchemaVersion: 5,
            maxBytes: 1024 * 1024);
        Assert.True(ok.Ok);
        Assert.DoesNotContain(ok.Warnings, w => w.Contains("schemaVersion 5", StringComparison.Ordinal) || w.Contains("\"derive\"", StringComparison.Ordinal));

        EnvelopeResult bad = ConfigEnvelope.Check(
            "driver-logs",
            JsonNode.Parse("""{"schemaVersion":5,"derive":{}}"""),
            maxSchemaVersion: 5,
            maxBytes: 1024 * 1024);
        Assert.Contains("derive must be an array", bad.Errors);
    }

    [Fact]
    public void Ingest_reporters_silence_their_warnings()
    {
        EnvelopeResult r = Check("""
            {"report":{"reporters":[{"type":"http","url":"https://localhost:5443/ingest/rows"}]},
             "summary":{"reporters":[{"type":"http","url":"https://localhost:5443/ingest/summaries"}]}}
            """);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("/ingest/", StringComparison.Ordinal));
    }
}

public class SmallPartsTests
{
    [Fact]
    public void ETag_is_a_quoted_strong_tag_the_client_can_parse()
    {
        string etag = ETags.For("driver-logs", 7);
        Assert.Equal("\"driver-logs.7\"", etag);
        Assert.Equal(etag, EntityTagHeaderValue.Parse(etag).Tag);
        Assert.True(ETags.Matches(etag, etag));
        Assert.True(ETags.Matches("\"a.1\", " + etag, etag));
        Assert.False(ETags.Matches("W/" + etag, etag));
        Assert.False(ETags.Matches(null, etag));
    }

    [Fact]
    public void New_ulids_match_the_contract_pattern_and_sort_by_time()
    {
        string a = Ids.NewUlid(DateTimeOffset.FromUnixTimeMilliseconds(1_000));
        string b = Ids.NewUlid(DateTimeOffset.FromUnixTimeMilliseconds(2_000));
        Assert.True(Ids.IsUlid(a));
        Assert.True(string.CompareOrdinal(a, b) < 0);
    }

    [Theory]
    [InlineData("1796032800000000000")] // ns
    [InlineData("1796032800000000")] // µs
    [InlineData("1796032800000")] // ms
    [InlineData("1796032800")] // s
    [InlineData("\"2026-11-30T10:00:00Z\"")]
    public void Timestamps_are_read_in_any_unit(string json) =>
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796032800), JsonValues.Time(JsonNode.Parse(json)));
}

public class RowHistogramWidthTests
{
    [Theory]
    [InlineData(3600, 12, 300)]          // An hour in 12 buckets: 5 minutes.
    [InlineData(86400, 200, 600)]        // A day in 200: 288 five-minute buckets is too many, so 10 minutes.
    [InlineData(365 * 86400, 200, 172800)] // A year: two days.
    [InlineData(10 * 365 * 86400, 200, 3 * 604800)] // Past the ladder: whole weeks.
    [InlineData(1, 200, 1)]
    public void The_narrowest_width_that_fits_is_picked(long rangeSeconds, int buckets, long expected) =>
        Assert.Equal(expected, Fbmcp.Api.Core.Search.RowHistogramService.WidthFor(TimeSpan.FromSeconds(rangeSeconds), buckets));
}

public class PartitionServiceTests
{
    [Fact]
    public void Partition_name_uses_daily_yyyyMMdd_format() =>
        Assert.Equal("row_segments_p20261205", Fbmcp.Api.Core.Segments.SegmentCatalog.PartitionName(new DateOnly(2026, 12, 5)));

    [Theory]
    [InlineData("row_segments_p20261205", true, 2026, 12, 6)]
    [InlineData("row_segments_p20261231", true, 2027, 1, 1)]
    [InlineData("row_segments_p202012", false, 0, 0, 0)]
    [InlineData("report_rows_p20261205", false, 0, 0, 0)]
    [InlineData("row_segments_pbad", false, 0, 0, 0)]
    public void Partition_end_parses_daily_names(string name, bool expectedOk, int year, int month, int day)
    {
        bool ok = PartitionService.TryParsePartitionEnd(name, out DateTimeOffset end);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(new DateTimeOffset(year, month, day, 0, 0, 0, TimeSpan.Zero), end);
        }
    }
}
