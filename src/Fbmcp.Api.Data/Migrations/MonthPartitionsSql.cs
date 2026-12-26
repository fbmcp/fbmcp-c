// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Api.Data.Migrations;

/// <summary>
/// Moves the segments of every day partition (row_segments_pyyyyMMdd) into the partition of its month
/// (row_segments_pyyyyMM). Each month is one transaction: its day tables are dropped only in the commit that stores their
/// rows, and only when the counts agree. So a conversion that stops half-way loses nothing and goes on at the next start,
/// needs free disk space for one month, and locks one month of tables, not all of them.
/// </summary>
internal static class MonthPartitionsSql
{
    public const string Convert = """
        DO $$
        DECLARE
            columns constant text := 'seg_id, event_day, run_id, workflow, source_key, instance, cycle_id, backup_dir, '
                'workflow_revision, config_hash, request, received_at, row_count, timed_rows, ts_min, ts_max, attrs, tags, '
                'open_attrs, raw_length, data, rule';
            months text[];
            days text[];
            m text;
            d text;
            first_day date;
            n bigint;
            total bigint;
            old_segments bigint;
            old_rows bigint;
            new_segments bigint;
            new_rows bigint;
        BEGIN
            -- One fbmcp-c converts; another that starts meanwhile waits here and then finds nothing to do.
            PERFORM pg_advisory_lock(7243002);

            SELECT coalesce(array_agg(DISTINCT substr(c.relname, 15, 6)), '{}') INTO months
            FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid
            WHERE i.inhparent = 'row_segments'::regclass AND c.relname ~ '^row_segments_p[0-9]{8}$';

            FOREACH m IN ARRAY months LOOP
                SELECT array_agg(c.relname::text ORDER BY c.relname) INTO days
                FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid
                WHERE i.inhparent = 'row_segments'::regclass AND c.relname ~ ('^row_segments_p' || m || '[0-9]{2}$');

                first_day := to_date(m || '01', 'YYYYMMDD');
                old_segments := 0;
                old_rows := 0;
                FOREACH d IN ARRAY days LOOP
                    EXECUTE format('ALTER TABLE row_segments DETACH PARTITION %I', d);
                END LOOP;
                EXECUTE format('CREATE TABLE %I PARTITION OF row_segments FOR VALUES FROM (%L) TO (%L)',
                    'row_segments_p' || m, first_day, (first_day + interval '1 month')::date);
                FOREACH d IN ARRAY days LOOP
                    EXECUTE format('SELECT count(*), coalesce(sum(row_count), 0) FROM %I', d) INTO n, total;
                    old_segments := old_segments + n;
                    old_rows := old_rows + total;
                    EXECUTE format('INSERT INTO %I (%s) SELECT %s FROM %I', 'row_segments_p' || m, columns, columns, d);
                END LOOP;
                EXECUTE format('SELECT count(*), coalesce(sum(row_count), 0) FROM %I', 'row_segments_p' || m)
                    INTO new_segments, new_rows;
                IF new_segments <> old_segments OR new_rows <> old_rows THEN
                    RAISE EXCEPTION 'Month % has % segments and % rows after the conversion, but had % and %.',
                        m, new_segments, new_rows, old_segments, old_rows;
                END IF;
                FOREACH d IN ARRAY days LOOP
                    EXECUTE format('DROP TABLE %I', d);
                END LOOP;
                COMMIT;
            END LOOP;

            -- A partition no longer holds one day, so the days of a workflow need an index of their own.
            CREATE INDEX IF NOT EXISTS ix_row_segments_workflow_day ON row_segments (workflow, event_day);
            COMMIT;

            PERFORM pg_advisory_unlock(7243002);
        END $$;
        """;
}
