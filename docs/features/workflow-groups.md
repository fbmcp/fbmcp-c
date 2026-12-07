# Workflow groups

A user can give a set of workflows a name, such as "Hardware errors" for `xfs-dispense` and `xfs-deposit`. The
portal's workflow picker lists the groups, and picking one picks all its workflows. A group is a label for the view
only: it changes no data, no workflow and no query. Explore links keep the workflow ids (`wf=a,b`), never a group.

Each user has their own groups. Nobody else sees them.

## API

| Call | What it does |
| ---- | ------------ |
| `GET /api/v1/workflow-groups` | The user's groups in order and the `eTag`. Before the first save: no groups, ETag `"g0"`. |
| `PUT /api/v1/workflow-groups` | Replaces all of the user's groups (`{"groups":[...]}`; an empty list deletes them all). With `If-Match`, only when they have not changed since, else 412. |

```json
{"groups":[{"name":"Hardware errors","workflows":["xfs-dispense","xfs-deposit"]}],"eTag":"\"g3\""}
```

A save is checked (`WorkflowGroupService.Check`); a 400 names each wrong field, such as `groups[1].name`:

- At most 50 groups.
- A name has 1-40 characters after trimming and is unique among the user's groups, ignoring case.
- A group has 2-20 workflow ids, the same as a dashboard's workflow set, so a group always fits a dashboard's filter
  bar. A repeated id is kept once.
- Ids must be well formed, but need not exist: a workflow can be added later or removed. The portal leaves out the
  ones it does not know.

## Storage

One row per user in `workflow_groups` (see [database.md](../database.md)): the groups as jsonb and a `version` that
goes up on each save and makes the ETag.
