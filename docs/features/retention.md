# Retention and maintenance

`MaintenanceJob` runs at start and then every `Retention:IntervalHours` (24) (`src/Fbmcp.Api/Jobs/Jobs.cs:45`). Each pass refreshes the planner's statistics of the segment store (`ANALYZE`) and then applies retention. Code: `src/Fbmcp.Api.Core/Maintenance/`.

## Periods

Every period is in days; 0 keeps forever (`src/Fbmcp.Api.Core/Maintenance/RetentionService.cs:17`).

| Setting | Default | Deletes |
|---|---|---|
| `Retention:RunEventsDays` | 90 | `run_events` received before the cutoff. Runs and their results stay. |
| `Retention:RunResultsDays` | 0 | Runs older than the cutoff (by finish, last event or creation) that are not still claimed, with their events, summaries, rule summaries, ingest records, segments and rollups (rule rollups too). |
| `Retention:SummariesDays` | 0 | `run_summaries`, `run_categories`, `run_measures` and `run_rule_summaries` received before the cutoff, and `snapshot_digests` of exports that committed before it. |
| `Retention:SnapshotStaleHours` | 24 | Runs of snapshot workflows that never committed or aborted, started before the cutoff, while the workflow has a committed snapshot: their data is deleted and they are marked `aborted` ([datasets.md](datasets.md#snapshots)). |
| `Retention:ReportRowsDays` | 0 | Whole day partitions of `row_segments` whose event day ended before the cutoff, and rollup minutes before it, `rule_rollup_1m` included. |
| `Retention:UsageDays` | 365 | `usage_events` older than the cutoff ([usage.md](usage.md)). |
| `Retention:AuditDays` | 0 | `audit_entries` received before the cutoff. The chain state stays, so new entries still chain. |

## How it deletes

- Row deletes go in batches of 5,000 (`DELETE ... WHERE ctid IN (SELECT ctid ... LIMIT 5000)`), so no statement holds locks for long.
- Segments are dropped as whole partitions (`DROP TABLE row_segments_pyyyyMMdd`), not row by row (`PartitionService.cs:28`). The partition of rows without a time (`row_segments_p19700101`) is never dropped. Afterwards the partition cache is cleared, so ingest re-creates a day if late rows arrive for it.
- Audit deletes set `fbmcpc.retention = 'on'` for their transaction only; the append-only trigger refuses every other delete.
- A run's segments have no foreign key to `runs`, so `RunResultsDays` deletes them in the same statement as the run.

## Partitions

Partitions are created by ingest when a day is first needed, a month at a time ([ingest.md](ingest.md)). The maintenance job does not create them.

## Lease expiry

A second job, `LeaseExpiryJob`, returns expired work leases every `Work:ExpiryCheckSeconds` (10). See [work-and-leases.md](work-and-leases.md).
