// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Fbmcp.Api.Core.Segments;
using Fbmcp.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace Fbmcp.Api.Core.Dedupe;

/// <summary>
/// Dedupe workflows (docs/features/datasets.md). Rows arrive as they are read; once a run has ended, fbmcp-c goes over
/// the UTC days it touched, in run order:
/// <list type="bullet">
/// <item>a row already stored (same hash) is dropped;</item>
/// <item>the rows one run read for a key are one version: equal to the key's current version, they are dropped; else
/// they replace it as a whole, and the old version moves to <c>row_history</c> for as-of reads;</item>
/// <item>segments that lost rows are written again, with their rollups;</item>
/// <item>the summary, categories, measures and subject links of every run whose rows changed are computed again from
/// the rows it keeps, so totals never count a row twice.</item>
/// </list>
/// One workflow is processed at a time (an advisory lock); runs still in progress are left for their own end. Many waiting
/// runs are handled in batches, oldest first, so memory does not grow with what is waiting.
/// </summary>
internal sealed class DedupeService(FbmcpDbContext db, SegmentCatalog catalog, TimeProvider time, IOptions<DedupeOptions> options)
{
    /// <summary>Processes every workflow that has runs waiting. Returns how many runs were processed.</summary>
    public async Task<int> ProcessPendingAsync(CancellationToken ct)
    {
        List<string> workflows = await db.Runs.AsNoTracking()
            .Where(r => r.Dedupe == DedupeStates.Pending)
            .Select(r => r.WorkflowId).Distinct().ToListAsync(ct);
        // Rows that reached a failed or cancelled run after it ended are deleted too.
        List<string> late = await db.Database.SqlQuery<string>($"""
            SELECT r.run_id AS "Value" FROM runs r
            WHERE r.dedupe = {DedupeStates.Dropped} AND EXISTS (SELECT 1 FROM row_segments s WHERE s.run_id = r.run_id)
            """).ToListAsync(ct);
        if (late.Count > 0)
        {
            await DedupeRuns.DeleteDataAsync(db, [.. late.Select(id => id.TrimEnd())], ct);
            catalog.Bump();
        }
        int runs = 0;
        foreach (string w in workflows)
        {
            runs += await ProcessWorkflowAsync(w, ct);
        }
        return runs;
    }

    /// <summary>Marks a finished run of a dedupe workflow as waiting. Called when its result arrives.</summary>
    public static void MarkPending(Run run, DateTimeOffset now)
    {
        run.Dedupe = DedupeStates.Pending;
        run.DedupeAt = now;
    }

    public async Task<int> ProcessWorkflowAsync(string workflow, CancellationToken ct)
    {
        string? config = await db.Workflows.AsNoTracking()
            .Where(w => w.Id == workflow)
            .Join(db.WorkflowRevisions.AsNoTracking(), w => new { w.Id, Rev = w.LatestRevision }, r => new { Id = r.WorkflowId, Rev = r.Revision }, (w, r) => r.Config)
            .FirstOrDefaultAsync(ct);
        DedupeSpec spec = config is null ? DedupeSpec.None : DedupeSpec.Of(config);

        var waiting = await db.Runs.AsNoTracking()
            .Where(r => r.WorkflowId == workflow && r.Dedupe == DedupeStates.Pending)
            .Select(r => new { r.RunId, r.RowCount }).ToListAsync(ct);
        waiting.Sort((a, b) => string.CompareOrdinal(a.RunId, b.RunId));
        int processed = 0;
        for (int start = 0; start < waiting.Count;)
        {
            int end = start + 1;
            long rows = waiting[start].RowCount;
            while (end < waiting.Count && rows + waiting[end].RowCount <= options.Value.MaxRows) rows += waiting[end++].RowCount;
            processed += await ProcessBatchAsync(workflow, spec, [.. waiting[start..end].Select(r => r.RunId)], ct);
            start = end;
        }
        return processed;
    }

    /// <summary>Dedupes these runs in one transaction. Runs that wait too but are not in the batch are not looked at.</summary>
    private async Task<int> ProcessBatchAsync(string workflow, DedupeSpec spec, string[] batch, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        await catalog.Writers.WaitAsync(ct);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"dedupe:" + workflow}, 0))", ct);
            string[] pending = [.. (await db.Runs.AsNoTracking()
                .Where(r => batch.Contains(r.RunId) && r.Dedupe == DedupeStates.Pending)
                .Select(r => r.RunId).ToListAsync(ct)).Order(StringComparer.Ordinal)];
            if (pending.Length == 0) return 0;
            // Rows that arrive while this runs set the run's time again (DedupeRuns.ReopenAsync): it then stays waiting.
            DateTimeOffset now = time.GetUtcNow();
            if (spec.Dedupe)
            {
                // Match rows first, then each rule's flow instances; then the totals of every run that changed.
                var changed = new HashSet<string>(pending, StringComparer.Ordinal);
                changed.UnionWith(await RebuildAsync(conn, workflow, spec, pending, "", now, ct));
                foreach (string rule in await ScalarsAsync<string>(conn,
                             "SELECT DISTINCT rule FROM row_segments WHERE workflow = $1 AND rule <> '' AND run_id = ANY($2)",
                             workflow, Chars(pending), ct))
                {
                    changed.UnionWith(await RebuildAsync(conn, workflow, spec, pending, rule, now, ct));
                }
                // One run at a time: a published file read again may change a few rows of every earlier run.
                foreach (string run in changed) await RecomputeTotalsAsync(conn, workflow, spec, run, now, ct);
            }
            await db.Runs.Where(r => pending.Contains(r.RunId) && r.Dedupe == DedupeStates.Pending && r.DedupeAt <= now)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.Dedupe, DedupeStates.Done).SetProperty(r => r.DedupeAt, now), ct);
            await tx.CommitAsync(ct);
            return pending.Length;
        }
        finally
        {
            catalog.Writers.Release();
            catalog.Bump();
        }
    }

    /// <summary>
    /// Dedupes the match rows (<paramref name="rule"/> "") or one rule's flow instances on the days the waiting runs
    /// touched. A flow instance always has a key: its rule and the line that started it. Returns the runs whose rows
    /// changed.
    /// </summary>
    private static async Task<HashSet<string>> RebuildAsync(
        NpgsqlConnection conn, string workflow, DedupeSpec spec, string[] pendingRuns, string rule, DateTimeOffset now, CancellationToken ct)
    {
        var identity = new RowIdentity(spec);
        bool flows = rule.Length > 0;
        string? KeyOf(StoredSegment s, int i) => flows ? identity.InstanceKey(s, i) : identity.Key(s, i);
        UInt128 HashOf(StoredSegment s, int i) => flows ? identity.InstanceHash(s, i) : identity.Hash(s, i);

        // The days to go over: those the waiting runs wrote, and those where their keys' current rows are.
        var days = new HashSet<DateOnly>(await ScalarsAsync<DateOnly>(conn,
            "SELECT DISTINCT event_day FROM row_segments WHERE workflow = $1 AND run_id = ANY($2) AND rule = $3",
            workflow, Chars(pendingRuns), ct, rule));
        if (flows || spec.Key.Count > 0)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (StoredSegment s in await StoredSegments.OfRunsAsync(conn, workflow, rule, pendingRuns, ct))
            {
                for (int i = 0; i < s.Data.Count; i++)
                {
                    if (KeyOf(s, i) is { } k) keys.Add(k);
                }
            }
            if (keys.Count > 0)
            {
                days.UnionWith(await ScalarsAsync<DateOnly>(conn,
                    "SELECT DISTINCT event_day FROM row_keys WHERE workflow = $1 AND key = ANY($2)",
                    workflow, new NpgsqlParameter { Value = keys.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text }, ct));
            }
        }

        // Every stored row of those days, oldest run first. Not those of runs that wait for a later batch: their keys may
        // have rows on other days too, and a part of a version must not replace a whole one.
        List<StoredSegment> segments = await StoredSegments.OfDaysAsync(conn, workflow, rule, days, pendingRuns, ct);
        segments.Sort((a, b) => string.CompareOrdinal(a.RunId, b.RunId) is var c and not 0 ? c : a.SegId.CompareTo(b.SegId));
        bool[][] kept = [.. segments.Select(s => Enumerable.Repeat(true, s.Data.Count).ToArray())];
        var history = new List<(int Seg, int Row, string ReplacedBy, DateTimeOffset ReplacedAt)>();
        var seen = new HashSet<UInt128>();
        // Each key's current version: the rows one run read for it (a booking's nights, an order's lines), compared
        // and replaced as a whole. A flow instance is one row: the newer replaces the older within a run too.
        var current = new Dictionary<string, KeyVersion>(StringComparer.Ordinal);
        var touched = new HashSet<string>(StringComparer.Ordinal);
        var pendingSet = new HashSet<string>(pendingRuns, StringComparer.Ordinal);
        for (int start = 0; start < segments.Count;)
        {
            string runId = segments[start].RunId;
            int end = start;
            while (end < segments.Count && segments[end].RunId == runId) end++;
            var read = new Dictionary<string, KeyVersion>(StringComparer.Ordinal);
            for (int si = start; si < end; si++)
            {
                StoredSegment s = segments[si];
                for (int i = 0; i < s.Data.Count; i++)
                {
                    UInt128 hash = HashOf(s, i);
                    if (KeyOf(s, i) is not { } key)
                    {
                        if (!seen.Add(hash)) kept[si][i] = false;
                        continue;
                    }
                    if (pendingSet.Contains(runId)) touched.Add(key);
                    if (flows)
                    {
                        Replace(current, key, new KeyVersion(runId, s.RunFinishedAt, hash, si, i));
                        continue;
                    }
                    if (!read.TryGetValue(key, out KeyVersion? v)) read[key] = v = new KeyVersion(runId, s.RunFinishedAt);
                    if (!v.Add(hash, si, i)) kept[si][i] = false; // The same row twice in one read.
                }
            }
            foreach ((string key, KeyVersion v) in read) Replace(current, key, v);
            start = end;
        }

        // The newer version of a key replaces the current one, unless it has the same rows (read again unchanged).
        void Replace(Dictionary<string, KeyVersion> into, string key, KeyVersion v)
        {
            if (into.TryGetValue(key, out KeyVersion? cur))
            {
                if (cur.Hashes.SetEquals(v.Hashes))
                {
                    foreach ((int seg, int row) in v.Rows) kept[seg][row] = false;
                    return;
                }
                foreach ((int seg, int row) in cur.Rows)
                {
                    kept[seg][row] = false;
                    history.Add((seg, row, v.RunId, v.FinishedAt));
                }
            }
            into[key] = v;
        }

        // Segments that lost rows are written again, per run, source and day, with their rollups.
        var changedRuns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in Enumerable.Range(0, segments.Count)
                     .GroupBy(si => (segments[si].RunId, segments[si].SourceKey, segments[si].Day))
                     .Where(g => g.Any(si => Array.IndexOf(kept[si], false) >= 0)))
        {
            changedRuns.Add(group.Key.RunId);
            int[] members = [.. group];
            await DeleteGroupAsync(conn, members.Select(si => segments[si]).ToList(), rule, ct);
            List<SegmentMeta> rebuilt = Build([.. members.Select(si => (segments[si], (Func<int, bool>)(i => kept[si][i])))], segments[members[0]]);
            if (rebuilt.Count == 0) continue;
            if (flows)
            {
                foreach (SegmentMeta m in rebuilt) m.RuleStats = RuleTotals.StatsOf(m);
            }
            StoredSegment first = segments[members[0]];
            long[] ids = await SegmentStore.NextIdsAsync(conn, rebuilt.Count, ct);
            var header = new SegmentRequestHeader(members.Min(si => segments[si].Request), first.RunId, first.Instance, first.CycleId,
                first.BackupDir, workflow, first.Revision, first.ConfigHash, rule);
            await SegmentStore.CopyAsync(conn, header, rebuilt, ids, [.. rebuilt.Select(_ => first.SourceKey)],
                members.Min(si => segments[si].ReceivedAt), ct);
        }

        // Replaced versions go to the history, per run, source, day and the run that replaced them.
        foreach (var group in history.GroupBy(h => (segments[h.Seg].RunId, segments[h.Seg].SourceKey, segments[h.Seg].Day, h.ReplacedBy)))
        {
            var rowsOf = group.GroupBy(h => h.Seg).ToDictionary(g => g.Key, g => g.Select(h => h.Row).ToHashSet());
            List<SegmentMeta> metas = Build(
                [.. rowsOf.Keys.Order().Select(si => (segments[si], (Func<int, bool>)(i => rowsOf[si].Contains(i))))],
                segments[rowsOf.Keys.First()]);
            DateTimeOffset replacedAt = group.First().ReplacedAt;
            foreach (SegmentMeta m in metas)
            {
                await InsertHistoryAsync(conn, workflow, group.Key.RunId, group.Key.SourceKey, rule, group.Key.ReplacedBy, replacedAt, m, ct);
            }
        }

        // The days of each touched key's current version. Keys the waiting runs did not read keep their days: only
        // part of their version may be on the days read here.
        if (touched.Count > 0)
        {
            var entries = touched
                .Where(current.ContainsKey)
                .SelectMany(k => current[k].Rows.Select(r => (Key: k, segments[r.Seg].Day, current[k].RunId)))
                .Distinct()
                .ToList();
            string[] keys = [.. entries.Select(e => e.Key)];
            DateOnly[] keyDays = [.. entries.Select(e => e.Day)];
            string[] keyRuns = [.. entries.Select(e => e.RunId)];
            await using var up = new NpgsqlCommand("""
                WITH gone AS (DELETE FROM row_keys WHERE workflow = $1 AND key = ANY($5::text[]))
                INSERT INTO row_keys (workflow, key, event_day, run_id)
                SELECT $1, k, d, r FROM unnest($2::text[], $3::date[], $4::bpchar[]) AS t(k, d, r)
                ON CONFLICT (workflow, key, event_day) DO UPDATE SET run_id = EXCLUDED.run_id
                """, conn);
            up.Parameters.Add(new NpgsqlParameter { Value = workflow, NpgsqlDbType = NpgsqlDbType.Varchar });
            up.Parameters.Add(new NpgsqlParameter { Value = keys, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            up.Parameters.Add(new NpgsqlParameter { Value = keyDays, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Date });
            up.Parameters.Add(new NpgsqlParameter { Value = keyRuns, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Char });
            up.Parameters.Add(new NpgsqlParameter { Value = touched.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
            await up.ExecuteNonQueryAsync(ct);
        }

        return changedRuns;
    }

    /// <summary>
    /// Replaces the summary, categories, measures, subject links and rule summaries of a run, and its row count. A run may
    /// cover years, and there is a measure per day, dimension value and measure: far more of them than rows of a day. So they
    /// are counted and written day by day, and only one day of them is in memory.
    /// </summary>
    private async Task RecomputeTotalsAsync(NpgsqlConnection conn, string workflow, DedupeSpec spec, string runId, DateTimeOffset now, CancellationToken ct)
    {
        string[] ids = [runId];
        await db.Database.ExecuteSqlAsync($"""
            WITH m AS (DELETE FROM run_summaries WHERE run_id = ANY(CAST({ids} AS bpchar[]))),
                 k AS (DELETE FROM run_categories WHERE run_id = ANY(CAST({ids} AS bpchar[]))),
                 e AS (DELETE FROM run_measures WHERE run_id = ANY(CAST({ids} AS bpchar[]))),
                 r AS (DELETE FROM run_rule_summaries WHERE run_id = ANY(CAST({ids} AS bpchar[])))
            DELETE FROM run_subject_dims WHERE run_id = ANY(CAST({ids} AS bpchar[]))
            """, ct);

        var totals = new TotalsBuilder(spec, now);
        foreach (IGrouping<DateOnly, StoredSegment> day in (await StoredSegments.OfRunsAsync(conn, workflow, "", ids, ct)).GroupBy(s => s.Day))
        {
            foreach (StoredSegment s in day) totals.Add(s);
            await TotalsWriter.WriteAsync(conn, totals.TakeMeasures(workflow, runId, timed: true), ct);
            await TotalsWriter.WriteAsync(conn, totals.TakeCategories(workflow, runId, timed: true), ct);
        }
        // Rows without a time can be in the segments of any day.
        await TotalsWriter.WriteAsync(conn, totals.TakeMeasures(workflow, runId, timed: false), ct);
        await TotalsWriter.WriteAsync(conn, totals.TakeCategories(workflow, runId, timed: false), ct);
        await TotalsWriter.WriteAsync(conn, totals.SubjectDimRows(workflow, runId), ct);

        var rules = new RuleTotals(now);
        foreach (StoredSegment s in await StoredSegments.OfRunsAsync(conn, workflow, null, ids, ct)) rules.Add(s);
        db.RunSummaries.AddRange(totals.Summaries(workflow, runId));
        db.RunRuleSummaries.AddRange(rules.Summaries(workflow));
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE runs r SET row_count = coalesce((SELECT sum(s.row_count) FROM row_segments s WHERE s.run_id = r.run_id AND s.rule = ''), 0)
            WHERE r.run_id = ANY(CAST({ids} AS bpchar[]))
            """, ct);
    }

    /// <summary>
    /// Segments of the rows each part's filter takes, at most
    /// <see cref="SegmentFormat.MaxRows"/> rows and one UTC day each, named after <paramref name="source"/>.
    /// </summary>
    private static List<SegmentMeta> Build(List<(StoredSegment Seg, Func<int, bool> Take)> parts, StoredSegment source)
    {
        string[] attrs = [.. parts.SelectMany(p => p.Seg.Data.Attrs).Distinct(StringComparer.Ordinal)];
        var result = new List<SegmentMeta>();
        var values = new AttrValueBox[attrs.Length];
        SegmentBuilder? b = null;
        bool comma = false;
        foreach ((StoredSegment seg, Func<int, bool> take) in parts)
        {
            SegmentData d = seg.Data;
            int[] map = [.. attrs.Select(d.AttrIndex)];
            for (int i = 0; i < d.Count; i++)
            {
                if (!take(i)) continue;
                bool timed = d.HasTime(i);
                long ts = timed ? d.Ts(i) : 0;
                // Rows read with another decimal mark keep it: they start their own segment.
                if (b is not null && (!b.Fits(timed, ts) || comma != d.DecimalComma))
                {
                    result.Add(b.Finish(source.Terminal, source.Archive, source.InnerArchive, source.File));
                    b = null;
                }
                b ??= new SegmentBuilder(attrs, comma = d.DecimalComma);
                for (int a = 0; a < attrs.Length; a++)
                {
                    int col = map[a];
                    byte tag = col < 0 ? SegmentFormat.TagNull : d.AttrTag(col, i);
                    values[a] = tag == SegmentFormat.TagNull
                        ? AttrValueBox.Null
                        : new AttrValueBox(tag == SegmentFormat.TagJson ? SegmentFormat.TagJson : SegmentFormat.TagString, d.AttrBytes(col, i).ToArray());
                }
                b.Add(timed, ts, d.Line(i), d.Flags(i), d.Raw(i), values);
            }
        }
        if (b is { Count: > 0 }) result.Add(b.Finish(source.Terminal, source.Archive, source.InnerArchive, source.File));
        return result;
    }

    /// <summary>Deletes the segments of one run, source, day and rule, and that day's rollups of the run, source and rule.</summary>
    private static async Task DeleteGroupAsync(NpgsqlConnection conn, List<StoredSegment> group, string rule, CancellationToken ct)
    {
        StoredSegment first = group[0];
        long dayNumber = first.Day.DayNumber - DateOnly.FromDateTime(DateTime.UnixEpoch).DayNumber;
        long m0 = dayNumber * 1440, m1 = m0 + 1440;
        long[] segIds = [.. group.Select(s => s.SegId)];
        await using var batch = new NpgsqlBatch(conn);
        var segs = new NpgsqlBatchCommand("DELETE FROM row_segments WHERE seg_id = ANY($1) AND event_day = $2");
        segs.Parameters.Add(new NpgsqlParameter { Value = segIds, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint });
        segs.Parameters.Add(new NpgsqlParameter { Value = first.Day, NpgsqlDbType = NpgsqlDbType.Date });
        batch.BatchCommands.Add(segs);
        string[] tables = rule.Length > 0 ? ["row_rollup_1m", "row_rollup_num_1m", "rule_rollup_1m"] : ["row_rollup_1m", "row_rollup_num_1m"];
        foreach (string table in tables)
        {
            var rollup = new NpgsqlBatchCommand($"DELETE FROM {table} WHERE run_id = $1 AND source_key = $2 AND rule = $3 AND minute >= $4 AND minute < $5");
            rollup.Parameters.Add(new NpgsqlParameter { Value = first.RunId, NpgsqlDbType = NpgsqlDbType.Char });
            rollup.Parameters.Add(new NpgsqlParameter { Value = first.SourceKey, NpgsqlDbType = NpgsqlDbType.Integer });
            rollup.Parameters.Add(new NpgsqlParameter { Value = rule, NpgsqlDbType = NpgsqlDbType.Varchar });
            rollup.Parameters.Add(new NpgsqlParameter { Value = m0, NpgsqlDbType = NpgsqlDbType.Bigint });
            rollup.Parameters.Add(new NpgsqlParameter { Value = m1, NpgsqlDbType = NpgsqlDbType.Bigint });
            batch.BatchCommands.Add(rollup);
        }
        await batch.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertHistoryAsync(
        NpgsqlConnection conn, string workflow, string runId, int sourceKey, string rule, string replacedBy, DateTimeOffset replacedAt,
        SegmentMeta m, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO row_history (event_day, run_id, workflow, source_key, replaced_by, replaced_at, row_count, attrs, raw_length, data, rule)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = m.EventDay, NpgsqlDbType = NpgsqlDbType.Date });
        cmd.Parameters.Add(new NpgsqlParameter { Value = runId, NpgsqlDbType = NpgsqlDbType.Char });
        cmd.Parameters.Add(new NpgsqlParameter { Value = workflow, NpgsqlDbType = NpgsqlDbType.Varchar });
        cmd.Parameters.Add(new NpgsqlParameter { Value = sourceKey, NpgsqlDbType = NpgsqlDbType.Integer });
        cmd.Parameters.Add(new NpgsqlParameter { Value = replacedBy, NpgsqlDbType = NpgsqlDbType.Char });
        cmd.Parameters.Add(new NpgsqlParameter { Value = replacedAt, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        cmd.Parameters.Add(new NpgsqlParameter { Value = m.Rows, NpgsqlDbType = NpgsqlDbType.Integer });
        cmd.Parameters.Add(new NpgsqlParameter { Value = m.Attrs, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter { Value = m.RawLength, NpgsqlDbType = NpgsqlDbType.Integer });
        cmd.Parameters.Add(new NpgsqlParameter { Value = m.Data, NpgsqlDbType = NpgsqlDbType.Bytea });
        cmd.Parameters.Add(new NpgsqlParameter { Value = rule, NpgsqlDbType = NpgsqlDbType.Varchar });
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static NpgsqlParameter Chars(string[] values) =>
        new() { Value = values, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Char };

    private static async Task<List<T>> ScalarsAsync<T>(
        NpgsqlConnection conn, string sql, string workflow, NpgsqlParameter second, CancellationToken ct, string? third = null)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = workflow, NpgsqlDbType = NpgsqlDbType.Varchar });
        cmd.Parameters.Add(second);
        if (third is not null) cmd.Parameters.Add(new NpgsqlParameter { Value = third, NpgsqlDbType = NpgsqlDbType.Varchar });
        var list = new List<T>();
        await using NpgsqlDataReader r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(r.GetFieldValue<T>(0));
        return list;
    }

    /// <summary>One key's rows from one run: their hashes and where they are.</summary>
    private sealed class KeyVersion(string runId, DateTimeOffset finishedAt)
    {
        public KeyVersion(string runId, DateTimeOffset finishedAt, UInt128 hash, int seg, int row) : this(runId, finishedAt) => Add(hash, seg, row);

        public string RunId { get; } = runId;
        public DateTimeOffset FinishedAt { get; } = finishedAt;
        public HashSet<UInt128> Hashes { get; } = [];
        public List<(int Seg, int Row)> Rows { get; } = [];

        /// <summary>Adds a row; false when the version already has the same row.</summary>
        public bool Add(UInt128 hash, int seg, int row)
        {
            if (!Hashes.Add(hash)) return false;
            Rows.Add((seg, row));
            return true;
        }
    }
}
