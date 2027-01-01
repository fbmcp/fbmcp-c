# Distributed Tracing, Service Topology, and Causal RCA

`fbmcp-c` ingests distributed trace spans (native JSON and OTLP JSON), computes per-service RED metrics and trace waterfalls with critical paths, maintains a service dependency topology graph, and performs graph-based causal root-cause analysis (RCA).

## Distributed Tracing

Implemented in `src/Fbmcp.Api.Core/Traces/` (`TraceService`, `OtlpTraceParser`) and `src/Fbmcp.Api/Operator/TraceAndTopologyEndpoints.cs`:

- Spans are stored in `trace_spans` (`span_id` primary key, `trace_id`, `parent_span_id`, `workspace`, `service`, `operation`, `kind`, `status`, `status_message`, `started_at`, `duration_ms`, `entity`, `attributes` jsonb). Duplicate `span_id` values are ignored idempotently.
- **Auto-discovered edges**: during span ingestion, parent/child spans crossing distinct services automatically create or update `calls` edges in `topology_edges` with call count, error count, and exponentially smoothed P95 latency (`0.7 * prev + 0.3 * maxMs`).
- **RED metrics**: `GET /api/v1/traces/services` computes Request count, Error count/rate, and Duration percentiles (P50, P95, P99) plus top operations per service.
- **Waterfall and critical path**: `GET /api/v1/traces/{traceId}` returns ordered spans and `criticalPathSpanIds` identifying the spans driving end-to-end latency.

## Service Topology and Causal RCA

Implemented in `src/Fbmcp.Api.Core/Topology/TopologyAndRcaService.cs` (`TopologyService`, `CausalRcaEngine`):

- Edges are stored in `topology_edges` (`workspace`, `source_node`, `source_kind`, `target_node`, `target_kind`, `relation`, `origin`, unique index on `(workspace, source_node, target_node, relation)`).
- `GET /api/v1/topology` returns the workspace graph combining `topology_edges`, firing alerts, and RED error/latency metrics per node.
- `CausalRcaEngine.Analyze` (`GET /api/v1/topology/rca`) walks upstream dependencies of unhealthy nodes (optionally scoped to a `focusNode`):
  - Unhealthy nodes with no unhealthy direct dependencies are ranked as root-cause suspects; unhealthy dependents are classified as symptoms.
  - Suspect confidence (`0.10..0.99`) combines firing alert count, RED error rate, correlation with recent `change_events`, and downstream blast radius.

## Endpoints

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `POST` | `/api/v1/traces/spans` | `operations.manage` | Ingests a batch of native `IngestSpanInput` spans for a workspace. |
| `POST` | `/api/v1/traces/otlp` | `operations.manage` | Ingests OpenTelemetry OTLP/HTTP JSON trace payloads (`OtlpTraceParser`). |
| `GET` | `/api/v1/traces/services` | `operations.read` | Returns per-service RED metrics (request count, error rate, P50/P95/P99 latency, top operations). |
| `GET` | `/api/v1/traces` | `operations.read` | Lists trace summaries filtered by workspace, service, error state, or time window. |
| `GET` | `/api/v1/traces/{traceId}` | `operations.read` | Returns trace waterfall spans and `criticalPathSpanIds`. |
| `GET` | `/api/v1/topology` | `operations.read` | Returns the service/entity topology graph with node health and edge stats. |
| `POST` | `/api/v1/topology/edges` | `operations.manage` | Manually creates or updates a topology edge. |
| `DELETE` | `/api/v1/topology/edges/{id}` | `operations.manage` | Deletes a topology edge. |
| `GET` | `/api/v1/topology/rca` | `operations.read` | Runs causal root-cause analysis over topology, firing alerts, RED metrics, and recent change events. |
