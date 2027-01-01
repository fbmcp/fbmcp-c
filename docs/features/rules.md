# Rules Analytics and Preview

`fbmcp-c` stores rule evaluation outputs emitted by `fbmcp-w` / `fbmdr` and provides aggregation, duration distribution, case inspection, and preview endpoints (`src/Fbmcp.Api.Core/Rules/`, `src/Fbmcp.Api/Operator/DataEndpoints.cs`).

## Storage

- `run_rule_summaries`: stores per-run, per-rule, per-outcome, per-terminal, per-UTC-day instance counts and duration sketches (`sketch` jsonb, `RuleSketch`).
- `row_segments` (with non-empty `rule` column): stores individual rule instance rows and per-minute `rule_rollup_1m` rollups (`RuleStats`).

## Services

- `RuleQueries`: lists rules, aggregates outcome totals, computes time-bucketed rule histograms, and aggregates duration percentiles from stored sketches.
- `RuleResults` & `RuleResultMath`: computes pass/fail/problem rates and condition summaries.
- `ConditionCases` & `ConditionMemo`: evaluates and caches condition-based rule cases on stored segments.
- `RuleDisplay`: formats rule names and metadata from workflow configs.

## Endpoints

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/rules` | `data.read` | Lists configured and observed rules across workflows. |
| `GET` | `/api/v1/rules/totals` | `data.read` | Returns aggregated instance counts by rule and outcome. |
| `GET` | `/api/v1/rules/histogram` | `data.read` | Returns time-bucketed rule instance counts from `rule_rollup_1m` / summaries. |
| `GET` | `/api/v1/rules/durations` | `data.read` | Returns duration percentiles and histograms from rule duration sketches. |
| `GET` | `/api/v1/rules/results` | `data.read` | Returns evaluated rule results and condition breakdowns. |
| `POST` | `/api/v1/rules/preview` | `workflows.manage` | Previews a candidate rule definition against stored segments without persisting it. |
