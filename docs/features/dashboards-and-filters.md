# Dashboards, Tile Validation, and Saved Filters

`fbmcp-c` stores user-created dashboards with folder organization and granular sharing, validates tile specifications for the portal and `fbmcp-assist`, and persists per-user saved filters.

## Dashboards and Sharing

Implemented in `src/Fbmcp.Api.Core/Dashboards/` (`DashboardService`, `TileSpec`, `ThresholdRules`) and `src/Fbmcp.Api/Operator/DashboardEndpoints.cs`:

- Stored in `dashboards` (`id`, `owner_id`, `owner_name`, `visibility` default `private`, `folder`, `title`, `tiles` jsonb, `filters` jsonb, `version` concurrency token) and `dashboard_shares` (`dashboard_id`, `user_id`, `user_name`, `access`).
- Only the dashboard owner can delete a dashboard or manage its share list; `everyone` visibility or explicit `dashboard_shares` entries grant read/edit access to other users.
- Updates enforce optimistic concurrency (`If-Match` / `version` -> `412 Precondition Failed`).

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/dashboards` | `own.manage` | Lists dashboards owned by or shared with the signed-in user. |
| `POST` | `/api/v1/dashboards` | `own.manage` | Creates a new dashboard. |
| `GET` | `/api/v1/dashboards/{dashboardId}` | `own.manage` | Returns a dashboard's full definition and `ETag`. |
| `PUT` | `/api/v1/dashboards/{dashboardId}` | `own.manage` | Updates a dashboard (`403` if not permitted, `412` on version mismatch). |
| `DELETE` | `/api/v1/dashboards/{dashboardId}` | `own.manage` | Deletes a dashboard (owner only, `403` otherwise). |
| `GET` | `/api/v1/dashboards/{dashboardId}/shares` | `own.manage` | Lists explicit user shares for a dashboard (owner only). |
| `PUT` | `/api/v1/dashboards/{dashboardId}/shares` | `own.manage` | Replaces the share list for a dashboard (owner only). |
| `POST` | `/api/v1/tiles/check` | `data.read` | Validates a tile specification (`TileSpec`) against existing workflows and dataset fields; used by `daph` and `fbmcp-assist` before adding AI-proposed tiles. |

## Saved Filters

Implemented in `src/Fbmcp.Api.Core/SavedFilters/SavedFilterService.cs` and `src/Fbmcp.Api/Operator/SavedFilterEndpoints.cs`:

- Stored per user in `saved_filters` (`owner_id`, `filters` jsonb, `version` concurrency token).

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/saved-filters` | `own.manage` | Returns the signed-in user's saved filters and `ETag`. |
| `PUT` | `/api/v1/saved-filters` | `own.manage` | Replaces the signed-in user's saved filters (`412` on `If-Match` mismatch). |

With `Access:SeparateUsers=true` there is no sharing: only the owner finds a dashboard ([separate-users.md](./separate-users.md)).
