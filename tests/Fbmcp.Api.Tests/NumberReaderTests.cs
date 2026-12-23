// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Segments;

namespace Fbmcp.Api.Tests;

/// <summary>fbmcp-w and fbmcp-c hold the same number pattern: change both, with the same cases.</summary>
public sealed class NumberReaderTests
{
    [Theory]
    // Decimal point.
    [InlineData(false, "1,050.50", 1050.5)]
    [InlineData(false, "$1,234.56", 1234.56)]
    [InlineData(false, "-€42.50", -42.5)]
    [InlineData(false, "€-42.50", -42.5)]
    [InlineData(false, "100 €", 100)]
    [InlineData(false, "1,050.50 EUR", 1050.5)]
    [InlineData(false, "CHF 12", 12)]
    [InlineData(false, "100EUR", 100)]
    [InlineData(true, "12,5EUR", 12.5)]
    [InlineData(false, "12.5%", 12.5)]
    [InlineData(false, "1.5e-2", 0.015)]
    [InlineData(false, "0.5", 0.5)]
    [InlineData(false, ".5", 0.5)]
    [InlineData(false, "0", 0)]
    [InlineData(false, "1.050", 1.05)]
    // Decimal comma.
    [InlineData(true, "1.050,50", 1050.5)]
    [InlineData(true, "1 050,50", 1050.5)]
    [InlineData(true, "1\u00a0050,50 €", 1050.5)]
    [InlineData(true, "1\u202f050,50\u00a0€", 1050.5)]
    [InlineData(true, "€ 1.050,50", 1050.5)]
    [InlineData(true, "1,5", 1.5)]
    [InlineData(true, "1.050", 1050)]
    [InlineData(true, "-1.234.567,89", -1234567.89)]
    [InlineData(true, "1.250.000.000", 1250000000)]
    public void Numbers_and_numbers_with_a_currency_are_read(bool comma, string text, double expected)
    {
        Assert.True(NumberReader.TryRead(Encoding.UTF8.GetBytes(text), comma, out double value));
        Assert.Equal(expected, value, 9);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(false, "$")]
    [InlineData(false, "EUR")]
    [InlineData(false, "1,5")]
    [InlineData(false, "1.050,50")]
    [InlineData(false, "00123")]
    [InlineData(false, "007.5")]
    [InlineData(false, "12E4")]
    [InlineData(false, "12 rooms")]
    [InlineData(false, "100-")]
    [InlineData(false, "(100)")]
    [InlineData(false, "$100 €")]
    [InlineData(false, "€12%")]
    [InlineData(false, "12.")]
    [InlineData(false, "192.168.100.200")]
    [InlineData(false, "01.05.2024")]
    [InlineData(false, "NaN")]
    [InlineData(true, "1,050.50")]
    [InlineData(true, "192.168.100.200")]
    [InlineData(true, "192.168.1.10")]
    [InlineData(true, "1.5")]
    [InlineData(true, "0.050")]
    [InlineData(true, "1.050 000")]
    [InlineData(true, "+30 210 123 456")]
    [InlineData(true, "01.05.2024")]
    [InlineData(true, "1,2,3")]
    public void Anything_else_stays_text(bool comma, string text) =>
        Assert.False(NumberReader.TryRead(Encoding.UTF8.GetBytes(text), comma, out _));

    [Fact]
    public void A_segment_keeps_its_decimal_mark()
    {
        var builder = new SegmentBuilder(["amount"], decimalComma: true);
        builder.Add(false, 0, 1, 0, "1.050,50 €"u8, [new AttrValueBox(SegmentFormat.TagString, "1.050,50 €"u8.ToArray())]);
        SegmentMeta meta = builder.Finish("t", "", "", "f");

        SegmentData data = SegmentData.Decode(meta.Data, meta.Attrs);

        Assert.True(data.DecimalComma);
        Assert.True(data.TryGetDouble(0, 0, out double value));
        Assert.Equal(1050.5, value);
        Assert.Equal("1.050,50 €", Encoding.UTF8.GetString(data.AttrBytes(0, 0)));
    }

    [Fact]
    public void The_config_takes_a_point_or_a_comma()
    {
        static IReadOnlyList<string> Errors(string mark) => ConfigEnvelope.Check(
            "w", JsonNode.Parse("{\"schemaVersion\":10,\"parse\":{\"decimal\":" + mark + "}}"), 1024).Errors;

        Assert.Empty(Errors("\",\""));
        Assert.Contains("parse.decimal must be \".\" or \",\"", Errors("\";\""));
        Assert.True(NumberFormat.DecimalComma("""{"parse":{"decimal":","}}"""));
        Assert.False(NumberFormat.DecimalComma("""{"parse":{"parser":"csv"}}"""));
    }
}
