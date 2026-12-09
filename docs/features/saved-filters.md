# Saved filters

A user can save the filters of the portal's top bar under a name, such as "Grade 10, school A, this term". A filter holds a time, workflows, a source, and conditions on dimensions (school, classroom, sex) and measures (age, grade). The portal applies it again with one click. A saved filter changes no data and no query by itself: it is only what the portal sends next.

Each user has their own filters. Nobody else sees them.

## API

| Call | What it does |
| ---- | ------------ |
| `GET /api/v1/saved-filters` | The user's filters in order and the `eTag`. Before the first save: no filters, ETag `"f0"`. |
| `PUT /api/v1/saved-filters` | Replaces all of the user's filters (`{"filters":[...]}`; an empty list deletes them all). With `If-Match`, only when they have not changed since, else 412. |

```json
{"filters":[{"name":"Grade 10, school A","range":"90d","workflows":["school-grades"],"where":[
  {"field":"school","values":["A"]},{"field":"age","min":15,"max":16}]}],"eTag":"\"f2\""}
```

A save is checked (`SavedFilterService.Check`); a 400 names each wrong field, such as `filters[1].name`:

- At most 50 filters, each with a name of 1-40 characters, unique among the user's filters ignoring case.
- Time is a preset in `range` (such as `30d`), or `from` and `to` as UTC days (`yyyy-mm-dd`, `to` after `from`), never both.
- At most 20 workflow ids, and a `terminal` of at most 128 characters.
- At most 12 conditions. Each has a `field` and `values` (at most 200) and/or `min` and `max`, with `max` not below `min`.
- Workflows and fields need not exist: they may be added later or removed. The portal leaves out the ones it does not know.

## How conditions apply

A condition names a field, not a workflow. The portal applies it to every workflow in view that has the field, and leaves the others as they are. To narrow linked workflows by the same subject (students of school A in their grades and incidents), the portal sends the conditions as `where` of [`POST /measures/join`](measures.md#post-apiv1measuresjoin).

## Storage

One row per user in `saved_filters` (see [database.md](../database.md)): the filters as jsonb and a `version` that goes up on each save and makes the ETag.
