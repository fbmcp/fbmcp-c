# Retention and maintenance

The maintenance job runs at start and then every `Retention:IntervalHours` (24). Each pass refreshes the planner's statistics of the segment store (`ANALYZE`) and then applies retention.

## Periods

Every period is in days; 0 keeps forever.

| Setting | Default | Deletes |
|---|---|---|
| `Retention:RunEventsDays` | 90 | `run_events` received before the cutoff. Runs and their results stay. |
| `Retention:RunResultsDays` | 0 | Runs older than the cutoff that are not still claimed, with their events, summaries, rule summaries, ingest records, segments and rollups. Runs of `dedupe` workflows stay, unless dropped: an old run may hold the only stored copy of a row that later reads repeated. `ReportRowsDays` trims their rows by day. |
| `Retention:SummariesDays` | 0 | `run_summaries`, `run_categories`, `run_measures` and `run_rule_summaries` received before the cutoff. |
| `Retention:ReportRowsDays` | 0 | Segments whose event day ended before the cutoff, and rollup minutes before it, `rule_rollup_1m` included, with the `row_history` and `row_keys` of those days. Rows without a time keep theirs. |
| `Retention:UsageDays` | 365 | `usage_events` older than the cutoff. |
| `Retention:AuditDays` | 0 | `audit_entries` received before the cutoff. The chain state stays, so new entries still chain. |

Automatic reports have their own limit, a number of reports and not days: `AutoReports:Keep` ([automatic-reports.md](automatic-reports.md)).

## How it deletes

- Row deletes go in batches of 5,000, so no statement holds locks for long.
- Months that ended before the cutoff are dropped as whole partitions (`DROP TABLE row_segments_pyyyyMM`). In the month the cutoff falls in, the segments of the older days are deleted. The partition of rows without a time (`row_segments_p197001`) is never dropped. Afterwards the partition cache is cleared, so ingest re-creates a month if late rows arrive for it.
- Audit deletes set `fbmcpc.retention = 'on'` for their transaction only; the append-only trigger refuses every other delete.
- A run's segments have no foreign key to `runs`, so `RunResultsDays` deletes them in the same statement as the run.

## Partitions

Partitions are created by ingest when a month is first needed ([ingest.md](ingest.md)). The maintenance job does not create them.

## Lease expiry

A second job returns expired work leases every `Work:ExpiryCheckSeconds` (10). See [work-and-leases.md](work-and-leases.md).
