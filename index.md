# `fbmcp-c` Documentation Index

Complete map of every document in this repository.

## Root Documents

- [README.md](./README.md) — Starter overview of `fbmcp-c`, prerequisites, and build/test/run commands.
- [AGENTS.md](./AGENTS.md) — Mandatory rules for agents modifying or documenting this repository, plus layout and verification commands.

## Architecture

- [docs/architecture.md](./docs/architecture.md) — Internal architecture covering project boundaries, HTTP middleware pipeline, PostgreSQL 17 schema and partitioning, ingest writer pool, background jobs, and runtime integrity.
- [docs/system-architecture.md](./docs/system-architecture.md) — How `fbmcp-c` integrates with `fbmcp-w`, PostgreSQL 17, `fbmcp-a`, `daph`, `fbmcp-query`, `fbmcp-admin`, `fbmcp-assist`, `fbmcp-ml`, `fbmcp-crud-monitoring`, and headless mode.

## Features

- [docs/features/agent-api.md](./docs/features/agent-api.md) — HTTP contract for `fbmcp-w` agents covering registration, config reads, work long-polling, leases, run events, audit batches, and source cursors.
- [docs/features/ingest.md](./docs/features/ingest.md) — Binary FBS1/FC2 segment and JSON ingest endpoints, writer pool concurrency, idempotency, and portal file upload ingestion via embedded `fbmcp-w`.
- [docs/features/database-accounts.md](./docs/features/database-accounts.md) — The two PostgreSQL accounts, the setup step (`migrate`), and the row rules that keep each user's rows apart.
- [docs/features/auth-and-rbac.md](./docs/features/auth-and-rbac.md) — User authentication via `fbmcp-a`, permissions, which services may call which paths, agent token authentication, rate limiting, and security event logging.
- [docs/features/separate-users.md](./docs/features/separate-users.md) — `Access:SeparateUsers` and `Monitoring:Enabled`: whose data each call answers with, owner-only dashboards and reports, and what customers do not see.
- [docs/features/licensing-and-integrity.md](./docs/features/licensing-and-integrity.md) — Offline Ed25519 license verification, headless monitoring mode, entitlement flags, compile-time key masking, runtime seal checks, and release hardening.
- [docs/features/workflows-and-configs.md](./docs/features/workflows-and-configs.md) — Versioned workflow configurations, revision diffs, optimistic concurrency, per-workflow thresholds, source cursors, and per-user workflow groups.
- [docs/features/work-and-runs.md](./docs/features/work-and-runs.md) — Work queue dispatch, lease expiry and retries, run records, sequenced run events, and Server-Sent Events (SSE) live streams.
- [docs/features/row-queries-and-analytics.md](./docs/features/row-queries-and-analytics.md) — Segment-pruned row search, minute rollups, Drain log-pattern clustering, structured FC2 analytical queries, summaries, categories, measures, and overview queries.
- [docs/features/rules.md](./docs/features/rules.md) — Rule evaluation summaries, histograms, duration sketches, condition results, and non-persistent rule preview.
- [docs/features/datasets-and-dedupe.md](./docs/features/datasets-and-dedupe.md) — Deduplicated workflow processing (`DedupeJob`, `row_keys`, `row_history`), historical as-of totals, and dataset metadata.
- [docs/features/dashboards-and-filters.md](./docs/features/dashboards-and-filters.md) — User dashboards with folders and sharing, tile validation for `daph` and `fbmcp-assist`, and per-user saved filters.
- [docs/features/reports.md](./docs/features/reports.md) — On-demand analytical reports, user report documents with export and channel delivery, and scheduled automatic reports with `fbmcp-assist` AI summaries.
- [docs/features/alerts-and-monitoring.md](./docs/features/alerts-and-monitoring.md) — Server-side alert evaluator and state machine, silences, encrypted multi-channel notifications, `fbmcp-crud-monitoring` auto-incidents, change events, canonical monitoring status, and Prometheus metrics.
- [docs/features/traces-and-topology.md](./docs/features/traces-and-topology.md) — Native and OTLP trace span ingestion, RED metrics, trace waterfalls with critical paths, service topology graphs, and causal root-cause analysis.
- [docs/features/ml.md](./docs/features/ml.md) — Authenticated proxy endpoints to the internal `fbmcp-ml` classical machine-learning engine.
- [docs/features/homes.md](./docs/features/homes.md) — Real-estate cross-agency listing deduplication (`HomesJob`), embedded city place lists, area pricing, asking-price comparisons, and operator pair review.
- [docs/features/sandbox.md](./docs/features/sandbox.md) — Isolated child-process `fbmcp sandbox` execution with upload, timeout, memory, disk, and rate guardrails.
- [docs/features/audit-and-usage.md](./docs/features/audit-and-usage.md) — Hash-chained agent audit trail storage, append-only PostgreSQL triggers, portal activity log, and portal usage analytics.
- [docs/features/assistant.md](./docs/features/assistant.md) — Per-vertical AI assistant prompt storage and user feedback collection.
- [docs/features/hygiene-and-retention.md](./docs/features/hygiene-and-retention.md) — Portal-wide detection thresholds, global and per-workflow retention policies, and monthly partition maintenance.
- [docs/features/own-data-and-deletion.md](./docs/features/own-data-and-deletion.md) — What `fbmcp-c` gives a user as a copy of their data, and what it removes when an account is deleted.

## Machine-Readable API Contracts (`docs/api/`)

- `docs/api/agent-contract.yaml` — Agent contract verified by `Fbmcp.Api.ContractTests`.
- `docs/api/agent.openapi.json` — OpenAPI snapshot for `/openapi/agent.json`.
- `docs/api/ingest.openapi.json` — OpenAPI snapshot for `/openapi/ingest.json`.
- `docs/api/operator.openapi.json` — OpenAPI snapshot for `/openapi/operator.json`.
