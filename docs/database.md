# Database

PostgreSQL 17 or newer. Names are snake_case. Times are `timestamptz` in UTC. Status values are stored as text.

## Tables

| Table | One row per | Notes |
|---|---|---|
| `workflows` | workflow id | `latest_revision`, `description`. |
| `workflow_revisions` | stored config | PK (`workflow_id`, `revision`). `config` jsonb, `hash`, envelope `warnings`, `source`. Never changed. |
| `agents` | fbmcp-w instance | Registration fills `session_id`, `host`, versions, `workflows`, `licenses`, `last_seen_at`. `disabled` blocks every call. |
| `agent_credentials` | agent token | SHA-256 `token_hash`, first 8 characters as `token_prefix`, `expires_at`, `revoked_at`, `last_used_at`. |
| `work_items` | requested run | Status `pending`, `claimed`, `finished`, `cancelled`, `abandoned`; offer, lease and attempt columns. |
| `runs` | run id (ULID from the agent) | `origin` `work`, `cycle` or `local`; `row_count`; `status`; `result` jsonb. |
| `run_events` | event | PK (`run_id`, `seq`). Deleted after `Retention:RunEventsDays`. |
| `run_summaries` | run and group | PK (`run_id`, `group_key`), where `group_key` is the SHA-256 of the canonical JSON of `group_values`. |
| `run_categories` | run, category name, value and day | PK (`run_id`, `name`, `value`, `day`); `day` is `""` when unknown. |
| `run_measures` | run, day, dimension, value and measure | `day` and `dimension` are `""` when there is none; `measure` is `""` for the row count. |
| `run_rule_summaries` | run, rule, outcome, terminal and day | Instances, duration statistics and a duration `sketch`. |
| `ingest_requests` | stored ingest request | PK (`run_id`, `kind`, `request`). Makes retries harmless. |
| `audit_entries` | audit entry copy | PK (`agent_id`, `seq`). `raw` is text. Append-only. |
| `audit_chains` | agent | `verified_through_seq`, `last_hash`, and the broken-chain columns. |
| `portal_actions` | change by a portal user | Who did what to which target. Append-only. |
| `usage_events` | usage event | Active seconds on a page or a named action. Deleted after `Retention:UsageDays`. |
| `licenses` | product (`fbmcp-c`, `daph`) | The license an admin uploaded. |
| `dashboards` | dashboard of one user | Tiles, visibility, folder, filters and a version. |
| `dashboard_shares` | (dashboard, user) | `access` `view` or `edit`. |
| `saved_filters` | portal user | The user's saved filters as jsonb and a version. |
| `workflow_groups` | portal user | The user's named workflow groups as jsonb and a version. |
| `assistant_prompts` | vertical (`preset`) | The installation's notes and starter questions for the assistant, and a version. |
| `assistant_feedback` | rating of an answer | Up or down, question, answer, vertical, model, comment. The newest 5,000 are kept. |
| `report_documents` | report of one user | Title, period, blocks as jsonb, `draft` or `final`, visibility and a version. An automatic report also has its cadence, workspace, workflows, when it was made, and the state of its AI summary. Unique per (`preset`, `workspace`, `cadence`, `from`). |
| `report_schedules` | (`preset`, `workspace`, `cadence`) | Whether an automatic report is made, with AI or not, and the last period made. No row: the defaults ([automatic-reports.md](features/automatic-reports.md)). |
| `home_listings` | advert (workflow and listing id) | `number`, the days it was first and last online, its latest `facts` as jsonb, and the `home` it shares with others ([homes.md](features/homes.md)). |
| `home_pairs` | two adverts (`a` < `b`) | The matching's score, when it first called them the same (`joined_at`), a person's `answer`, and whether the link was `refused`. |
| `home_markets` | currency | The last read of each agency, the learned `model`, and the state of the last matching. |
| `source_cursors` | workflow that reads a source | The cursor token, its fingerprint, the run and agent that stored it, and the read lease (`lease_agent_id`, `lease_run_id`, `lease_until`) ([sources.md](features/sources.md)). |
| `license_state` | key (`clock`) | The latest time the server has seen. |
| `sources` | (terminal, archive, inner archive, file) | `source_key` identity; text columns `COLLATE "C"`. |
| `row_segments` | segment of up to 1,000 rows | Partitioned by `event_day`. |
| `row_rollup_1m` | run, workflow, source and minute | `n` rows. Append-only. |
| `row_rollup_num_1m` | run, workflow, source, attribute and minute | count, min, max, sum, first and last value. |
| `rule_rollup_1m` | run, workflow, rule, outcome, source and minute | Rule instances and their duration statistics. Append-only. |

## The segment store

- `row_segments` has PK (`seg_id`, `event_day`) and is `PARTITION BY RANGE (event_day)`, one partition per month (`row_segments_pyyyyMM`). Each segment still holds one day. Rows without a time have the day 1970-01-01, in `row_segments_p197001`.
- Ingest creates missing partitions ([features/ingest.md](features/ingest.md)). Retention drops whole months and deletes the old days of the month it cuts ([features/retention.md](features/retention.md)).
- The migration `MonthPartitions` moves the day tables of older databases into month tables. Each month is one transaction that compares the counts before it drops the day tables, so a stopped conversion loses nothing and goes on at the next start. It needs free disk space for the largest month.
- Indexes: `run_id`; (`workflow`, `ts_max`); (`workflow`, `event_day`); (`source_key`, `ts_max`); `ts_max`; GIN on `tags`.
- `data` (the compressed columns) is `STORAGE EXTERNAL`.
- No column references `runs`. Ingest checks run ownership once per request; retention deletes a run's segments itself.
- `row_segments`, `row_rollup_1m` and `row_rollup_num_1m` have `rule`: `''` for match rows, the rule's name for rule rows. Row queries name the rule they read, so the two never mix.

## Append-only tables

`audit_entries` and `portal_actions` refuse `UPDATE` always and `DELETE` unless the session set `fbmcpc.retention = 'on'`. Only the retention job sets it.

## Relations

```
workflows  1──* workflow_revisions
workflows  1──* work_items *──0..1 agents
agents     1──* agent_credentials
agents     1──1 audit_chains,  1──* audit_entries,  1──* runs
work_items 0..1──* runs
runs       1──* run_events, run_summaries, run_categories, run_measures, run_rule_summaries, ingest_requests
runs       1──* row_segments, row_rollup_*, rule_rollup_1m   (by run_id)
sources    1──* row_segments, row_rollup_*, rule_rollup_1m   (by source_key)
```
