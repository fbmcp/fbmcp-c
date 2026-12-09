// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Segments;

namespace Fbmcp.Api.Tests;

public sealed class SegmentFc2Tests
{
    [Fact]
    public void SegmentBuilder_emits_FC2_with_zone_maps_dict_and_projected_decode()
    {
        string[] attrs = ["price", "formatted_price", "town", "meta"];
        var builder = new SegmentBuilder(attrs);
        long t0 = 1_700_000_000_000_000_000L;

        builder.Add(true, t0, 1, 0, "row-1"u8,
        [
            new AttrValueBox(SegmentFormat.TagString, "100.5"u8.ToArray()),
            new AttrValueBox(SegmentFormat.TagString, "$1,250.00"u8.ToArray()),
            new AttrValueBox(SegmentFormat.TagString, "LONDON"u8.ToArray()),
            new AttrValueBox(SegmentFormat.TagJson, "[\"a\",\"b\"]"u8.ToArray()),
        ]);
        builder.Add(true, t0 + 1_000_000_000L, 2, 0, "row-2"u8,
        [
            new AttrValueBox(SegmentFormat.TagString, "250"u8.ToArray()),
            new AttrValueBox(SegmentFormat.TagString, "£900"u8.ToArray()),
            AttrValueBox.Null,
            new AttrValueBox(SegmentFormat.TagString, "plain"u8.ToArray()),
        ]);

        SegmentMeta meta = builder.Finish("T1", "arch.zip", "", "a.csv");
        Assert.Equal("FC2\0"u8.ToArray(), meta.Data[..4]);

        // Uncompressed numeric zone map peek without decompressing anything.
        Assert.True(SegmentData.TryPeekBounds(meta.Data, 0, out double pMin, out double pMax));
        Assert.Equal((100.5, 250.0), (pMin, pMax));
        Assert.True(SegmentData.TryPeekBounds(meta.Data, 1, out double fMin, out double fMax));
        Assert.Equal((900.0, 1250.0), (fMin, fMax));
        Assert.False(SegmentData.TryPeekBounds(meta.Data, 2, out _, out _)); // DictString
        Assert.False(SegmentData.TryPeekBounds(meta.Data, 3, out _, out _)); // Standard (has TagJson)

        // Full decode preserves all values cleanly.
        SegmentData full = SegmentData.Decode(meta.Data, meta.RawLength, attrs);
        Assert.Equal(2, full.Count);
        Assert.True(full.IsNumericColumn(0));
        Assert.True(full.IsNumericColumn(1));
        Assert.True(full.IsDictColumn(2));
        Assert.Equal(["LONDON"], full.DictValues(2)!);
        Assert.Equal(1, full.DictCode(2, 0));
        Assert.Equal(0, full.DictCode(2, 1));
        Assert.Equal("row-1", full.RawString(0));
        Assert.Equal("$1,250.00", (string?)full.AttrsJson(0)["formatted_price"]);
        Assert.Equal("LONDON", (string?)full.AttrsJson(0)["town"]);
        Assert.Null(full.AttrsJson(1)["town"]);
        Assert.Equal("b", (string?)full.AttrsJson(0)["meta"]!.AsArray()[1]);

        // Projected decode: skip time, meta, raw, town, meta -> only read price & formatted_price numeric values!
        SegmentData proj = SegmentData.DecodeProjected(
            meta.Data, meta.RawLength, attrs,
            needTime: false, needMeta: false, needRaw: false, needAttrs: [0, 1], decodeTextForNumeric: false);
        Assert.False(proj.HasTime(0));
        Assert.Equal("", proj.RawString(0));
        Assert.True(proj.TryGetDouble(0, 0, out double v0));
        Assert.Equal(100.5, v0);
        Assert.True(proj.TryGetDouble(1, 0, out double v1));
        Assert.Equal(1250.0, v1);
        Assert.True(proj.TryGetDouble(1, 1, out double v2));
        Assert.Equal(900.0, v2);
        // Column 2 (town) was not projected -> behaves as null without touching its compressed bytes.
        Assert.Equal(SegmentFormat.TagNull, proj.AttrTag(2, 0));
    }

    [Fact]
    public void Legacy_FBS1_payload_still_decodes_and_parses_numbers()
    {
        string[] attrs = ["val"];
        var w = new ByteWriter(256);
        w.Var(1); // n = 1
        w.Byte(1); // hasTime bitmask = 1
        w.Zig(1_700_000_000_000_000_000L); // ts[0]
        w.Zig(10); // line[0]
        w.Byte(0); // flags[0]
        w.Var(5); // rawLen[0]
        w.Bytes("hello"u8);
        w.Var(SegmentFormat.TagString);
        w.Str("42.5"u8);

        byte[] compressed = Zstd.Compress(w.Span, 1);
        Assert.False(SegmentData.TryPeekBounds(compressed, 0, out _, out _));

        SegmentData d = SegmentData.DecodeProjected(
            compressed, w.Length, attrs,
            needTime: true, needMeta: true, needRaw: true, needAttrs: [0]);
        Assert.Equal(1, d.Count);
        Assert.True(d.HasTime(0));
        Assert.Equal(10, d.Line(0));
        Assert.Equal("hello", d.RawString(0));
        Assert.True(d.TryGetDouble(0, 0, out double num));
        Assert.Equal(42.5, num);
    }
}
