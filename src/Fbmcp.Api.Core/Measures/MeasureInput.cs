// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Runs;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Core.Measures;

/// <summary>Reads and merges measure rows from fbmcp-w (docs/features/measures.md).</summary>
internal static class MeasureInput
{
    public const int MaxName = 128;
    public const int MaxValue = 512;

    /// <summary>The row, or null when it is malformed. The day, value and run fields are the caller's to set.</summary>
    public static RunMeasure? Read(JsonObject r)
    {
        string dimension = JsonValues.String(r["dimension"]) ?? "";
        string measure = JsonValues.String(r["measure"]) ?? "";
        string value = JsonValues.String(r["value"]) ?? "";
        long n = JsonValues.Long(r["n"]) ?? -1, invalid = JsonValues.Long(r["invalid"]) ?? 0;
        if (dimension.Length > MaxName || measure.Length > MaxName || n < 0 || invalid < 0 || (dimension.Length == 0 && value.Length > 0))
        {
            return null;
        }
        var m = new RunMeasure
        {
            Day = Ingest.IngestService.CategoryDay(JsonValues.String(r["day"])),
            Dimension = dimension,
            Value = value.Length <= MaxValue ? value : value[..MaxValue],
            Measure = measure,
            N = n,
            Invalid = invalid,
        };
        if (measure.Length == 0) return m;
        m.Sum = Number(r["sum"]) ?? 0;
        m.Min = Number(r["min"]);
        m.Max = Number(r["max"]);
        if (r["sketch"] is { } node)
        {
            if (MeasureSketch.Parse(node) is not { } sketch || sketch.Count != n) return null;
            m.Sketch = sketch.ToJson();
        }
        return m;
    }

    /// <summary>Adds <paramref name="more"/> to <paramref name="into"/>.</summary>
    public static void Merge(RunMeasure into, RunMeasure more)
    {
        into.N += more.N;
        into.Invalid += more.Invalid;
        into.Sum += more.Sum;
        into.Min = into.Min is { } a && more.Min is { } b ? Math.Min(a, b) : into.Min ?? more.Min;
        into.Max = into.Max is { } c && more.Max is { } d ? Math.Max(c, d) : into.Max ?? more.Max;
        if (more.Sketch is null) return;
        if (into.Sketch is null)
        {
            into.Sketch = more.Sketch;
            return;
        }
        MeasureSketch merged = MeasureSketch.Parse(into.Sketch)!;
        merged.Merge(MeasureSketch.Parse(more.Sketch)!);
        into.Sketch = merged.ToJson();
    }

    private static double? Number(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue(out double d) && double.IsFinite(d) ? d : null;
}
