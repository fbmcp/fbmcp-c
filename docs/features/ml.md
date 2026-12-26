# Classical ML Proxy (`fbmcp-ml`)

`fbmcp-c` acts as the authenticated gateway to the optional `fbmcp-ml` classical machine-learning service (`src/Fbmcp.Api.Core/Ml/MlClient.cs`, `src/Fbmcp.Api/Operator/MlEndpoints.cs`).

## Architecture and Security Boundary

- `fbmcp-ml` runs only on the internal `app` Docker network and is never exposed directly to browsers or external clients.
- `MlClient` sends HTTP requests to `Ml:BaseUrl` (e.g., `http://fbmcp-ml:5250`) with `Authorization: Bearer <Ml:Secret>` when configured and timeout `Ml:TimeoutSeconds` (default `60s`; health check uses `5s`).
- When `Ml:BaseUrl` is empty, `GET /api/v1/ml/status` returns `{ "configured": false, "reachable": false, "version": null }` and action endpoints return `503 Service Unavailable`.
- Network errors map to `502 Bad Gateway` and timeouts to `504 Gateway Timeout`.

## Endpoints

| Method | Path | Policy | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/ml/status` | `Viewer` | Checks `fbmcp-ml` configuration, reachability (`/healthz`), and version. |
| `POST` | `/api/v1/ml/anomaly/detect` | `Viewer` | Runs anomaly detection on a time series or metric payload. |
| `POST` | `/api/v1/ml/attribution/explain` | `Viewer` | Computes feature/dimension attribution explaining a change between periods. |
| `POST` | `/api/v1/ml/forecast/predict` | `Viewer` | Generates time-series forecasts with prediction intervals. |
| `POST` | `/api/v1/ml/forecast/pace` | `Viewer` | Evaluates current pace against expected trajectory. |
| `POST` | `/api/v1/ml/precursors/mine` | `Viewer` | Mines precursor patterns preceding target events or faults. |
| `POST` | `/api/v1/ml/patterns/cluster` | `Viewer` | Clusters numeric or behavioral patterns. |
| `GET` | `/api/v1/ml/models` | `Viewer` | Lists persisted trained models in `fbmcp-ml`. |
| `GET` | `/api/v1/ml/models/{modelId}` | `Viewer` | Retrieves metadata and metrics for one trained model. |
| `POST` | `/api/v1/ml/models` | `Operator` | Trains and persists a new model. |
| `POST` | `/api/v1/ml/models/{modelId}/score` | `Viewer` | Scores input rows against a trained model. |
| `POST` | `/api/v1/ml/models/{modelId}/drift` | `Viewer` | Evaluates feature or prediction drift for a trained model. |
| `DELETE` | `/api/v1/ml/models/{modelId}` | `Operator` | Deletes a trained model. |
