# Report documents

A report document is a user's written report: headings, text, charts, tables and figures, in order. daph writes it, by hand or with the assistant, and exports it as PDF or DOCX in the browser. fbmcp-c stores it. fbmcp-c also writes some itself: [automatic reports](automatic-reports.md).

It is a different thing from `GET /api/v1/reports` ([reports.md](reports.md)), which computes the numbers of a date range.

## Calls (role `viewer`)

| Call | Does |
|---|---|
| `GET /api/v1/report-documents` | The user's reports and those shared with everyone, as summaries (no blocks) |
| `POST /api/v1/report-documents` | Creates a report; 409 when the user already has 100 |
| `GET /api/v1/report-documents/{id}` | One report; 404 when it does not exist or is not shared with the user |
| `PUT /api/v1/report-documents/{id}` | Replaces the whole report, only on top of the version in `If-Match`. 412 when someone saved first, 403 for a report of someone else |
| `DELETE /api/v1/report-documents/{id}` | Deletes it; 403 for a report of someone else |

The ETag is `"r{version}"` and comes back in the body as `eTag`.

## The report

| Field | Meaning |
|---|---|
| `title` | 1-120 characters |
| `preset` | The vertical the report is about (as in [assistant.md](assistant.md)), or null |
| `range`, or `from` and `to` | The period it covers: a tile range, or fixed times at most 366 days apart |
| `blocks` | At most 200, 4 MB in all |
| `status` | `draft`, or `final`. fbmcp-c sets `finalizedAt` when a report becomes final |
| `visibility` | `private` (the owner only) or `everyone` (every signed-in user may read it) |

Only the owner changes or deletes a report. Unlike dashboards, a report is not shared with single users. An automatic report has the owner "Automatic" and the field `automatic`; nobody edits it, and operators may delete it.

## Blocks

Each block has an `id` (unique in the report) and a `type`:

| Type | Fields |
|---|---|
| `heading` | `text` (required), `level` 1-3 |
| `text` | `text`, at most 20,000 characters. It may be empty: then `title` says what to write there (a template's section) |
| `chart` | `spec`, a tile spec checked as on dashboards ([dashboards.md](dashboards.md)); `title`; `text` as the caption; `snapshot`. The `spec` may be missing when there is a `snapshot`: such a chart keeps its numbers for good |
| `table` | `title`, `columns` (1-20), `rows` (at most 500), cells of at most 500 characters |
| `kpis` | `kpis`: 1-8 of `label`, `value` and `note` |
| `pageBreak` | nothing |

- `snapshot` is a chart's numbers as they were when the report was finalised, at most 256 KB. A final report shows and exports these numbers, so it does not change when new data arrives. fbmcp-c stores it as it comes.
- `ai` marks text the assistant wrote, and `sources` (at most 50 lines) says what data it read. `stale` marks assistant text whose numbers were read again after it was written.
