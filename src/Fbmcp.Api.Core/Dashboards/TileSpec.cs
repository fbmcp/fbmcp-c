// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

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
}

/// <summary>Which value of a numeric attribute an attribute tile draws per bucket.</summary>
internal enum TileAgg
{
    [JsonStringEnumMemberName("avg")] Avg,
    [JsonStringEnumMemberName("min")] Min,
    [JsonStringEnumMemberName("max")] Max,
    [JsonStringEnumMemberName("last")] Last,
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

    /// <summary>A line under the title, at most 200 characters.</summary>
    public string? Note { get; init; }

    /// <summary>Only this workflow. Empty: every workflow.</summary>
    public string? Workflow { get; init; }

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

    /// <summary>For attribute: the value per bucket. Default avg.</summary>
    public TileAgg? Agg { get; init; }

    /// <summary>For timeline and attribute: text the raw line contains.</summary>
    public string? Text { get; init; }

    /// <summary>How to draw the data (<see cref="TileSpecs.ChartsFor"/> says which fit the kind). Empty: the kind's usual chart.</summary>
    public TileChart? Chart { get; init; }

    /// <summary>For terminals and categories: how many to show (1-20, default 10). For timeline: the most series (1-20, default 8).</summary>
    public int? Limit { get; init; }
}

/// <summary>Reads and checks tile specs. The portal, fbmcp-assist and the dashboards API all use these rules.</summary>
internal static partial class TileSpecs
{
    public const int MaxLimit = 20;
    public const int MaxDays = 366;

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
        if (s.Note is { Length: > 200 }) Error("note", "at most 200 characters");
        if (s.Workflow is { Length: 0 or > 128 }) Error("workflow", "1-128 characters, or leave it out for every workflow");
        if (s.Terminal is { Length: 0 or > 256 }) Error("terminal", "1-256 characters, or leave it out for every terminal");
        if (s.Text is { Length: 0 or > 256 }) Error("text", "1-256 characters");

        bool hasRange = !string.IsNullOrWhiteSpace(s.Range);
        bool hasFixed = s.From is not null || s.To is not null;
        if (hasRange && hasFixed) Error("range", "give range, or from and to, not both");
        else if (!hasRange && !hasFixed) Error("range", "required: today, yesterday, last_week, last_Nd or last_Nh; or give from and to");
        else if (hasRange && RangeError(s.Range!) is { } rangeError) Error("range", rangeError);
        else if (hasFixed)
        {
            if (s.From is null) Error("from", "required with to");
            else if (s.To is null) Error("to", "required with from");
            else if (s.To <= s.From) Error("to", "must be after from");
            else if (s.To - s.From > TimeSpan.FromDays(MaxDays)) Error("to", $"the range may be at most {MaxDays} days");
        }

        bool categoryKind = s.Kind is TileKind.Categories or TileKind.CategoryTrend;
        if (s.Compare is not null && s.Kind is not (TileKind.Total or TileKind.Terminals)) Error("compare", "only for total and terminals");
        if (s.By is not null && s.Kind != TileKind.Timeline) Error("by", "only for timeline");
        if (s.Text is not null && s.Kind is not (TileKind.Timeline or TileKind.Attribute)) Error("text", "only for timeline and attribute");
        if (s.Terminal is not null && categoryKind) Error("terminal", "categories have no terminal filter; leave it out");
        if (s.Agg is not null && s.Kind != TileKind.Attribute) Error("agg", "only for attribute");
        if (s.Attr is not null && s.Kind != TileKind.Attribute) Error("attr", "only for attribute");
        if (s.Category is not null && !categoryKind) Error("category", "only for categories and categoryTrend");
        if (categoryKind && string.IsNullOrWhiteSpace(s.Category)) Error("category", "required: the category name from the workflow's categories");
        if (s.Category is { Length: > 128 }) Error("category", "at most 128 characters");
        if (s.Kind == TileKind.Attribute && (s.Attr is null || !AttrName().IsMatch(s.Attr))) Error("attr", "required: 1-128 letters, digits, '_', '.', '-'");
        if (s.Limit is not null && s.Kind is not (TileKind.Terminals or TileKind.Categories or TileKind.Timeline)) Error("limit", "only for terminals, categories and timeline");
        if (s.Limit is < 1 or > MaxLimit) Error("limit", $"1-{MaxLimit}");
        if (s.Chart is { } chart && !ChartsFor(s.Kind).Contains(chart))
        {
            Error("chart", $"for {Name(s.Kind)}: one of {string.Join(", ", ChartsFor(s.Kind).Select(Name))}");
        }

        return s with
        {
            Title = s.Title.Trim(),
            Range = hasRange ? s.Range!.Trim().ToLowerInvariant() : null,
            Agg = s.Kind == TileKind.Attribute ? s.Agg ?? TileAgg.Avg : null,
            Limit = s.Kind switch
            {
                TileKind.Terminals or TileKind.Categories => s.Limit ?? 10,
                TileKind.Timeline => s.Limit ?? 8,
                _ => null,
            },
        };
    }

    /// <summary>The charts that fit a kind's data: over time, a ranking or one number.</summary>
    public static IReadOnlyList<TileChart> ChartsFor(TileKind kind) => kind switch
    {
        TileKind.Total => [TileChart.Number],
        TileKind.Timeline or TileKind.CategoryTrend =>
            [TileChart.Bar, TileChart.Line, TileChart.Area, TileChart.Pie, TileChart.Donut, TileChart.Histogram, TileChart.Heatmap, TileChart.Table],
        // Averages and maxima do not add up, so they have no share of a whole (pie, donut).
        TileKind.Attribute => [TileChart.Line, TileChart.Area, TileChart.Bar, TileChart.Histogram, TileChart.Heatmap, TileChart.Table],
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
        "kind" => "one of total, timeline, terminals, categories, categoryTrend, attribute",
        "by" => "one of terminal, workflow, archive, file",
        "compare" => "previousPeriod",
        "agg" => "one of avg, min, max, last",
        "chart" => "one of number, bar, line, area, pie, donut, histogram, heatmap, table",
        "from" or "to" => "an ISO 8601 time, for example 2026-11-30T00:00:00Z",
        "limit" => "a whole number",
        _ => "wrong type",
    };

    [GeneratedRegex("^last_(?<n>[0-9]{1,4})(?<unit>[dh])$", RegexOptions.CultureInvariant)]
    private static partial Regex RelativePattern();

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex AttrName();
}
