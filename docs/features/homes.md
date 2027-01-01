# Real-Estate Homes Matching and Area Pricing

`fbmcp-c` includes a real-estate listings subsystem that deduplicates property adverts posted across multiple agencies into canonical homes, normalizes neighborhood place names, computes area pricing statistics, and supports operator review of candidate listing pairs (`src/Fbmcp.Api.Core/Homes/`, `src/Fbmcp.Api/Operator/HomeEndpoints.cs`, `HomesJob`).

## Storage and Background Matching

- `home_listings`: stores normalized facts (`facts` jsonb) for each agency listing (`(workflow, listing_id)` unique, indexed by `(market, last_day)`). Underlying ingested segment rows are never mutated.
- `home_pairs`: stores candidate cross-agency listing pairs (`(a, b)` primary key), matching scores, caution flags, `reasons` jsonb, and human review answers (`answer`, `answered_by`).
- `home_markets`: tracks per-market processing progress (`reads` jsonb, `model` jsonb, `note`).
- `HomesJob` runs every `Homes:IntervalSeconds` (default `60s`), calls `HomeService.RunAsync` to process new listing workflow reads, and retries after `Homes:RetryMinutes` (default `15`) if `fbmcp-ml` is temporarily unreachable.
- `HomeGroups` merges confirmed/matched pairs into canonical home groups; `AreaPriceQueries` (with `AreaPriceMemo` cache) and `AskingPriceQueries` compute area price statistics and comparable asking-price estimates.

## Embedded City Place Lists

`Fbmcp.Api.Core.csproj` embeds JSON place lists as logical resources `places:<city>`:

- `src/Fbmcp.Api.Core/Homes/Places/athens.json`
- `src/Fbmcp.Api.Core/Homes/Places/thessaloniki.json`
- `src/Fbmcp.Api.Core/Homes/Places/dubai.json`

`tools/PlaceLists` (`dotnet run --project tools/PlaceLists -- build|check <city> [answer.json]`) queries the OpenStreetMap Overpass API to update or verify these place lists while preserving existing IDs, names, and coordinates.

## Endpoints

| Method | Path | Permission | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/homes` | `data.read` | Returns matching status per market (`home_markets`). |
| `GET` | `/api/v1/homes/totals` | `data.read` | Returns deduplicated home counts and cross-agency totals. |
| `GET` | `/api/v1/homes/places` | `data.read` | Lists known areas/places for supported cities. |
| `GET` | `/api/v1/homes/areas` | `data.read` | Returns per-area asking price metrics (`AreaPriceQueries`). |
| `POST` | `/api/v1/homes/compare` | `data.read` | Compares a subject property against comparable listings and area prices (`AskingPriceQueries`). |
| `GET` | `/api/v1/homes/pairs` | `operations.manage` | Lists candidate listing pairs for human verification. |
| `PUT` | `/api/v1/homes/pairs/answer` | `operations.manage` | Records an operator's match/non-match decision for a candidate pair. |
