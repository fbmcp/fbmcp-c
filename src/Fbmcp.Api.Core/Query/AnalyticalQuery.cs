// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Api.Core.Query;

internal interface IAnalyticalQueryEngine
{
    Task<QueryResponse> ExecuteAsync(QueryRequest request, CancellationToken ct);
}

internal sealed record QueryRequest(
    string Workflow,
    IReadOnlyList<string>? Workflows = null,
    QueryTime? Time = null,
    IReadOnlyList<QueryFilter>? Filters = null,
    IReadOnlyList<QueryGroupBy>? GroupBy = null,
    IReadOnlyList<QueryMetric>? Metrics = null,
    string? SortBy = null,
    bool Desc = true,
    int Page = 1,
    int PageSize = 50,
    QueryTop? Top = null);

internal sealed record QueryTime(DateTimeOffset? From = null, DateTimeOffset? To = null, string? Bucket = null);

internal sealed record QueryFilter(
    string Field,
    string Op,
    string? Value = null,
    IReadOnlyList<string>? Values = null,
    double? Min = null,
    double? Max = null,
    string? Workflow = null);

internal sealed record QueryGroupBy(string Field, string? Workflow = null, string? Bucket = null);

internal sealed record QueryMetric(string? Field, string Agg, string? Alias = null, string? Denominator = null);

internal sealed record QueryTop(int Limit, string Metric, bool Desc = true);

internal sealed record QueryResponse(
    IReadOnlyList<string> GroupColumns,
    IReadOnlyList<string> MetricColumns,
    IReadOnlyList<QueryResultRow> Rows,
    IReadOnlyDictionary<string, double?> Overall,
    long TotalRows,
    int TotalGroups,
    int Page,
    int PageSize,
    string Engine,
    long ElapsedMs,
    QueryCohortResult? Cohort = null);

internal sealed record QueryResultRow(
    IReadOnlyList<string?> Keys,
    IReadOnlyDictionary<string, double?> Values,
    long Count);

internal sealed record QueryCohortResult(long Entities, IReadOnlyList<QueryCohortGroup> Groups);

internal sealed record QueryCohortGroup(string? Value, long Count);

internal sealed class QueryRefusedException(Dictionary<string, string[]> errors)
    : Exception("The query was refused")
{
    public Dictionary<string, string[]> Errors { get; } = errors;
}
