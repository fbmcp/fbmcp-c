# Detection settings

What counts as "needs attention" is one set of values for the whole installation, so the portal's Overview, the reports and the dashboards agree. Operators and admins change them in the portal (Settings › Detection); everyone signed in can read them. A workflow's own thresholds (`PUT /workflows/{id}/thresholds`) still win over them for that workflow.

## API

| Call | What it does |
| ---- | ------------ |
| `GET /api/v1/settings/detection` | `values` (only what differs from the defaults), `defaults` (every setting) and the `eTag`. Before the first save: no values, ETag `"d0"`. Any signed-in role. |
| `PUT /api/v1/settings/detection` | Replaces the overrides (`{"values":{...}}`; an empty object returns to the defaults). With `If-Match`, only when they have not changed since, else 412. Operators and admins. Each save is written to the audit trail (`detection-settings.stored`). |

A save is checked; a 400 names each wrong setting. A value equal to its default is not stored.

| Setting | Default | Range | Used by |
| ------- | ------- | ----- | ------- |
| `eventsRatio`, `terminalRatio`, `failRatio`, `slowRatio` | 2, 4, 2, 1.5 | 1 to 1000 | Overview, reports |
| `eventsMinExtra`, `terminalMinExtra`, `failMin`, `slowMin` | 100, 200, 20, 20 | 0 and up | Overview, reports |
| `terminalShare` | 0.5 | 0 to 1 | Overview |
| `baselineDays` | 14 | 1 to 90, whole | `GET /overview` (the usual-day window) |
| `agentStaleMinutes` | 15 | 1 to 1440, whole | Overview |
| `runSilenceMinutes` | 10 | 1 to 1440, whole | `GET /runs?active=true` |
| `overviewMaxItems` | 8 | 1 to 50, whole | Overview |
| `quietMinUsual`, `quietShare` | 200, 0.1 | 0 and up, 0 to 1 | Monitoring |
| `subsystemLimit`, `facetLimit` | 25, 30 | 1 to 200, whole | Monitoring |
| `ruleBuckets` | 120 | 10 to 500, whole | Monitoring |
| `heatMinExtraFloor` | 5 | 0 and up | Heatmaps |
| `liveSlackMinutes` | 60 | 1 to 10080, whole | Every page's "now" |

Order of thresholds: the defaults above, these settings, the workflow's own, then a tile's own. The portal reads the other settings; fbmcp-c itself uses the thresholds (reports), `baselineDays` and `runSilenceMinutes`.

The values are one row in `detection_settings` (jsonb, a version for the ETag).
