// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using System.Text.Json.Nodes;
using Fbmcp.Api.Core.Configs;
using Fbmcp.Api.Core.Search;

namespace Fbmcp.Api.Core.Query;

internal sealed class QueryValidator
{
    public static readonly IReadOnlySet<string> ValidOps = new HashSet<string>(StringComparer.Ordinal)
    {
        "eq", "neq", "in", "range", "contains", "isNull", "notNull",
    };

    public static readonly IReadOnlySet<string> ValidAggs = new HashSet<string>(StringComparer.Ordinal)
    {
        "count", "sum", "avg", "min", "max", "p10", "p25", "p50", "p75", "p90", "p95", "first", "last", "ratio",
    };

    public static readonly IReadOnlySet<string> ValidBuckets = new HashSet<string>(StringComparer.Ordinal)
    {
        "auto", "minute", "hour", "day", "week", "month",
    };

    public static void ValidateShape(QueryRequest r)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(r.Workflow) || !Ids.IsWorkflowId(r.Workflow))
            errors["workflow"] = ["must be a valid workflow id"];

        if (r.Workflows is { Count: > 20 })
            errors["workflows"] = ["at most 20 workflows"];
        else if (r.Workflows is { Count: > 0 })
        {
            foreach (string w in r.Workflows)
            {
                if (!Ids.IsWorkflowId(w)) { errors["workflows"] = [$"invalid workflow id '{w}'"]; break; }
            }
        }

        if (r.Time is { From: { } f, To: { } t } && f >= t)
            errors["time"] = ["from must be before to"];
        if (r.Time?.Bucket is { Length: > 0 } tb && !ValidBuckets.Contains(tb))
            errors["time.bucket"] = ["must be auto, minute, hour, day, week or month"];

        if (r.Filters is { Count: > 16 })
            errors["filters"] = ["at most 16 filters"];
        else if (r.Filters is { Count: > 0 })
        {
            for (int i = 0; i < r.Filters.Count; i++)
            {
                QueryFilter flt = r.Filters[i];
                string path = $"filters[{i}]";
                if (!ValidField(flt.Field))
                    errors[$"{path}.field"] = ["invalid field name"];
                if (!ValidOps.Contains(flt.Op))
                    errors[$"{path}.op"] = [$"unsupported op '{flt.Op}'"];
                else
                {
                    switch (flt.Op)
                    {
                        case "eq" or "neq" or "contains" when flt.Value is null:
                            errors[$"{path}.value"] = [$"'{flt.Op}' requires value"];
                            break;
                        case "in" when flt.Values is null || flt.Values.Count == 0 || flt.Values.Count > 256:
                            errors[$"{path}.values"] = ["'in' requires 1-256 values"];
                            break;
                        case "range":
                            if (flt.Min is null && flt.Max is null)
                                errors[path] = ["'range' requires min, max or both"];
                            else if (flt.Min is { } lo && flt.Max is { } hi && lo > hi)
                                errors[path] = ["min must not exceed max"];
                            break;
                    }
                }
                if (flt.Workflow is { Length: > 0 } fw && !Ids.IsWorkflowId(fw))
                    errors[$"{path}.workflow"] = ["must be a valid workflow id"];
            }
        }

        if (r.GroupBy is { Count: > 2 })
            errors["groupBy"] = ["at most 2 groupBy dimensions"];
        else if (r.GroupBy is { Count: > 0 })
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < r.GroupBy.Count; i++)
            {
                QueryGroupBy g = r.GroupBy[i];
                string path = $"groupBy[{i}]";
                if (!ValidField(g.Field))
                    errors[$"{path}.field"] = ["invalid field name"];
                if (g.Bucket is { Length: > 0 } gb)
                {
                    if (g.Field != "@time") errors[$"{path}.bucket"] = ["bucket is valid only with field '@time'"];
                    else if (!ValidBuckets.Contains(gb)) errors[$"{path}.bucket"] = ["must be auto, minute, hour, day, week or month"];
                }
                if (g.Workflow is { Length: > 0 } gw && !Ids.IsWorkflowId(gw))
                    errors[$"{path}.workflow"] = ["must be a valid workflow id"];
                string key = $"{g.Workflow ?? r.Workflow}:{g.Field}:{g.Bucket}";
                if (!seen.Add(key)) errors[path] = ["duplicate groupBy dimension"];
            }
        }

        if (r.Metrics is { Count: > 24 })
            errors["metrics"] = ["at most 24 metrics"];
        else if (r.Metrics is { Count: > 0 })
        {
            var aliases = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < r.Metrics.Count; i++)
            {
                QueryMetric m = r.Metrics[i];
                string path = $"metrics[{i}]";
                if (!ValidAggs.Contains(m.Agg))
                    errors[$"{path}.agg"] = [$"unsupported agg '{m.Agg}'"];
                if (m.Agg != "count" && (string.IsNullOrEmpty(m.Field) || !RowSeriesService.AttrName().IsMatch(m.Field)))
                    errors[$"{path}.field"] = [$"agg '{m.Agg}' requires an attribute field"];
                else if (m.Field is { Length: > 0 } mf && !RowSeriesService.AttrName().IsMatch(mf))
                    errors[$"{path}.field"] = ["invalid field name"];
                if (m.Agg == "ratio")
                {
                    if (string.IsNullOrEmpty(m.Denominator) || !RowSeriesService.AttrName().IsMatch(m.Denominator))
                        errors[$"{path}.denominator"] = ["agg 'ratio' requires a valid denominator attribute field"];
                }
                else if (m.Denominator is not null)
                {
                    errors[$"{path}.denominator"] = ["denominator is valid only with agg 'ratio'"];
                }
                string alias = AliasOf(m);
                if (!aliases.Add(alias))
                    errors[$"{path}.alias"] = [$"duplicate metric alias '{alias}'"];
            }
        }

        if (r.Page < 1) errors["page"] = ["must be >= 1"];
        if (r.PageSize is < 1 or > 500) errors["pageSize"] = ["must be 1-500"];
        if (r.Top is { Limit: < 1 or > 200 }) errors["top.limit"] = ["must be 1-200"];
        if (r.Top is not null && (r.GroupBy is null || r.GroupBy.Count == 0))
            errors["top"] = ["requires groupBy"];

        if (errors.Count > 0) throw new QueryRefusedException(errors);
    }

    public static void ValidatePrivacy(
        QueryRequest r,
        IReadOnlyDictionary<string, HashSet<string>> personalByWorkflow,
        IReadOnlyDictionary<string, JsonObject?> datasetsByWorkflow)
    {
        var errors = new Dictionary<string, string[]>();

        bool IsPersonal(string wf, string? field) =>
            !string.IsNullOrEmpty(field) && personalByWorkflow.TryGetValue(wf, out var set) && set.Contains(field);

        string[] workflows = AllWorkflows(r);
        if (r.Filters is not null)
        {
            for (int i = 0; i < r.Filters.Count; i++)
            {
                QueryFilter f = r.Filters[i];
                if (f.Workflow is { Length: > 0 } fw)
                {
                    if (IsPersonal(fw, f.Field)) errors[$"filters[{i}].field"] = [$"'{f.Field}' is personal"];
                }
                else if (workflows.Any(w => IsPersonal(w, f.Field)))
                {
                    errors[$"filters[{i}].field"] = [$"'{f.Field}' is personal"];
                }
            }
        }
        if (r.GroupBy is not null)
        {
            for (int i = 0; i < r.GroupBy.Count; i++)
            {
                QueryGroupBy g = r.GroupBy[i];
                if (g.Workflow is { Length: > 0 } gw)
                {
                    if (IsPersonal(gw, g.Field)) errors[$"groupBy[{i}].field"] = [$"'{g.Field}' is personal"];
                }
                else if (workflows.Any(w => IsPersonal(w, g.Field)))
                {
                    errors[$"groupBy[{i}].field"] = [$"'{g.Field}' is personal"];
                }
            }
        }
        if (r.Metrics is not null)
        {
            for (int i = 0; i < r.Metrics.Count; i++)
            {
                QueryMetric m = r.Metrics[i];
                if (workflows.Any(w => IsPersonal(w, m.Field)))
                {
                    errors[$"metrics[{i}].field"] = [$"'{m.Field}' is personal"];
                }
                if (workflows.Any(w => IsPersonal(w, m.Denominator)))
                {
                    errors[$"metrics[{i}].denominator"] = [$"'{m.Denominator}' is personal"];
                }
            }
        }

        // Verify cross-workflow subject linkage when any filter or groupBy targets another workflow.
        var crossWorkflows = new HashSet<string>(StringComparer.Ordinal);
        if (r.Filters is not null)
            foreach (QueryFilter f in r.Filters)
                if (f.Workflow is { Length: > 0 } fw && fw != r.Workflow) crossWorkflows.Add(fw);
        if (r.GroupBy is not null)
            foreach (QueryGroupBy g in r.GroupBy)
                if (g.Workflow is { Length: > 0 } gw && gw != r.Workflow) crossWorkflows.Add(gw);

        if (crossWorkflows.Count > 0)
        {
            string? primarySubj = SubjectField(datasetsByWorkflow.GetValueOrDefault(r.Workflow));
            if (string.IsNullOrEmpty(primarySubj) || IsPersonal(r.Workflow, primarySubj))
            {
                errors["workflow"] = [$"workflow '{r.Workflow}' has no non-personal dataset.subject.field for cross-workflow queries"];
            }
            else
            {
                foreach (string cw in crossWorkflows)
                {
                    string? sub = SubjectField(datasetsByWorkflow.GetValueOrDefault(cw));
                    if (sub != primarySubj || IsPersonal(cw, sub))
                        errors["workflow"] = [$"workflow '{cw}' must share subject field '{primarySubj}' with '{r.Workflow}'"];
                }
            }
        }

        if (errors.Count > 0) throw new QueryRefusedException(errors);
    }

    public static string AliasOf(QueryMetric m) =>
        !string.IsNullOrWhiteSpace(m.Alias) ? m.Alias.Trim()
        : string.IsNullOrEmpty(m.Field) ? m.Agg
        : $"{m.Field}_{m.Agg}";

    public static string[] AllWorkflows(QueryRequest r)
    {
        var set = new HashSet<string>(StringComparer.Ordinal) { r.Workflow };
        if (r.Workflows is not null) foreach (string w in r.Workflows) set.Add(w);
        if (r.Filters is not null) foreach (QueryFilter f in r.Filters) if (f.Workflow is { Length: > 0 } fw) set.Add(fw);
        if (r.GroupBy is not null) foreach (QueryGroupBy g in r.GroupBy) if (g.Workflow is { Length: > 0 } gw) set.Add(gw);
        return [.. set];
    }

    public static string? SubjectField(JsonObject? dataset) =>
        dataset?["subject"]?["field"] is JsonValue v && v.TryGetValue(out string? s) && s.Length > 0 ? s : null;

    private static bool ValidField(string field) =>
        field is "@source" or "@time" || RowSeriesService.AttrName().IsMatch(field);
}
