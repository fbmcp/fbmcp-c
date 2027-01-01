# Classical ML Proxy (`fbmcp-ml`)

`fbmcp-c` acts as the authenticated gateway to the optional `fbmcp-ml` classical machine-learning service (`src/Fbmcp.Api.Core/Ml/MlClient.cs`, `src/Fbmcp.Api/Operator/MlEndpoints.cs`).

## Architecture and Security Boundary

- `fbmcp-ml` runs only on the internal `app` Docker network and is never exposed directly to browsers or external clients.
- `MlClient` sends HTTP requests to `Ml:BaseUrl` (e.g., `https://fbmcp-ml:5250`) with its certificate and the timeout `Ml:TimeoutSeconds` (default `60s`; health check uses `5s`).
- When `Ml:BaseUrl` is empty, `GET /api/v1/ml/status` returns `{ "configured": false, "reachable": false, "version": null }` and action endpoints return `503 Service Unavailable`.
- Network errors map to `502 Bad Gateway` and timeouts to `504 Gateway Timeout`.

## Endpoints

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/ml/status` | `operations.read` | Checks `fbmcp-ml` configuration, reachability (`/healthz`), and version. |
| `POST` | `/api/v1/ml/anomaly/detect` | `operations.read` | Runs anomaly detection on a time series or metric payload. |
| `POST` | `/api/v1/ml/attribution/explain` | `operations.read` | Computes feature/dimension attribution explaining a change between periods. |
| `POST` | `/api/v1/ml/forecast/predict` | `operations.read` | Generates time-series forecasts with prediction intervals. |
| `POST` | `/api/v1/ml/forecast/pace` | `operations.read` | Evaluates current pace against expected trajectory. |
| `POST` | `/api/v1/ml/precursors/mine` | `operations.read` | Mines precursor patterns preceding target events or faults. |
| `POST` | `/api/v1/ml/patterns/cluster` | `operations.read` | Clusters numeric or behavioral patterns. |
| `GET` | `/api/v1/ml/models` | `operations.read` | Lists persisted trained models in `fbmcp-ml`. |
| `GET` | `/api/v1/ml/models/{modelId}` | `operations.read` | Retrieves metadata and metrics for one trained model. |
| `POST` | `/api/v1/ml/models` | `detection.manage` | Trains and persists a new model. |
| `POST` | `/api/v1/ml/models/{modelId}/score` | `operations.read` | Scores input rows against a trained model. |
| `POST` | `/api/v1/ml/models/{modelId}/drift` | `operations.read` | Evaluates feature or prediction drift for a trained model. |
| `DELETE` | `/api/v1/ml/models/{modelId}` | `detection.manage` | Deletes a trained model. |
