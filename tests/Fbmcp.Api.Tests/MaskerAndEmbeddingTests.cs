// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Hashing;

namespace Fbmcp.Api.Tests;

public class MaskerAndEmbeddingTests
{
    public static IEnumerable<object[]> EdgeCases()
    {
        string[] cases =
        [
            "",
            "   ",
            "plain lowercase text",
            "UPPERCASE Mixed Text!",
            "Fehler beim Öffnen \"C:\\Temp\" (0x80070005)",
            "Ümläuts ÄÖÜ ß Ελληνικά Кириллица \U00010400",
            "Arabic-Indic digits \u0660\u0661\u0662\u0663 stay untouched",
            // DateTime variations
            "2025-01-05T03:03:57.123Z",
            "2025-01-05 03:03:57,456789+02:00",
            "2025-01-05T03:03:57-0530",
            "2025-01-05T03:03:57+02:",
            "2025-01-05T03:03:57+02:001",
            "2025-01-05T03:03:57z",
            "2025-01-05t03:03:57Z",
            "2025-01-05 1:03:57",
            "2025-01-05T03:03:57-02:34:56",
            "2026-01-01T10:00:00.2026-01-01",
            "2026-01-01T10:00:00+0200-01-01",
            // Date variations & overlaps
            "2026-11-30",
            "2026/11/30",
            "2026-11/30",
            "12026-01-01",
            "2026-01-2026-01-02",
            "2026-01-2026-01-02T10:00:00",
            "2026-01-22026-01-02T10:00:00",
            "2026/01/2026-01-02T10:00:00",
            "2026-01-0112345678",
            "2026-01-01deadbeef",
            "2026-01-01192.168.1.1",
            "2026-01-01.192.168.1.1",
            // Time variations & overlaps
            "1:02:03",
            "12:34:56",
            "12:34:56.789",
            "12:34:56,789012",
            "9912:34:56",
            "10:00:12:34:56",
            "12:34:56.78:90:12",
            "10:00:2026-01-01",
            "10:00:12026-01-01",
            "10:00:122026-01-01",
            "10:00:00.2026-01-01",
            "10:00:00.1232026-01-01",
            "10:00:00.12345-01-01",
            "10:00:00.2026-01-2026-01-02T10:00:00",
            "10:00:2026-01-2026-01-02T10:00:00",
            "10:00:00aa:bb:cc",
            "10:00:00:aa:bb:cc",
            // Guid variations & overlaps
            "5f2b1c9e-0a41-4c3e-9d1b-7e2f6a8b9c0d",
            "5F2B1C9E-0A41-4C3E-9D1B-7E2F6A8B9C0D",
            "a5f2b1c9e-0a41-4c3e-9d1b-7e2f6a8b9c0d",
            "123456789-1234-1234-1234-1234567890ab",
            "1234567890ab-1234-1234-1234-1234567890ab",
            "0x12345678-1234-1234-1234-1234567890ab",
            "0xdeadbeef12345678-1234-1234-1234-1234567890ab",
            "deadbeef12345678-1234-1234-1234-1234567890ab",
            "deadbe12345678-1234-1234-1234-1234567890ab",
            "00000000-0000-0000-0000-000000002026-01-01",
            "00000000-0000-0000-0000-0000000002026-01-01",
            "00000000-0000-0000-0000-00000000002026-01-01",
            "00000000-0000-0000-0000-000000000002026-01-01",
            "00000000-0000-0000-0000-000000000012:34:56",
            "00000000-0000-0000-0000-0000000000012:34:56",
            "00000000-0000-0000-0000-0000000000a1:34:56",
            // IPv4 variations & overlaps
            "192.168.1.20",
            "0.0.0.0",
            "1.2.3.4.5",
            "1234.1.2.3",
            "1.2.3.1234",
            "1.2.3.42026-01-01",
            "1.2.3.45:67:89",
            "1.2.3.123:45:67",
            "1.2.3.456789012-1234-1234-1234-1234567890ab",
            "1.2.3.456abcdef-1234-1234-1234-1234567890ab",
            "1.2.3.1234567890-1234-1234-1234-1234567890ab",
            "deadbeef192.168.1.1",
            "deadbeef1234.168.1.1",
            "0x192.168.1.1",
            "0x12192.168.1.1",
            "1.192.168.1.1",
            // IPv6 variations & overlaps
            "a:b:c",
            "1:2:3",
            "fe80:0:0:0:1:2:3:4",
            "a:b:c:d:e:f:1:2:3",
            "a:b",
            ":a:b:c",
            "a:b:c:",
            "abcde:1:2",
            "a1:b2:12:34:56",
            "a1:b2:c3:12:34:56",
            "a1:b2:c3:ab12:34:56",
            "a1:b2:c3:9912:34:56",
            "ab12:34:56",
            "ab12:34:56:78",
            "a1:b2:c3:2026-01-01",
            "a1:b2:c3:a2026-01-01",
            "a1:b2:c3:192.168.1.1",
            "a1:b2:c3:ab192.168.1.1",
            "a1:b2:c3:1234.2.3.4",
            "a1:b2:c3:0x1234",
            "0xab:cd:ef",
            "a1:b2:c3:0012345678-1234-1234-1234-1234567890ab",
            "a1:b2:c3:d4:e5:f6:77:8899:12:34",
            "g123aa:bb:cc",
            // Hex variations & overlaps
            "0x0",
            "0XDEADBEEF",
            "0x",
            "0xZZ",
            "0x2026-01-01",
            "0x12:34:56",
            "deadbeef",
            "deadbee",
            "12345678",
            "abcdef12g",
            "gabcdef12",
            "g123deadbeef",
            "deadbeef0x1234",
            "123456780x12",
            "1230x1a",
            "1230xzz",
            "1230x2026-01-01",
            "123456782026-01-01",
            "1234567890:12:34",
            "12345678:12:34",
            "deadbeef12:34:56",
            "deadbeef1234:5678:90ab",
            // Number & decimal edge cases
            "0",
            "1.5",
            "1.",
            ".5",
            "1.1234567",
            "1.12345678",
            "1.12345678901234",
            "1.12345678g",
            "1.123456780x1a",
            "1.123456782026-01-01",
            "1.1232026-01-01",
            "1.2026-01-01",
            "1.0x1a",
            "1.50x1a",
            "1.1234abcd",
            "1.1234abc",
            "1.1234abcd-1234-1234-1234-1234567890ab",
            "1.1234567890ab-1234-1234-1234-1234567890ab",
            "1.1234:5678:90ab",
            "1.12ab:34cd:56ef",
            "1.1234ab12:34:56",
            "1.12:34:56",
            "1.912:34:56",
            "g12345678.12345678",
            // Existing placeholders in input
            "<ts> <guid> <ip> <hex> <num>",
            "<TS>12345678<NUM>192.168.1.1",
            // Realistic GenTrace.xml lines
            "<E><L>1048576</L><T>2025-01-05T03:03:57.123456Z</T><S>INFO</S><M>POS Terminal T042 connected to 10.24.18.9:8443 session 5f2b1c9e-0a41-4c3e-9d1b-7e2f6a8b9c0d rc=0x00000000 elapsed=12.45ms</M></E>",
            "<E><L>99999999</L><T>2025-01-05 03:03:57,999+01:00</T><S>ERROR</S><M>CardReader failed hash=DEADBEEF01234567 ipv6=fe80:0:0:0:202:b3ff:fe1e:8329 retry=3/5</M></E>",
            "<E><L>42</L><T>2025/01/05</T><C>08:15:22.001</C><M>Receipt #88412 total 149.95 EUR drawer=0x1F</M></E>",
            // Long string > 1024 chars (ArrayPool path)
            string.Join(" | ", Enumerable.Range(0, 60).Select(n => $"2025-01-05T03:03:57.{n:D3}Z <L>{n}</L> ip=10.0.{n % 255}.{n % 100} h=0x{n:X8} v={n}.{n}")),
        ];

        foreach (string c in cases)
        {
            yield return [c];
        }
    }

    [Theory]
    [MemberData(nameof(EdgeCases))]
    public void Mask_matches_reference_on_edge_cases(string input)
    {
        string expected = Masker.MaskReference(input);
        string actual = Masker.Mask(input);
        Assert.Equal(expected, actual);

        var sb = new StringBuilder();
        Masker.AppendMasked(input, sb);
        Assert.Equal(expected, sb.ToString());
    }

    [Fact]
    public void Mask_matches_reference_on_25000_randomized_adversarial_strings()
    {
        var rng = new Random(20261202);
        string[] fragments =
        [
            "0", "1", "9", "12", "123", "1234", "12345678", "2026", "01", "59",
            "a", "f", "A", "F", "g", "z", "x", "X", "T", "Z", "dead", "beef", "DEAD", "0x", "0X",
            "-", "/", ":", ".", ",", "+", " ", "<", ">", "_", "Ö", "Ü",
            "2026-01-05", "2026/01/05", "12:34:56", "1:23:45",
            "192.168.1.1", "fe80:0:0:1", "5f2b1c9e-0a41-4c3e-9d1b-7e2f6a8b9c0d",
            "2025-01-05T03:03:57.123Z", "0x80070005", "DEADBEEF12", "<L>", "</L>",
        ];

        var sb = new StringBuilder(128);
        for (int iter = 0; iter < 25_000; iter++)
        {
            sb.Clear();
            int count = rng.Next(1, 12);
            for (int j = 0; j < count; j++)
            {
                sb.Append(fragments[rng.Next(fragments.Length)]);
            }
            string input = sb.ToString();
            string expected = Masker.MaskReference(input);
            string actual = Masker.Mask(input);
            if (expected != actual)
            {
                Assert.Fail($"Mismatch on iter {iter} for input \"{input}\":\n  expected: \"{expected}\"\n  actual:   \"{actual}\"");
            }
        }
    }

    [Fact]
    public void Mask_matches_reference_on_50000_char_level_random_strings()
    {
        var rng = new Random(987654321);
        const string alphabet = "0129afAFgxXTZ+-/:., <>_";
        var sb = new StringBuilder(48);
        for (int iter = 0; iter < 50_000; iter++)
        {
            sb.Clear();
            int len = rng.Next(1, 45);
            for (int j = 0; j < len; j++)
            {
                sb.Append(alphabet[rng.Next(alphabet.Length)]);
            }
            string input = sb.ToString();
            string expected = Masker.MaskReference(input);
            string actual = Masker.Mask(input);
            if (expected != actual)
            {
                Assert.Fail($"Char-fuzz mismatch on iter {iter} for input \"{input}\":\n  expected: \"{expected}\"\n  actual:   \"{actual}\"");
            }
        }
    }

    [Fact]
    public void EmbeddingTextFromAttrsJson_matches_RowEvent_on_vectors()
    {
        var doc = (JsonObject)JsonNode.Parse(File.ReadAllText(TestData.Path("row-hash-vectors.json")))!;
        foreach (JsonObject v in doc["vectors"]!.AsArray().Cast<JsonObject>())
        {
            var ev = (JsonObject)v["event"]!;
            var attrs = (JsonObject)ev["attrs"]!.DeepClone();
            var rowEvent = new RowEvent(
                attrs, ev["date"]?.GetValue<string>(), ev["file"]!.GetValue<string>(), ev["inner"]!.GetValue<string>(),
                ev["line"]!.GetValue<long>(), ev["raw"]!.GetValue<string>(), ev["terminal"]!.GetValue<string>(),
                ev["time"]?.GetValue<string>(), ev["ts"]?.GetValue<long>());

            string expected = RowHashes.EmbeddingText(rowEvent);
            string attrsJson = attrs.ToJsonString();

            string? fromUtf8 = RowHashes.EmbeddingTextFromAttrsJson(attrsJson, rowEvent.File, rowEvent.Raw, rowEvent.Terminal);
            Assert.Equal(expected, fromUtf8);

            using JsonDocument jdoc = JsonDocument.Parse(attrsJson);
            string fromElement = RowHashes.EmbeddingText(jdoc.RootElement, rowEvent.File, rowEvent.Raw, rowEvent.Terminal);
            Assert.Equal(expected, fromElement);
        }
    }

    [Theory]
    [InlineData("""{"z":"LAST 42","a":"FIRST 0x1A","m":["One 1","Two 2026-01-01"]}""", "logs/app.log", "2026-01-01T10:00:00Z Failed 500", "T1")]
    [InlineData("""{"a":"1","b":"2","c":"3"}""", "a\\b\\c.log", "hello 123", "T2")]
    [InlineData("""{}""", "app.log", "<E><L>99</L> msg 1.2.3.4</E>", "T3")]
    [InlineData("""{"emptyArr":[],"kept":"VAL","nullVal":null,"arrWithNull":[null,"OK 7"]}""", "dir/", "raw", "")]
    [InlineData("""{"boolT":true,"boolF":false,"num":42,"dec":3.14,"neg":-7}""", "", "", "T1")]
    [InlineData("""{"nested":{"b": 2, "a": "X 99"},"arrNested":[[1, 2], {"k": "V"}]}""", "x.log", "line", "T9")]
    [InlineData("""{"escaped":"line1\nline2\u00dc \"quoted\" 0xFF"}""", "x.log", "raw \"q\" ÄÖÜ", "Kasse-Ü1")]
    [InlineData("""{"a":"1"}""", "", "", "")]
    [InlineData("""{}""", "", "", "")]
    public void EmbeddingTextFromAttrsJson_matches_RowEvent_exact_parity(
        string attrsJson, string file, string raw, string terminal)
    {
        var attrsObj = (JsonObject)JsonNode.Parse(attrsJson)!;
        var rowEvent = new RowEvent(attrsObj, null, file, "", 1, raw, terminal, null, null);
        string expected = RowHashes.EmbeddingText(rowEvent);

        string? actual = RowHashes.EmbeddingTextFromAttrsJson(attrsJson, file, raw, terminal);
        Assert.Equal(expected, actual);

        using JsonDocument doc = JsonDocument.Parse(attrsJson);
        string actualEl = RowHashes.EmbeddingText(doc.RootElement, file, raw, terminal);
        Assert.Equal(expected, actualEl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("[1, 2, 3]")]
    [InlineData("123")]
    [InlineData("true")]
    [InlineData("\"just a string\"")]
    public void EmbeddingTextFromAttrsJson_treats_empty_and_non_object_json_as_empty_object(string? attrsJson)
    {
        var rowEvent = new RowEvent([], null, "logs/a.log", "", 1, "Event 42", "T1", null, null);
        string expected = RowHashes.EmbeddingText(rowEvent);

        var sb = new StringBuilder();
        var valueSb = new StringBuilder();
        var props = new List<(string Key, string MaskedValue)>();
        bool ok = RowHashes.TryEmbeddingTextFromAttrsJson(attrsJson, "logs/a.log", "Event 42", "T1", sb, props, valueSb, out string actual, out bool isObject);

        Assert.True(ok);
        Assert.False(isObject);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("{bad")]
    [InlineData("   ")]
    [InlineData("{}{}")]
    [InlineData("[1, 2")]
    [InlineData("123 456")]
    [InlineData("{\"a\":}")]
    public void EmbeddingTextFromAttrsJson_rejects_malformed_json(string badJson)
    {
        string? result = RowHashes.EmbeddingTextFromAttrsJson(badJson, "a.log", "raw", "T1");
        Assert.Null(result);
    }

    [Fact]
    public void EmbeddingTextFromAttrsJson_truncates_at_maxLength_and_handles_large_attrs()
    {
        var attrsObj = new JsonObject();
        for (int i = 20; i >= 0; i--)
        {
            attrsObj[$"key_{i:D2}"] = $"VALUE_{i}_" + new string('X', 120);
        }
        string attrsJson = attrsObj.ToJsonString();
        Assert.True(Encoding.UTF8.GetByteCount(attrsJson) > 1024);

        var rowEvent = new RowEvent(attrsObj, null, "logs/big.log", "", 1, "raw 12345", "T1", null, null);
        string expectedDefault = RowHashes.EmbeddingText(rowEvent);
        string? actualDefault = RowHashes.EmbeddingTextFromAttrsJson(attrsJson, "logs/big.log", "raw 12345", "T1");
        Assert.Equal(2000, expectedDefault.Length);
        Assert.Equal(expectedDefault, actualDefault);

        string expectedShort = RowHashes.EmbeddingText(rowEvent, maxLength: 100);
        string? actualShort = RowHashes.EmbeddingTextFromAttrsJson(attrsJson, "logs/big.log", "raw 12345", "T1", maxLength: 100);
        Assert.Equal(100, expectedShort.Length);
        Assert.Equal(expectedShort, actualShort);
    }
}
