// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Ingest;
using Fbmcp.Api.Core.Measures;
using Fbmcp.Api.Core.Runs;
using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;

namespace Fbmcp.Api.Core.Dedupe;

/// <summary>
/// The totals of one run of a dedupe workflow, computed by fbmcp-c from the rows it stores: the
/// summary, the categories, the measures and the subject links, counted as fbmcp-w counts them while it reads.
/// </summary>
internal sealed class TotalsBuilder(DedupeSpec spec, DateTimeOffset now)
{
    private const int MaxValue = 512;

    private readonly RunTotals _totals = new();

    public void Add(StoredSegment s)
    {
        _totals.Header ??= s;
        SegmentData d = s.Data;
        int[] groupCols = [.. spec.SummaryGroupBy.Select(g => g.StartsWith("attrs.", StringComparison.Ordinal) ? d.AttrIndex(g["attrs.".Length..]) : -1)];
        int[] catCols = [.. spec.Categories.Select(d.AttrIndex)];
        int[] dimCols = [.. spec.Dimensions.Select(d.AttrIndex)];
        int[] measureCols = [.. spec.Measures.Select(d.AttrIndex)];
        int subjectCol = spec.Subject is null ? -1 : d.AttrIndex(spec.Subject);
        int[] subjectDimCols = [.. spec.SubjectDimensions.Select(d.AttrIndex)];
        var cells = new Cell[spec.Measures.Count];
        var numbers = new double[spec.Measures.Count];

        for (int i = 0; i < d.Count; i++)
        {
            bool timed = d.HasTime(i);
            long ts = timed ? d.Ts(i) : 0;
            string day = timed ? SegmentFormat.DateOf(SegmentFormat.DayOf(ts)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
            DateTimeOffset? at = timed ? DateTimeOffset.UnixEpoch.AddTicks(ts / 100) : null;

            // Summary: one group per combination of the group keys.
            var values = new string[spec.SummaryGroupBy.Count];
            for (int g = 0; g < values.Length; g++)
            {
                values[g] = spec.SummaryGroupBy[g] switch
                {
                    "terminal" => s.Terminal,
                    "archive" => s.Archive,
                    "file" => s.File,
                    "day" => day,
                    _ => Text(d, groupCols[g], i),
                };
            }
            string groupId = string.Join('\u001f', values);
            if (!_totals.Summary.TryGetValue(groupId, out Counted? sg))
            {
                sg = new Counted(values);
                _totals.Summary[groupId] = sg;
            }
            sg.Add(at);

            // Categories: each value per UTC day.
            for (int c = 0; c < catCols.Length; c++)
            {
                string value = IngestService.CategoryValue(Text(d, catCols[c], i));
                if (value.Length == 0) continue;
                var key = (spec.Categories[c], value, day);
                if (!_totals.Categories.TryGetValue(key, out Counted? cc))
                {
                    cc = new Counted([]);
                    _totals.Categories[key] = cc;
                }
                cc.Add(at);
            }

            // Measures: every row, then each dimension's value, then the source.
            if (spec.Measures.Count > 0 || spec.Dimensions.Count > 0)
            {
                for (int m = 0; m < measureCols.Length; m++) cells[m] = CellOf(d, measureCols[m], i, out numbers[m]);
                _totals.MeasureGroup(day, "", "", spec.Measures.Count).Add(cells, numbers);
                for (int k = 0; k < dimCols.Length; k++)
                {
                    _totals.MeasureGroup(day, spec.Dimensions[k], Cut(Text(d, dimCols[k], i)), spec.Measures.Count).Add(cells, numbers);
                }
                _totals.MeasureGroup(day, DedupeSpec.SourceDimension, Cut(s.Terminal), spec.Measures.Count).Add(cells, numbers);
            }

            // Subject links: which dimension values each subject has.
            if (subjectCol >= 0 && subjectDimCols.Length > 0)
            {
                string subject = Cut(Text(d, subjectCol, i));
                if (subject.Length == 0) continue;
                for (int k = 0; k < subjectDimCols.Length; k++)
                {
                    string value = Cut(Text(d, subjectDimCols[k], i));
                    if (value.Length == 0) continue;
                    var key = (subject, spec.SubjectDimensions[k], value);
                    _totals.SubjectDims[key] = _totals.SubjectDims.GetValueOrDefault(key) + 1;
                }
            }
        }
    }

    public IEnumerable<RunSummary> Summaries(string workflow, string runId)
    {
        foreach (Counted g in _totals.Summary.Values)
        {
            var group = new JsonObject();
            for (int k = 0; k < spec.SummaryGroupBy.Count; k++)
            {
                string col = spec.SummaryGroupBy[k].StartsWith("attrs.", StringComparison.Ordinal) ? spec.SummaryGroupBy[k]["attrs.".Length..] : spec.SummaryGroupBy[k];
                group[col] = g.Values[k];
            }
            yield return RunStore.Summary(runId, group, g.N, g.First, g.Last, workflow, _totals.Header?.Revision, _totals.Header?.ConfigHash ?? "",
                _totals.Header?.Instance ?? "", _totals.Header?.CycleId ?? "", SummarySources.Result, now);
        }
    }

    /// <summary>The categories counted since the last call: those of rows with a time, or the others. They are forgotten here.</summary>
    public List<RunCategory> TakeCategories(string workflow, string runId, bool timed)
    {
        var rows = new List<RunCategory>();
        foreach (((string name, string value, string day), Counted c) in _totals.Categories)
        {
            if (day.Length > 0 != timed) continue;
            _totals.Categories.Remove((name, value, day));
            rows.Add(new RunCategory
            {
                RunId = runId,
                Name = name,
                Value = value,
                Day = day,
                Workflow = workflow,
                WorkflowRevision = _totals.Header?.Revision,
                ConfigHash = _totals.Header?.ConfigHash ?? "",
                Instance = _totals.Header?.Instance ?? "",
                CycleId = _totals.Header?.CycleId ?? "",
                Matched = c.N,
                FirstTs = c.First,
                LastTs = c.Last,
                Source = CategorySources.Result,
                ReceivedAt = now,
            });
        }
        return rows;
    }

    /// <summary>The measures counted since the last call: those of rows with a time, the others, or (null) all. They are forgotten here.</summary>
    public List<RunMeasure> TakeMeasures(string workflow, string runId, bool? timed)
    {
        var rows = new List<RunMeasure>();
        foreach (((string day, string dimension, string value), MeasureGroupAcc g) in _totals.Measures)
        {
            if (timed is { } want && day.Length > 0 != want) continue;
            _totals.Measures.Remove((day, dimension, value));
            rows.Add(new RunMeasure
            {
                RunId = runId,
                Day = day,
                Dimension = dimension,
                Value = value,
                Measure = "",
                Workflow = workflow,
                N = g.Rows,
                ReceivedAt = now,
            });
            for (int m = 0; m < spec.Measures.Count; m++)
            {
                if (g.Stats[m] is not { } st) continue;
                rows.Add(new RunMeasure
                {
                    RunId = runId,
                    Day = day,
                    Dimension = dimension,
                    Value = value,
                    Measure = spec.Measures[m],
                    Workflow = workflow,
                    N = st.N,
                    Invalid = st.Invalid,
                    Sum = st.Sum,
                    Min = st.N > 0 ? st.Min : null,
                    Max = st.N > 0 ? st.Max : null,
                    Sketch = st.N > 0 ? st.Sketch.ToJson() : null,
                    ReceivedAt = now,
                });
            }
        }
        return rows;
    }

    public IEnumerable<RunSubjectDim> SubjectDimRows(string workflow, string runId) => _totals.SubjectDims.Select(p =>
        new RunSubjectDim { RunId = runId, Workflow = workflow, Subject = p.Key.Subject, Dimension = p.Key.Dimension, Value = p.Key.Value, N = p.Value, ReceivedAt = now });

    private static string Text(SegmentData d, int a, int i) =>
        a < 0 || d.AttrTag(a, i) == SegmentFormat.TagNull ? "" : Encoding.UTF8.GetString(d.AttrBytes(a, i));

    private static string Cut(string v) => v.Length > MaxValue ? v[..MaxValue] : v;

    private static Cell CellOf(SegmentData d, int a, int i, out double number)
    {
        number = 0;
        if (a < 0 || d.AttrTag(a, i) == SegmentFormat.TagNull) return Cell.Missing;
        ReadOnlySpan<byte> v = d.AttrBytes(a, i);
        if (v.IsEmpty || v.IndexOfAnyExcept((byte)' ', (byte)'\t') < 0) return Cell.Missing;
        return SegmentFormat.TryNumber(v, d.DecimalComma && d.AttrTag(a, i) != SegmentFormat.TagJson, out number) && double.IsFinite(number) ? Cell.Number : Cell.Invalid;
    }

    private enum Cell : byte { Missing, Number, Invalid }

    private sealed class RunTotals
    {
        public StoredSegment? Header;
        public readonly Dictionary<string, Counted> Summary = new(StringComparer.Ordinal);
        public readonly Dictionary<(string Name, string Value, string Day), Counted> Categories = [];
        public readonly Dictionary<(string Day, string Dimension, string Value), MeasureGroupAcc> Measures = [];
        public readonly Dictionary<(string Subject, string Dimension, string Value), long> SubjectDims = [];

        public MeasureGroupAcc MeasureGroup(string day, string dimension, string value, int measures)
        {
            var key = (day, dimension, value);
            if (!Measures.TryGetValue(key, out MeasureGroupAcc? g))
            {
                g = new MeasureGroupAcc(measures);
                Measures[key] = g;
            }
            return g;
        }
    }

    /// <summary>Rows counted, with the first and last time.</summary>
    private sealed class Counted(string[] values)
    {
        public string[] Values { get; } = values;
        public long N { get; private set; }
        public DateTimeOffset? First { get; private set; }
        public DateTimeOffset? Last { get; private set; }

        public void Add(DateTimeOffset? at)
        {
            N++;
            if (at is not { } t) return;
            if (First is null || t < First) First = t;
            if (Last is null || t > Last) Last = t;
        }
    }

    private sealed class MeasureGroupAcc(int measures)
    {
        public long Rows;
        public readonly Stat?[] Stats = new Stat?[measures];

        public void Add(ReadOnlySpan<Cell> cells, ReadOnlySpan<double> numbers)
        {
            Rows++;
            for (int m = 0; m < Stats.Length; m++)
            {
                if (cells[m] == Cell.Missing) continue;
                Stat s = Stats[m] ??= new Stat();
                if (cells[m] == Cell.Invalid)
                {
                    s.Invalid++;
                    continue;
                }
                double v = numbers[m];
                s.Min = s.N == 0 ? v : Math.Min(s.Min, v);
                s.Max = s.N == 0 ? v : Math.Max(s.Max, v);
                s.N++;
                s.Sum += v;
                s.Sketch.Add(v);
            }
        }
    }

    private sealed class Stat
    {
        public long N;
        public long Invalid;
        public double Sum;
        public double Min;
        public double Max;
        public readonly MeasureSketch Sketch = new();
    }
}
