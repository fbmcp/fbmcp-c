# Database

PostgreSQL 17 or newer. Names are snake_case. Times are `timestamptz` in UTC. Status values are stored as text, so adding one needs no migration. EF Core maps the ordinary tables (`src/Fbmcp.Api.Data/FbmcpDbContext.cs`); the segment store and the triggers are raw SQL in the migrations.

Migrations: `Initial` (every table, the triggers, and the old `report_rows`), `Segments` (drops `report_rows`, creates the segment store, `src/Fbmcp.Api.Data/Migrations/20261202140320_Segments.cs:17`), `Categories` (adds `run_categories`, `src/Fbmcp.Api.Data/Migrations/20261203093630_Categories.cs:16`), `Rules` (adds `run_rule_summaries`, `rule_rollup_1m` and the `rule` column of the segment store, `src/Fbmcp.Api.Data/Migrations/20261205000950_Rules.cs:17`), `Snapshots` (adds `runs.snapshot` and `runs.snapshot_at`) and `Measures` (adds `run_measures`). They run with `Database:MigrateOnStartup: true` or a migration bundle ([deploy.md](deploy.md)). `/health/ready` answers 503 while one is missing.

## Tables

| Table | One row per | Notes |
|---|---|---|
| `workflows` | workflow id | `latest_revision` (0 before the first), `description` copied from the latest config. |
| `workflow_revisions` | stored config | PK (`workflow_id`, `revision`). `config` jsonb, the agent's `hash`, envelope `warnings`, `source` (`agent` or `portal`). Never changed. |
| `agents` | fbmcp-w instance | Created by an admin. Registration fills `session_id`, `host`, versions, `workflows`, `licenses` (jsonb), `last_seen_at`. `disabled` blocks every call. |
| `agent_credentials` | agent token | SHA-256 `token_hash` (unique), first 8 characters as `token_prefix`, `expires_at`, `revoked_at`, `last_used_at`. |
| `work_items` | requested run | Status `pending`, `claimed`, `finished`, `cancelled`, `abandoned`; offer, lease and attempt columns; `xmin` as the concurrency token. |
| `runs` | run id (ULID from the agent) | `origin` `work`, `cycle` or `local`; `row_count`; `status`; `result` jsonb (the agent's `run.result`). |
| `run_events` | event | PK (`run_id`, `seq`). Deleted after `Retention:RunEventsDays`. |
| `run_summaries` | run and group | PK (`run_id`, `group_key`), where `group_key` is the SHA-256 of the canonical JSON of `group_values`. |
| `run_categories` | run, category name, value and day | PK (`run_id`, `name`, `value`, `day`); `day` is `""` when unknown. `value` is varchar(512). See [features/categories.md](features/categories.md). |
| `run_measures` | run, day, dimension, value and measure | PK (`run_id`, `day`, `dimension`, `value`, `measure`); `day` and `dimension` are `""` when there is none, `measure` is `""` for the row count. `n`, `invalid`, `sum`, `min`, `max` and `sketch` (jsonb value sketch). See [features/measures.md](features/measures.md). |
| `run_rule_summaries` | run, rule, outcome, terminal and day | PK (`run_id`, `rule`, `outcome`, `terminal`, `day`). Instances, duration count, sum, min, max and `sketch` (jsonb duration histogram). See [features/rules.md](features/rules.md). |
| `ingest_requests` | stored ingest request | PK (`run_id`, `kind`, `request`); `kind` is `rows`, `segments`, `rule_segments`, `summaries`, `categories`, `measures` or `rules`. Makes retries harmless. |
| `audit_entries` | audit entry copy | PK (`agent_id`, `seq`). `raw` is text, never jsonb. Append-only. |
| `audit_chains` | agent | `verified_through_seq`, `last_hash`, and the `broken_*` columns. |
| `portal_actions` | change by a portal user | Who did what to which target. Append-only. |
| `usage_events` | usage event reported by the portal | Active seconds on a page (`kind` `view`) or a named action (`kind` `action`) of one user in one browser session. No URLs, field values or keystrokes. Deleted after `Retention:UsageDays`. See `docs/features/usage.md`. |
| `licenses` | product (`fbmcp-c`, `daph`) | The license an admin uploaded: `token`, `jti`, `customer`, `expires_at` (null: perpetual). See `docs/features/licensing.md`. |
| `dashboards` | dashboard of one user | Tiles (jsonb tile specs) of the user `owner_id`, private, shared read-only with everyone (`visibility`), or shared with named users (`dashboard_shares`, who may view or edit). See `docs/features/dashboards.md`. |
| `dashboard_shares` | (dashboard, user) | Who a dashboard is shared with by name, `access` `view` or `edit`. Deleted with the dashboard. |
| `saved_filters` | portal user (`owner_id`) | `filters` (jsonb): the user's saved filters in order, each a `name`, a time, workflows, a source and conditions; `version` for the ETag. See `docs/features/saved-filters.md`. |
| `workflow_groups` | portal user (`owner_id`) | `groups` (jsonb): the user's named workflow groups in order, each a `name` and 2-20 workflow ids; `version` for the ETag. See `docs/features/workflow-groups.md`. |
| `portal_users` | portal user | `name`, `last_seen_at`: users who have signed in, so a dashboard can be shared with them by name. |
| `license_state` | key (`clock`) | `high_water`: the latest time the server has seen, against a clock set back. |
| `sources` | (terminal, archive, inner archive, file) | `source_key` identity; text columns `COLLATE "C"`. |
| `row_segments` | segment of up to 1,000 rows | Partitioned by `event_day`. See below. |
| `row_rollup_1m` | run, workflow, source and minute | `n` rows. Append-only; readers add duplicates up. |
| `row_rollup_num_1m` | run, workflow, source, attribute and minute | count, min, max, sum, first and last value (with their time and row id). |
| `rule_rollup_1m` | run, workflow, rule, outcome, source and minute | Rule instances by the minute of their first step: `n`, `dur_n`, `dur_sum`, `dur_min`, `dur_max`, `sketch` (jsonb). Append-only. |

## The segment store

Created by `src/Fbmcp.Api.Data/Migrations/SegmentsSql.cs:13`.

- `row_segments` has PK (`seg_id`, `event_day`) and is `PARTITION BY RANGE (event_day)`, one partition per day (`row_segments_pyyyyMMdd`). Rows without a time live in `row_segments_p19700101`.
- Ingest creates missing partitions a month at a time ([features/ingest.md](features/ingest.md)). Retention drops whole days ([features/retention.md](features/retention.md)).
- Indexes: `run_id`; (`workflow`, `ts_max`); (`source_key`, `ts_max`); `ts_max`; GIN on `tags`.
- `data` (the compressed columns) is `STORAGE EXTERNAL`: PostgreSQL stores it out of line without compressing it again.
- No column references `runs`. Ingest checks run ownership once per request, and retention deletes a run's segments itself.
- `row_segments`, `row_rollup_1m` and `row_rollup_num_1m` have `rule`: '' for match rows, the rule's name for rule rows. Every row query names the rule it reads (default ''), so the two never mix. A partial index (`workflow`, `rule`, `ts_max`) `WHERE rule <> ''` finds rule segments.

## Append-only tables

`audit_entries` and `portal_actions` have a trigger that refuses `UPDATE` always and `DELETE` unless the session set `fbmcpc.retention = 'on'` (`src/Fbmcp.Api.Data/Migrations/InitialSql.cs:47`). Only the retention job sets it. So a bug in the code cannot change the audit copy.

## Relations

```
workflows  1──* workflow_revisions
workflows  1──* work_items *──0..1 agents   (target, claimed_by)
agents     1──* agent_credentials
agents     1──1 audit_chains,  1──* audit_entries,  1──* runs
work_items 0..1──* runs          (cycle and local runs have no work item)
runs       1──* run_events, run_summaries, run_categories, run_measures, run_rule_summaries, ingest_requests   (on delete cascade)
runs       1──* row_segments, row_rollup_*, rule_rollup_1m   (by run_id, no foreign key)
sources    1──* row_segments, row_rollup_*, rule_rollup_1m   (by source_key)
```
