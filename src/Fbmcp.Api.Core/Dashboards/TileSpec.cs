// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Fbmcp.Api.Core.Rules;

namespace Fbmcp.Api.Core.Dashboards;

/// <summary>What a tile shows, and so which operator call the portal makes for its data (docs/features/dashboards.md).</summary>
internal enum TileKind
{
    /// <summary>One number: the matches in the range (summaries), optionally against the period before.</summary>
    [JsonStringEnumMemberName("total")] Total,

    /// <summary>Matches over time (row histogram), optionally split into series.</summary>
    [JsonStringEnumMemberName("timeline")] Timeline,

    /// <summary>The terminals with the most matches (summaries by terminal).</summary>
    [JsonStringEnumMemberName("terminals")] Terminals,

    /// <summary>The most frequent values of one category (categories).</summary>
    [JsonStringEnumMemberName("categories")] Categories,

    /// <summary>The values of one category per day (category totals by day).</summary>
    [JsonStringEnumMemberName("categoryTrend")] CategoryTrend,

    /// <summary>A numeric row attribute over time (row series).</summary>
    [JsonStringEnumMemberName("attribute")] Attribute,

    /// <summary>A rule's instances per outcome over time (rule totals by day, or the rule histogram).</summary>
    [JsonStringEnumMemberName("ruleOutcomes")] RuleOutcomes,

    /// <summary>A rule's duration percentiles over time (rule durations).</summary>
    [JsonStringEnumMemberName("ruleDurations")] RuleDurations,

    /// <summary>
    /// Every workflow as one row of cells over time, each cell against that workflow's own usual, the most unusual
    /// first (the portal's Explore with all workflows; summaries by day, or the row histogram, per workflow). No
    /// workflow: it shows them all; with <see cref="TileSpec.Workflows"/>, only those.
    /// </summary>
    [JsonStringEnumMemberName("workflows")] Workflows,

    /// <summary>
    /// What needs attention: the last 24 hours against the usual day, worst first (the portal's Overview list, from
    /// summaries, rule totals, agents and work). No range: always the last 24 hours.
    /// </summary>
    [JsonStringEnumMemberName("attention")] Attention,

    /// <summary>The newest runs and their status (work). No range.</summary>
    [JsonStringEnumMemberName("runs")] Runs,

    /// <summary>The agents, online or not (agents). No range and no workflow.</summary>
    [JsonStringEnumMemberName("agents")] Agents,

    /// <summary>A text note: the <see cref="TileSpec.Note"/>, up to 2000 characters. Reads no data.</summary>
    [JsonStringEnumMemberName("note")] Note,

    /// <summary>
    /// A dataset measure (or the row count) per value of one dimension, or over every row (docs/features/measures.md).
    /// No range: every row, with or without a time.
    /// </summary>
    [JsonStringEnumMemberName("measures")] Measures,

    /// <summary>How the values of one measure spread, over every row or one dimension value. No range: every row.</summary>
    [JsonStringEnumMemberName("measureSpread")] MeasureSpread,

    /// <summary>An arbitrary multi-dimensional analytical query (COUNT/SUM/AVG/MIN/MAX/P10/P50/P90/FIRST/LAST/RATIO) with filters and 0-2 groupBy dimensions.</summary>
    [JsonStringEnumMemberName("query")] Query,

    /// <summary>Booking pace / pickup: compares current on-the-books totals against an earlier snapshot (GET /api/v1/measures/asof).</summary>
    [JsonStringEnumMemberName("pace")] Pace,
}

/// <summary>
/// How a tile draws its data. The kind says what is read; the chart says how it looks. Leave it out for the kind's
/// usual chart: number for total, bars for timeline and categoryTrend, a line for attribute, a ranked list for
/// terminals and categories.
/// </summary>
internal enum TileChart
{
    /// <summary>One big number. Total only.</summary>
    [JsonStringEnumMemberName("number")] Number,

    /// <summary>Over time: (stacked) columns per bucket. Ranking: horizontal bars.</summary>
    [JsonStringEnumMemberName("bar")] Bar,

    /// <summary>One line per series over time.</summary>
    [JsonStringEnumMemberName("line")] Line,

    /// <summary>Lines with the area under them filled.</summary>
    [JsonStringEnumMemberName("area")] Area,

    /// <summary>Each series' (or row's) share of the whole.</summary>
    [JsonStringEnumMemberName("pie")] Pie,

    /// <summary>A pie with a hole.</summary>
    [JsonStringEnumMemberName("donut")] Donut,

    /// <summary>Measures only: each dimension value's average (or agg) as a dot, on a bar from its p10 to its p90.</summary>
    [JsonStringEnumMemberName("spread")] Spread,

    /// <summary>How the values spread: how many buckets (or rows) fall in each value band.</summary>
    [JsonStringEnumMemberName("histogram")] Histogram,

    /// <summary>Series by time as a grid of shaded cells.</summary>
    [JsonStringEnumMemberName("heatmap")] Heatmap,

    /// <summary>The numbers as a table.</summary>
    [JsonStringEnumMemberName("table")] Table,
}

/// <summary>How a timeline is split into series.</summary>
internal enum TileSplit
{
    [JsonStringEnumMemberName("terminal")] Terminal,
    [JsonStringEnumMemberName("workflow")] Workflow,
    [JsonStringEnumMemberName("archive")] Archive,
    [JsonStringEnumMemberName("file")] File,
}

/// <summary>What a tile compares its range with.</summary>
internal enum TileCompare
{
    /// <summary>The range of the same length just before.</summary>
    [JsonStringEnumMemberName("previousPeriod")] PreviousPeriod,

    /// <summary>The exact same calendar period one year earlier (YoY / STLY).</summary>
    [JsonStringEnumMemberName("samePeriodLastYear")] SamePeriodLastYear,
}

/// <summary>
/// Which value a tile draws: per bucket for attribute (avg, min, max, last), per dimension value for measures (n, sum,
/// avg, min, max, median, p90).
/// </summary>
internal enum TileAgg
{
    [JsonStringEnumMemberName("avg")] Avg,
    [JsonStringEnumMemberName("min")] Min,
    [JsonStringEnumMemberName("max")] Max,
    [JsonStringEnumMemberName("last")] Last,
    [JsonStringEnumMemberName("n")] N,
    [JsonStringEnumMemberName("sum")] Sum,
    [JsonStringEnumMemberName("median")] Median,
    [JsonStringEnumMemberName("p90")] P90,
    [JsonStringEnumMemberName("ratio")] Ratio,
}

internal sealed record TileFilterSpec
{
    public required string Field { get; init; }
    public required string Op { get; init; }
    public string? Value { get; init; }
    public IReadOnlyList<string>? Values { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public string? Workflow { get; init; }
}

/// <summary>
/// A tile of a dashboard: what to ask fbmcp-c and how to draw it. It holds no data; the portal reads the numbers
/// with the user's own token when it draws the tile. Give <see cref="Range"/>, or <see cref="From"/> and <see cref="To"/>.
/// </summary>
internal sealed record TileSpec
{
    public required TileKind Kind { get; init; }

    /// <summary>1-80 characters.</summary>
    public required string Title { get; init; }

    /// <summary>A line under the title, at most 200 characters. For note tiles, required: the note, at most 2000.</summary>
    public string? Note { get; init; }

    /// <summary>Only this workflow. Empty: every workflow (or those of <see cref="Workflows"/>).</summary>
    public string? Workflow { get; init; }

    /// <summary>
    /// Only these workflows: 2-20 ids, instead of <see cref="Workflow"/>. Not for kinds that belong to one workflow
    /// (categories, categoryTrend, attribute, ruleOutcomes, ruleDurations), nor for agents and note.
    /// </summary>
    public IReadOnlyList<string>? Workflows { get; init; }

    /// <summary>Only this terminal. Not for categories and categoryTrend.</summary>
    public string? Terminal { get; init; }

    /// <summary>A relative range in UTC: today, yesterday, last_week, last_Nd (1-366) or last_Nh (1-8784).</summary>
    public string? Range { get; init; }

    /// <summary>The start of a fixed range, with <see cref="To"/>, instead of <see cref="Range"/>.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>The end of a fixed range, exclusive.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>For total and terminals.</summary>
    public TileCompare? Compare { get; init; }

    /// <summary>For timeline: split into series. Empty: one series.</summary>
    public TileSplit? By { get; init; }

    /// <summary>For categories and categoryTrend, required: the category name.</summary>
    public string? Category { get; init; }

    /// <summary>For attribute, required: the numeric attribute.</summary>
    public string? Attr { get; init; }

    /// <summary>For attribute: the value per bucket (avg, min, max, last; default avg). For measures: the value per
    /// dimension value (n, sum, avg, min, max, median, p90; default avg, or n for the row count).</summary>
    public TileAgg? Agg { get; init; }

    /// <summary>For measures and measureSpread: a measure field of the dataset. Empty for measures: the row count.</summary>
    public string? Measure { get; init; }

    /// <summary>For measures and measureSpread: a dimension field, or "@source". Empty: every row together.</summary>
    public string? Dimension { get; init; }

    /// <summary>
    /// For measures: a second workflow whose <see cref="Dimension"/> groups this workflow's measure, linked by the
    /// subject field both datasets share (docs/features/measures.md, "Group by"). Each subject's average of the measure is
    /// grouped by the subject's value of the dimension, and <see cref="Agg"/> (avg, median, min, max or n) is taken over the
    /// subjects of each value. For example the average grade per school, when grades have no school field.
    /// </summary>
    public string? DimensionWorkflow { get; init; }

    /// <summary>
    /// For measures, a two-factor view: a second dimension field. Each cell of a grid is the <see cref="Agg"/> (avg, median,
    /// min, max or n) over the subjects that have one value of <see cref="Dimension"/> and one of this, for example the average
    /// grade by study time (rows) and the mother's education (columns). Needs <see cref="Dimension"/> and <see cref="Measure"/>;
    /// drawn as a heatmap or a table.
    /// </summary>
    public string? Dimension2 { get; init; }

    /// <summary>
    /// For measures, "who are the best": the 1-100 subjects with the highest average of <see cref="Measure"/> (each subject's
    /// own average), and how many of them have each value of <see cref="Dimension"/>, next to the share of all subjects.
    /// Needs <see cref="Measure"/> and <see cref="Dimension"/> (also from <see cref="DimensionWorkflow"/>); leave <see cref="Agg"/> out.
    /// </summary>
    public int? Top { get; init; }

    /// <summary>For measures with <see cref="Dimension2"/>: the workflow that has it, when it is not the tile's own (linked by the subject both share).</summary>
    public string? Dimension2Workflow { get; init; }

    /// <summary>For measureSpread with <see cref="Dimension"/>, required: the dimension value whose spread is drawn.</summary>
    public string? Value { get; init; }

    /// <summary>For ruleOutcomes and ruleDurations, required with <see cref="Workflow"/>: the rule's name.</summary>
    public string? Rule { get; init; }

    /// <summary>For timeline and attribute: text the raw line contains.</summary>
    public string? Text { get; init; }

    /// <summary>How to draw the data (<see cref="TileSpecs.ChartsFor"/> says which fit the kind). Empty: the kind's usual chart.</summary>
    public TileChart? Chart { get; init; }

    /// <summary>
    /// For terminals, categories and measures: how many to show (1-20, default 10). For timeline: the most series (1-20,
    /// default 8). For attention and runs: the most items (1-20, default 8). For workflows: the most rows (1-20,
    /// default 10).
    /// </summary>
    public int? Limit { get; init; }

    /// <summary>Optional row/dimension filters for timeline, attribute, measures, measureSpread and query tiles (at most 10).</summary>
    public IReadOnlyList<TileFilterSpec>? Filters { get; init; }

    /// <summary>For attribute tiles: split the numeric series by a dimension attribute or <c>@source</c> (top 12 series).</summary>
    public string? SeriesBy { get; init; }

    /// <summary>For query tiles: 0-2 dimensions to group by (field names, <c>@source</c>, or <c>@time</c>).</summary>
    public IReadOnlyList<string>? GroupBy { get; init; }

    /// <summary>Denominator field for query tiles with agg: ratio (computes sum(measure) / sum(denominator)).</summary>
    public string? Denominator { get; init; }

    /// <summary>Lookback window in days (1-366, default 30) for pace tiles.</summary>
    public int? LookbackDays { get; init; }

    /// <summary>
    /// For attention and workflows tiles: the thresholds this tile uses instead of each workflow's own, by the same names
    /// (a workflows tile only takes eventsRatio and eventsMinExtra). Empty: each workflow's own.
    /// </summary>
    public JsonObject? Thresholds { get; init; }
}

/// <summary>Reads and checks tile specs. The portal, fbmcp-assist and the dashboards API all use these rules.</summary>
internal static partial class TileSpecs
{
    public const int MaxLimit = 20;
    public const int MaxDays = 366;
    public const int MaxFixedDays = 1826;
    private static readonly string[] EventThresholds = ["eventsRatio", "eventsMinExtra"];

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>
    /// Reads a spec from JSON. Errors are keyed by field, with <paramref name="prefix"/> in front
    /// (for example "tiles[2].spec."), so a caller (a person or a model) can fix the field.
    /// </summary>
    public static TileSpec? Parse(JsonNode? node, string prefix, Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (node is not JsonObject obj)
        {
            errors[prefix.TrimEnd('.')] = ["a JSON object"];
            return null;
        }
        try
        {
            return obj.Deserialize<TileSpec>(Options);
        }
        catch (JsonException e)
        {
            string path = e.Path is { Length: > 2 } p ? p[2..] : "";
            errors[prefix + path] = [Explain(e, path)];
            return null;
        }
    }

    /// <summary>Checks the rules that JSON types cannot say, and returns the spec with its defaults filled in.</summary>
    public static TileSpec Check(TileSpec s, string prefix, Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(errors);
        void Error(string field, string message) => errors[prefix + field] = [message];

        if (string.IsNullOrWhiteSpace(s.Title) || s.Title.Trim().Length > 80) Error("title", "1-80 characters");
        bool status = IsStatus(s.Kind);
        if (s.Kind == TileKind.Note)
        {
            if (string.IsNullOrWhiteSpace(s.Note)) Error("note", "required for note tiles: the text, 1-2000 characters");
            else if (s.Note.Length > 2000) Error("note", "at most 2000 characters");
        }
        else if (s.Note is { Length: > 200 }) Error("note", "at most 200 characters");
        if (status && s.Workflow is not null && s.Kind is TileKind.Agents or TileKind.Note) Error("workflow", $"{Name(s.Kind)} tiles have no workflow; leave it out");
        if (s.Kind == TileKind.Workflows && s.Workflow is not null) Error("workflow", "workflows tiles show every workflow, or several (workflows); leave it out");
        if (s.Workflows is not null)
        {
            if (s.Workflow is not null) Error("workflows", "give workflow for one, or workflows for several, not both");
            else if (s.Kind is TileKind.Agents or TileKind.Note) Error("workflows", $"{Name(s.Kind)} tiles have no workflow; leave it out");
            else if (OneWorkflowOnly(s.Kind)) Error("workflows", $"{Name(s.Kind)} tiles show one workflow; give workflow");
            else if (WorkflowSetError(s.Workflows) is { } setError) Error("workflows", setError);
        }
        if (status && s.Terminal is not null) Error("terminal", $"{Name(s.Kind)} tiles have no terminal; leave it out");
        if (s.Workflow is { Length: 0 or > 128 }) Error("workflow", "1-128 characters, or leave it out for every workflow");
        if (s.Terminal is { Length: 0 or > 256 }) Error("terminal", "1-256 characters, or leave it out for every terminal");
        if (s.Text is { Length: 0 or > 256 }) Error("text", "1-256 characters");

        bool hasRange = !string.IsNullOrWhiteSpace(s.Range);
        bool hasFixed = s.From is not null || s.To is not null;
        if (status)
        {
            if (hasRange || hasFixed) Error("range", $"{Name(s.Kind)} tiles have no range; leave range, from and to out");
        }
        else if (hasRange && hasFixed) Error("range", "give range, or from and to, not both");
        else if (!hasRange && !hasFixed && (IsMeasureKind(s.Kind) || s.Kind is TileKind.Query or TileKind.Pace)) { } // Every row, with or without a time.
        else if (!hasRange && !hasFixed) Error("range", "required: today, yesterday, last_week, last_Nd or last_Nh; or give from and to");
        else if (hasRange && RangeError(s.Range!) is { } rangeError) Error("range", rangeError);
        else if (hasFixed)
        {
            if (s.From is null) Error("from", "required with to");
            else if (s.To is null) Error("to", "required with from");
            else if (s.To <= s.From) Error("to", "must be after from");
            else if (s.To - s.From > TimeSpan.FromDays(MaxFixedDays)) Error("to", $"the range may be at most {MaxFixedDays} days");
        }

        bool categoryKind = s.Kind is TileKind.Categories or TileKind.CategoryTrend;
        if (s.Compare is not null && s.Kind is not (TileKind.Total or TileKind.Terminals)) Error("compare", "only for total and terminals");
        if (s.By is not null && s.Kind != TileKind.Timeline) Error("by", "only for timeline");
        if (s.Text is not null && s.Kind is not (TileKind.Timeline or TileKind.Attribute)) Error("text", "only for timeline and attribute");
        if (s.Terminal is not null && categoryKind) Error("terminal", "categories have no terminal filter; leave it out");
        bool measureKind = IsMeasureKind(s.Kind);
        bool queryKind = s.Kind == TileKind.Query;
        bool paceKind = s.Kind == TileKind.Pace;
        bool analyticsKind = measureKind || queryKind || paceKind;
        if (s.Agg is not null && s.Kind is not (TileKind.Attribute or TileKind.Measures or TileKind.Query))
            Error("agg", "only for attribute, measures and query");
        if (s.Kind == TileKind.Attribute && s.Agg is not (null or TileAgg.Avg or TileAgg.Sum or TileAgg.Min or TileAgg.Max or TileAgg.Last))
            Error("agg", "for attribute: one of avg, sum, min, max, last");
        if (s.Kind == TileKind.Measures && s.Agg is TileAgg.Last or TileAgg.Ratio) Error("agg", "for measures: one of n, sum, avg, min, max, median, p90");
        if (s.Denominator is not null)
        {
            if (s.Kind != TileKind.Query || s.Agg != TileAgg.Ratio)
                Error("denominator", "only for query tiles with agg ratio");
            else if (!AttrName().IsMatch(s.Denominator))
                Error("denominator", "1-128 characters: a field name");
        }
        else if (s.Kind == TileKind.Query && s.Agg == TileAgg.Ratio)
        {
            Error("denominator", "required with agg ratio");
        }
        if (s.LookbackDays is not null)
        {
            if (!paceKind) Error("lookbackDays", "only for pace tiles");
            else if (s.LookbackDays is < 1 or > 366) Error("lookbackDays", "1-366 days");
        }
        if (paceKind && string.IsNullOrEmpty(s.Workflow)) Error("workflow", "required for pace tiles");
        if (s.Kind is TileKind.Measures or TileKind.Query && string.IsNullOrEmpty(s.Measure) && s.Agg is not (null or TileAgg.N))
            Error("agg", "without a measure the tile counts rows: leave agg out, or give n");
        if (!analyticsKind)
        {
            if (s.Measure is not null) Error("measure", "only for measures, measureSpread and query");
            if (s.Dimension is not null) Error("dimension", "only for measures, measureSpread and query");
        }
        if (s.Value is not null && s.Kind != TileKind.MeasureSpread) Error("value", "only for measureSpread");
        if (s.SeriesBy is not null)
        {
            if (s.Kind != TileKind.Attribute) Error("seriesBy", "only for attribute");
            else if (!SeriesByName().IsMatch(s.SeriesBy)) Error("seriesBy", "@source or 1-128 letters, digits, '_', '.', '-'");
        }
        if (s.GroupBy is not null)
        {
            if (!queryKind) Error("groupBy", "only for query");
            else if (s.GroupBy.Count > 2) Error("groupBy", "at most 2 dimensions");
            else
            {
                for (int i = 0; i < s.GroupBy.Count; i++)
                {
                    string g = s.GroupBy[i];
                    if (string.IsNullOrWhiteSpace(g) || !GroupFieldName().IsMatch(g))
                    {
                        Error($"groupBy[{i}]", "1-128 characters: a field name, @source or @time");
                    }
                }
            }
        }
        if (s.Filters is not null)
        {
            if (s.Kind is not (TileKind.Attribute or TileKind.Timeline or TileKind.Measures or TileKind.MeasureSpread or TileKind.Query))
            {
                Error("filters", "only for timeline, attribute, measures, measureSpread and query");
            }
            else if (s.Filters.Count > 10)
            {
                Error("filters", "at most 10 filters");
            }
            else
            {
                for (int i = 0; i < s.Filters.Count; i++)
                {
                    TileFilterSpec f = s.Filters[i];
                    string fp = $"filters[{i}].";
                    if (string.IsNullOrWhiteSpace(f.Field) || !GroupFieldName().IsMatch(f.Field))
                        Error(fp + "field", "1-128 characters: a field name, @source or @time");
                    if (f.Workflow is not null && !AttrName().IsMatch(f.Workflow))
                        Error(fp + "workflow", "one workflow id");
                    switch (f.Op)
                    {
                        case "eq" or "neq" or "contains":
                            if (f.Value is null) Error(fp + "value", $"'{f.Op}' requires value");
                            break;
                        case "in":
                            if (f.Values is null || f.Values.Count is 0 or > 256) Error(fp + "values", "'in' requires 1-256 values");
                            break;
                        case "range":
                            if (f.Min is null && f.Max is null) Error($"filters[{i}]", "'range' requires min, max or both");
                            else if (f.Min is { } lo && f.Max is { } hi && lo > hi) Error($"filters[{i}]", "min must not exceed max");
                            break;
                        case "isNull" or "notNull":
                            break;
                        default:
                            Error(fp + "op", "one of eq, neq, in, contains, range, isNull, notNull");
                            break;
                    }
                }
            }
        }
        if (s.DimensionWorkflow is not null)
        {
            if (s.Kind is not (TileKind.Measures or TileKind.Query)) Error("dimensionWorkflow", "only for measures and query");
            else
            {
                if (!AttrName().IsMatch(s.DimensionWorkflow)) Error("dimensionWorkflow", "one workflow id");
                if (string.IsNullOrEmpty(s.Workflow)) Error("workflow", "required with dimensionWorkflow");
                else if (string.Equals(s.DimensionWorkflow, s.Workflow, StringComparison.Ordinal)) Error("dimensionWorkflow", "leave it out to group by this workflow's own dimension");
                if (string.IsNullOrEmpty(s.Measure)) Error("measure", "required with dimensionWorkflow: the measure whose per-subject average is grouped");
                if (string.IsNullOrEmpty(s.Dimension) || s.Dimension == "@source") Error("dimension", "required with dimensionWorkflow: a dimension field of that workflow");
                if (s.Agg is not (null or TileAgg.Avg or TileAgg.Median or TileAgg.Min or TileAgg.Max or TileAgg.N))
                    Error("agg", "with dimensionWorkflow: one of avg, median, min, max, n (the subjects)");
                if (s.Chart is TileChart.Spread) Error("chart", "with dimensionWorkflow: bar, table, or pie and donut for agg n");
                if (s.Chart is TileChart.Pie or TileChart.Donut && s.Agg != TileAgg.N) Error("chart", "with dimensionWorkflow, pie and donut need agg n");
            }
        }
        if (s.Dimension2 is not null || s.Dimension2Workflow is not null)
        {
            if (s.Kind is not (TileKind.Measures or TileKind.Query)) Error("dimension2", "only for measures and query");
            else
            {
                if (string.IsNullOrEmpty(s.Dimension2) || s.Dimension2 == "@source" || !FieldName().IsMatch(s.Dimension2)) Error("dimension2", "a dimension field of the dataset (not @source), for the grid's columns");
                if (string.IsNullOrEmpty(s.Measure)) Error("measure", "required with dimension2: the measure whose per-subject average fills the grid");
                if (string.IsNullOrEmpty(s.Dimension) || s.Dimension == "@source") Error("dimension", "required with dimension2: a dimension field, for the grid's rows");
                if (s.Dimension2Workflow is not null && !AttrName().IsMatch(s.Dimension2Workflow)) Error("dimension2Workflow", "one workflow id");
                if (string.Equals(s.Dimension2Workflow, s.Workflow, StringComparison.Ordinal)) Error("dimension2Workflow", "leave it out for this workflow's own dimension");
                if (string.Equals(s.Dimension2, s.Dimension, StringComparison.Ordinal)
                    && string.Equals(s.Dimension2Workflow ?? s.Workflow, s.DimensionWorkflow ?? s.Workflow, StringComparison.Ordinal))
                    Error("dimension2", "a different field than dimension");
                if (s.Agg is not (null or TileAgg.Avg or TileAgg.Median or TileAgg.Min or TileAgg.Max or TileAgg.N))
                    Error("agg", "with dimension2: one of avg, median, min, max, n (the subjects)");
                if (s.Chart is not (null or TileChart.Heatmap or TileChart.Table)) Error("chart", "with dimension2: heatmap or table");
            }
        }
        if (s.Top is not null)
        {
            if (s.Kind is not (TileKind.Measures or TileKind.Query)) Error("top", "only for measures and query");
            else
            {
                if (s.Top is < 1 or > 100) Error("top", "1-100");
                if (string.IsNullOrEmpty(s.Measure)) Error("measure", "required with top: the measure whose per-subject average ranks the subjects");
                if (string.IsNullOrEmpty(s.Dimension) || s.Dimension == "@source") Error("dimension", "required with top: the dimension to compare the top subjects by");
                if (s.Agg is not null) Error("agg", "with top: leave agg out");
                if (s.Dimension2 is not null) Error("top", "not with dimension2: a cohort is shown by one dimension");
                if (s.Chart is not (null or TileChart.Bar or TileChart.Table)) Error("chart", "with top: bar or table");
            }
        }
        if (analyticsKind)
        {
            if (measureKind && string.IsNullOrWhiteSpace(s.Workflow)) Error("workflow", "required: measures belong to one workflow's dataset");
            if (queryKind && string.IsNullOrWhiteSpace(s.Workflow) && (s.Workflows is null || s.Workflows.Count == 0)) Error("workflow", "required: query needs workflow or workflows");
            if (s.Terminal is not null) Error("terminal", $"{Name(s.Kind)} tiles have no terminal filter; use dimension @source or filters");
            if (s.Measure is { } m && !FieldName().IsMatch(m)) Error("measure", "1-128 characters: a measure field of the dataset");
            if (s.Dimension is { } d && !GroupFieldName().IsMatch(d)) Error("dimension", "1-128 characters: a dimension field, @source or @time");
            if (s.Kind == TileKind.MeasureSpread)
            {
                if (string.IsNullOrEmpty(s.Measure)) Error("measure", "required: a measure field of the dataset");
                if (!string.IsNullOrEmpty(s.Dimension) && s.Value is null) Error("value", "required with dimension: the value whose spread is drawn");
                if (string.IsNullOrEmpty(s.Dimension) && s.Value is not null) Error("value", "only with dimension");
                if (s.Value is { Length: > 512 }) Error("value", "at most 512 characters");
            }
        }
        if (s.Attr is not null && s.Kind != TileKind.Attribute) Error("attr", "only for attribute");
        if (s.Category is not null && !categoryKind) Error("category", "only for categories and categoryTrend");
        if (categoryKind && string.IsNullOrWhiteSpace(s.Category)) Error("category", "required: the category name from the workflow's categories");
        if (s.Category is { Length: > 128 }) Error("category", "at most 128 characters");
        if (s.Kind == TileKind.Attribute && (s.Attr is null || !AttrName().IsMatch(s.Attr))) Error("attr", "required: 1-128 letters, digits, '_', '.', '-'");
        bool ruleKind = s.Kind is TileKind.RuleOutcomes or TileKind.RuleDurations;
        if (s.Rule is not null && !ruleKind) Error("rule", "only for ruleOutcomes and ruleDurations");
        if (ruleKind && !RuleNames.IsValid(s.Rule)) Error("rule", "required: the rule's name from list_rules (lower case letters, digits, '_', '-')");
        if (ruleKind && string.IsNullOrWhiteSpace(s.Workflow)) Error("workflow", "required for rule tiles: the workflow the rule belongs to");
        if (s.Limit is not null && s.Kind is not (TileKind.Terminals or TileKind.Categories or TileKind.Timeline or TileKind.Attention
                or TileKind.Runs or TileKind.Workflows or TileKind.Measures or TileKind.Query))
        {
            Error("limit", "only for terminals, categories, timeline, attention, runs, workflows, measures and query");
        }
        if (s.Limit is < 1 or > MaxLimit) Error("limit", $"1-{MaxLimit}");
        if (s.Thresholds is not null)
        {
            if (s.Kind is not (TileKind.Attention or TileKind.Workflows)) Error("thresholds", "only for attention and workflows");
            else ThresholdRules.Check(s.Thresholds, s.Kind == TileKind.Workflows ? EventThresholds : ThresholdRules.All, prefix + "thresholds.", errors);
        }
        if (s.Chart is not null && status) Error("chart", $"{Name(s.Kind)} tiles have one way to draw; leave chart out");
        else if (s.Chart is { } chart && !ChartsFor(s.Kind).Contains(chart))
        {
            Error("chart", $"for {Name(s.Kind)}: one of {string.Join(", ", ChartsFor(s.Kind).Select(Name))}");
        }
        else if (s is { Kind: TileKind.Measures, Chart: TileChart.Heatmap, Dimension2: null })
        {
            Error("chart", "heatmap needs dimension2: a grid of two dimensions");
        }
        else if (s is { Kind: TileKind.Measures, Chart: TileChart.Pie or TileChart.Donut } && !string.IsNullOrEmpty(s.Measure)
                 && s.Agg is not (TileAgg.N or TileAgg.Sum))
        {
            // Averages, extremes and percentiles do not add up, so they have no share of a whole.
            Error("chart", "pie and donut need values that add up: the row count, or agg n or sum");
        }
        else if (s is { Kind: TileKind.Measures, Chart: TileChart.Spread }
                 && (string.IsNullOrEmpty(s.Measure) || s.Agg is TileAgg.N or TileAgg.Sum))
        {
            // A spread is of one measure's values; a count or a total has none.
            Error("chart", "spread needs a measure and an agg that is a value of it: avg, median, min, max or p90");
        }

        return s with
        {
            Title = s.Title.Trim(),
            Thresholds = s.Thresholds is { Count: > 0 } ? s.Thresholds : null,
            Range = hasRange ? s.Range!.Trim().ToLowerInvariant() : null,
            Workflows = s.Workflows?.Select(w => w?.Trim() ?? "").ToList(),
            Agg = s.Kind switch
            {
                TileKind.Attribute => s.Agg ?? TileAgg.Avg,
                TileKind.Measures or TileKind.Query => s.Agg ?? (string.IsNullOrEmpty(s.Measure) ? TileAgg.N : TileAgg.Avg),
                _ => null,
            },
            Limit = s.Kind switch
            {
                TileKind.Terminals or TileKind.Categories or TileKind.Workflows or TileKind.Measures or TileKind.Query => s.Limit ?? 10,
                TileKind.Timeline or TileKind.Attention or TileKind.Runs => s.Limit ?? 8,
                _ => null,
            },
            LookbackDays = s.Kind == TileKind.Pace ? s.LookbackDays ?? 30 : null,
        };
    }

    /// <summary>The most workflows a tile or a dashboard filter may name.</summary>
    public const int MaxWorkflows = 20;

    /// <summary>Kinds whose category, number or rule belongs to one workflow's config: they take one workflow, never several.</summary>
    public static bool OneWorkflowOnly(TileKind kind) =>
        kind is TileKind.Categories or TileKind.CategoryTrend or TileKind.Attribute or TileKind.RuleOutcomes or TileKind.RuleDurations
            or TileKind.Measures or TileKind.MeasureSpread or TileKind.Pace;

    /// <summary>Kinds that read a dataset's measures: one workflow, an optional range (none: every row).</summary>
    public static bool IsMeasureKind(TileKind kind) => kind is TileKind.Measures or TileKind.MeasureSpread;

    /// <summary>Null when <paramref name="ids"/> is a usable set: 2-20 workflow ids of 1-128 characters, each once.</summary>
    public static string? WorkflowSetError(IReadOnlyList<string?> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count is < 2 or > MaxWorkflows) return $"2-{MaxWorkflows} workflow ids; for one, give workflow; for every workflow, leave both out";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? id in ids)
        {
            string w = id?.Trim() ?? "";
            if (w.Length is 0 or > 128) return "each workflow id 1-128 characters";
            if (!seen.Add(w)) return $"{w} is named twice";
        }
        return null;
    }

    /// <summary>Kinds that show status or text, not a range of data: no range, no terminal, no chart.</summary>
    public static bool IsStatus(TileKind kind) => kind is TileKind.Attention or TileKind.Runs or TileKind.Agents or TileKind.Note;

    /// <summary>The charts that fit a kind's data: over time, a ranking or one number. None for status kinds.</summary>
    public static IReadOnlyList<TileChart> ChartsFor(TileKind kind) => kind switch
    {
        TileKind.Total => [TileChart.Number],
        TileKind.Timeline or TileKind.CategoryTrend =>
            [TileChart.Bar, TileChart.Line, TileChart.Area, TileChart.Pie, TileChart.Donut, TileChart.Histogram, TileChart.Heatmap, TileChart.Table],
        // Averages and maxima do not add up, so they have no share of a whole (pie, donut).
        TileKind.Attribute => [TileChart.Line, TileChart.Area, TileChart.Bar, TileChart.Histogram, TileChart.Heatmap, TileChart.Table],
        // Outcomes add up like matches over time.
        TileKind.RuleOutcomes =>
            [TileChart.Bar, TileChart.Line, TileChart.Area, TileChart.Pie, TileChart.Donut, TileChart.Heatmap, TileChart.Table],
        // Percentiles neither add up nor spread into bands: lines, columns or numbers only.
        TileKind.RuleDurations => [TileChart.Line, TileChart.Area, TileChart.Bar, TileChart.Table],
        // Each row against its own usual: a grid of cells is the only way that reads.
        TileKind.Workflows => [TileChart.Heatmap],
        // A ranking of dimension values; pie and donut only when the values add up (checked with agg); a heatmap only with dimension2.
        TileKind.Measures => [TileChart.Bar, TileChart.Spread, TileChart.Table, TileChart.Pie, TileChart.Donut, TileChart.Heatmap],
        // One spread: value bands, or its percentiles as a table.
        TileKind.MeasureSpread => [TileChart.Histogram, TileChart.Table],
        TileKind.Query => [TileChart.Number, TileChart.Bar, TileChart.Line, TileChart.Area, TileChart.Pie, TileChart.Donut, TileChart.Spread, TileChart.Histogram, TileChart.Heatmap, TileChart.Table],
        TileKind.Pace => [TileChart.Line, TileChart.Area, TileChart.Bar, TileChart.Table],
        TileKind.Attention or TileKind.Runs or TileKind.Agents or TileKind.Note => [],
        _ => [TileChart.Bar, TileChart.Pie, TileChart.Donut, TileChart.Histogram, TileChart.Table],
    };

    /// <summary>An enum value as it is written in JSON.</summary>
    private static string Name<T>(T value) where T : struct, Enum =>
        typeof(T).GetField(value.ToString())!.GetCustomAttributes(typeof(JsonStringEnumMemberNameAttribute), false)
            .OfType<JsonStringEnumMemberNameAttribute>().Single().Name;

    /// <summary>Null when <paramref name="range"/> is a relative range the portal can resolve.</summary>
    public static string? RangeError(string range)
    {
        string r = range.Trim().ToLowerInvariant();
        if (r is "today" or "yesterday" or "last_week")
        {
            return null;
        }
        Match m = RelativePattern().Match(r);
        if (!m.Success)
        {
            return "today, yesterday, last_week, last_Nd (e.g. last_7d) or last_Nh (e.g. last_24h)";
        }
        int n = int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture);
        int max = m.Groups["unit"].Value == "d" ? MaxDays : MaxDays * 24;
        return n is >= 1 && n <= max ? null : $"N from 1 to {max}";
    }

    private static string Explain(JsonException e, string path) => path switch
    {
        _ when e.Message.Contains("could not be mapped", StringComparison.Ordinal) => "unknown field; leave it out",
        _ when e.Message.Contains("missing required properties", StringComparison.Ordinal) => "kind and title are required",
        "" => "not a tile spec: " + e.Message,
        "kind" => "one of total, timeline, terminals, categories, categoryTrend, attribute, ruleOutcomes, ruleDurations, workflows, measures, measureSpread, query, pace, attention, runs, agents, note",
        "by" => "one of terminal, workflow, archive, file",
        "compare" => "previousPeriod or samePeriodLastYear",
        "agg" => "one of avg, sum, min, max, last (attribute); n, sum, avg, min, max, median, p90 (measures/query); ratio (query)",
        "chart" => "one of number, bar, line, area, pie, donut, histogram, heatmap, table",
        "from" or "to" => "an ISO 8601 time, for example 2026-11-30T00:00:00Z",
        "limit" => "a whole number",
        "thresholds" => "an object of threshold names and numbers",
        _ => "wrong type",
    };

    [GeneratedRegex("^last_(?<n>[0-9]{1,4})(?<unit>[dh])$", RegexOptions.CultureInvariant)]
    private static partial Regex RelativePattern();

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex AttrName();

    /// <summary>A dataset field name, or @source; may be empty (every row, or the row count).</summary>
    [GeneratedRegex("^(@source|[^@\\p{Cc}][^\\p{Cc}]{0,127})?$", RegexOptions.CultureInvariant)]
    private static partial Regex FieldName();

    [GeneratedRegex("^(@source|@time|[^@\\p{Cc}][^\\p{Cc}]{0,127})$", RegexOptions.CultureInvariant)]
    private static partial Regex GroupFieldName();

    [GeneratedRegex("^(@source|[A-Za-z0-9_.-]{1,128})$", RegexOptions.CultureInvariant)]
    private static partial Regex SeriesByName();
}
