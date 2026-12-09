// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Query;
using Fbmcp.Api.Core.Segments;

namespace Fbmcp.Api.Tests;

public class QueryEngineTests
{
    private static Dictionary<string, JsonObject?> Datasets() => new(StringComparer.Ordinal)
    {
        ["grades"] = JsonNode.Parse("""
            {
              "fields": {
                "grade": "measure",
                "studytime": "dimension",
                "school": "dimension",
                "student_id": "id",
                "full_name": "personal"
              },
              "subject": { "field": "student_id" }
            }
            """)!.AsObject(),
        ["students"] = JsonNode.Parse("""
            {
              "fields": {
                "guardian": "dimension",
                "student_id": "id",
                "email": "personal"
              },
              "subject": { "field": "student_id" }
            }
            """)!.AsObject(),
    };

    private static (SegmentMeta Meta, SegmentData Data) BuildSampleSegment()
    {
        string[] attrs = ["school", "studytime", "grade", "student_id", "note"];
        var b = new SegmentBuilder(attrs);
        static AttrValueBox S(string s) => new(SegmentFormat.TagString, Encoding.UTF8.GetBytes(s));

        long day0 = new DateTimeOffset(2026, 5, 1, 9, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000L;
        long day1 = new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000L;
        long day2 = new DateTimeOffset(2026, 5, 1, 11, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1_000_000L;

        b.Add(true, day0, 1, 0, "r1"u8, [S("GP"), S("low"), S("10"), S("s1"), S("alpha match")]);
        b.Add(true, day1, 2, 0, "r2"u8, [S("GP"), S("high"), S("18"), S("s2"), S("beta")]);
        b.Add(true, day2, 3, 0, "r3"u8, [S("MS"), S("high"), S("15"), S("s3"), AttrValueBox.Null]);
        b.Add(true, day2 + 1_000_000_000L, 4, 0, "r4"u8, [S("MS"), S("low"), S("12"), S("s4"), S("ALPHA two")]);

        SegmentMeta meta = b.Finish("term-a", "a.zip", "", "grades.csv");
        SegmentData decoded = SegmentData.Decode(meta.Data, meta.RawLength, attrs);
        return (meta, decoded);
    }

    [Fact]
    public void Validator_accepts_valid_shapes_and_refuses_bad_ops_aggs_and_personal_fields()
    {
        Dictionary<string, JsonObject?> datasets = Datasets();
        Dictionary<string, HashSet<string>> personal = datasets.ToDictionary(
            kv => kv.Key,
            kv => Fbmcp.Api.Core.Configs.Datasets.Personal(kv.Value),
            StringComparer.Ordinal);

        var valid = new QueryRequest(
            Workflow: "grades",
            Filters: [new QueryFilter("school", "eq", Value: "GP"), new QueryFilter("grade", "range", Min: 10, Max: 20)],
            GroupBy: [new QueryGroupBy("studytime"), new QueryGroupBy("guardian", Workflow: "students")],
            Metrics: [new QueryMetric("grade", "avg"), new QueryMetric(null, "count", "rows"), new QueryMetric("grade", "p90")]);
        QueryValidator.ValidateShape(valid);
        QueryValidator.ValidatePrivacy(valid, personal, datasets);

        var badOp = new QueryRequest("grades", Filters: [new QueryFilter("school", "like", Value: "G")]);
        Assert.Throws<QueryRefusedException>(() => QueryValidator.ValidateShape(badOp));

        var badAgg = new QueryRequest("grades", Metrics: [new QueryMetric("grade", "median")]);
        Assert.Throws<QueryRefusedException>(() => QueryValidator.ValidateShape(badAgg));

        var badBucket = new QueryRequest("grades", GroupBy: [new QueryGroupBy("school", Bucket: "day")]);
        Assert.Throws<QueryRefusedException>(() => QueryValidator.ValidateShape(badBucket));

        var personalFilter = new QueryRequest("grades", Filters: [new QueryFilter("full_name", "eq", Value: "Alice")]);
        Assert.Throws<QueryRefusedException>(() => QueryValidator.ValidatePrivacy(personalFilter, personal, datasets));

        var personalGroup = new QueryRequest("grades", GroupBy: [new QueryGroupBy("email", Workflow: "students")]);
        Assert.Throws<QueryRefusedException>(() => QueryValidator.ValidatePrivacy(personalGroup, personal, datasets));

        var personalMetric = new QueryRequest("grades", Metrics: [new QueryMetric("full_name", "count")]);
        Assert.Throws<QueryRefusedException>(() => QueryValidator.ValidatePrivacy(personalMetric, personal, datasets));
    }

    [Fact]
    public void Zone_maps_prune_segments_outside_numeric_range_without_decompression()
    {
        (SegmentMeta meta, _) = BuildSampleSegment();
        Assert.False(PostgresFc2QueryEngine.ZoneMapsMatch(
            meta.Data, meta.Attrs, [new QueryFilter("grade", "range", Min: 25, Max: 30)], "grades"));
        Assert.False(PostgresFc2QueryEngine.ZoneMapsMatch(
            meta.Data, meta.Attrs, [new QueryFilter("grade", "range", Min: 0, Max: 5)], "grades"));
        Assert.True(PostgresFc2QueryEngine.ZoneMapsMatch(
            meta.Data, meta.Attrs, [new QueryFilter("grade", "range", Min: 12, Max: 16)], "grades"));
    }

    [Fact]
    public void ScanSegment_supports_all_filter_ops_2d_grouping_time_buckets_first_last_percentiles_and_cohort_top()
    {
        (_, SegmentData data) = BuildSampleSegment();
        var linked = new Dictionary<(string Workflow, string Field), Dictionary<string, string>>
        {
            [("students", "guardian")] = new(StringComparer.Ordinal)
            {
                ["s1"] = "mother",
                ["s2"] = "mother",
                ["s3"] = "father",
                ["s4"] = "other",
            },
        };

        // Test 2D grouping with cross-workflow dimension & multiple aggregations (count, sum, avg, min, max, p50, p90, first, last).
        QueryMetric[] metrics =
        [
            new QueryMetric(null, "count", "rows"),
            new QueryMetric("grade", "sum", "sum_g"),
            new QueryMetric("grade", "avg", "avg_g"),
            new QueryMetric("grade", "min", "min_g"),
            new QueryMetric("grade", "max", "max_g"),
            new QueryMetric("grade", "p50", "p50_g"),
            new QueryMetric("grade", "p90", "p90_g"),
            new QueryMetric("grade", "first", "first_g"),
            new QueryMetric("grade", "last", "last_g"),
        ];
        string[] metricCols = [.. metrics.Select(QueryValidator.AliasOf)];
        var acc = new PostgresFc2QueryEngine.QueryAccumulator(metrics.Length, needSketches: true, needFirstLast: true);

        PostgresFc2QueryEngine.ScanSegment(
            data, 1, "grades", "term-a", null, null, "hour",
            filters: [new QueryFilter("grade", "range", Min: 10, Max: 18)],
            groupBy: [new QueryGroupBy("school"), new QueryGroupBy("guardian", Workflow: "students")],
            metrics: metrics,
            primarySubjField: "student_id",
            linkedMaps: linked,
            acc: acc);

        Assert.Equal(4, acc.TotalRows);
        Dictionary<string, double?> overall = acc.BuildOverall(metricCols, metrics);
        Assert.Equal(4, overall["rows"]);
        Assert.Equal(55, overall["sum_g"]);
        Assert.Equal(10, overall["min_g"]);
        Assert.Equal(18, overall["max_g"]);
        Assert.Equal(10, overall["first_g"]);
        Assert.Equal(12, overall["last_g"]);
        Assert.NotNull(overall["p50_g"]);
        Assert.NotNull(overall["p90_g"]);

        QueryResultRow[] grouped = acc.BuildRows(2, metricCols, metrics);
        Assert.Equal(3, grouped.Length);
        QueryCohortResult cohort = PostgresFc2QueryEngine.BuildCohort(grouped, new QueryTop(2, "avg_g", Desc: true), groupCols: 2);
        Assert.Equal(2, cohort.Entities);

        // Test filter ops: neq, in, contains, isNull, notNull + @time bucketing + @source grouping.
        var filteredAcc = new PostgresFc2QueryEngine.QueryAccumulator(1, needSketches: false, needFirstLast: false);
        PostgresFc2QueryEngine.ScanSegment(
            data, 1, "grades", "term-a", null, null, "hour",
            filters:
            [
                new QueryFilter("school", "neq", Value: "ZZ"),
                new QueryFilter("school", "in", Values: ["GP", "MS"]),
                new QueryFilter("note", "notNull"),
                new QueryFilter("note", "contains", Value: "alpha"),
            ],
            groupBy: [new QueryGroupBy("@time", Bucket: "hour"), new QueryGroupBy("@source")],
            metrics: [new QueryMetric("grade", "sum", "sum_g")],
            primarySubjField: "student_id",
            linkedMaps: linked,
            acc: filteredAcc);

        Assert.Equal(2, filteredAcc.TotalRows);
        QueryResultRow[] timeRows = filteredAcc.BuildRows(2, ["sum_g"], [new QueryMetric("grade", "sum", "sum_g")]);
        Assert.Equal(2, timeRows.Length);
        Assert.Contains(timeRows, r => r.Keys[0] == "2026-05-01T09:00:00Z" && r.Keys[1] == "term-a" && r.Values["sum_g"] == 10);
        Assert.Contains(timeRows, r => r.Keys[0] == "2026-05-01T11:00:00Z" && r.Keys[1] == "term-a" && r.Values["sum_g"] == 12);

        var nullAcc = new PostgresFc2QueryEngine.QueryAccumulator(1, needSketches: false, needFirstLast: false);
        PostgresFc2QueryEngine.ScanSegment(
            data, 1, "grades", "term-a", null, null, "day",
            filters: [new QueryFilter("note", "isNull")],
            groupBy: [],
            metrics: [new QueryMetric(null, "count", "rows")],
            primarySubjField: "student_id",
            linkedMaps: linked,
            acc: nullAcc);
        Assert.Equal(1, nullAcc.TotalRows);
    }
}
