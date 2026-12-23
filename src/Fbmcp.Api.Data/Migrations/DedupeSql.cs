// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Api.Data.Migrations;

/// <summary>
/// Dedupe workflows (docs/features/datasets.md): where each key's current row lives, and the rows that a newer version
/// of their key replaced. Like the segment store, no column references runs, and text keys compare as bytes.
/// </summary>
internal static class DedupeSql
{
    public const string Create = """
        -- Each key of a dedupe workflow: the UTC days (segment partitions) of its current version, and the run that read it.
        CREATE TABLE row_keys (
            workflow varchar(64) COLLATE "C" NOT NULL,
            key text COLLATE "C" NOT NULL,
            event_day date NOT NULL,
            run_id character(26) COLLATE "C" NOT NULL,
            CONSTRAINT pk_row_keys PRIMARY KEY (workflow, key, event_day)
        );
        CREATE INDEX ix_row_keys_run ON row_keys (run_id);

        CREATE SEQUENCE row_history_seg_id_seq CACHE 100;

        -- Rows a newer version of their key replaced, as segments of one run, one source, one UTC day and one rule ('' for
        -- match rows, else the rule whose flow instances they are), with the run that replaced them and when. Read for
        -- as-of answers; never counted in today's totals.
        CREATE TABLE row_history (
            seg_id bigint NOT NULL DEFAULT nextval('row_history_seg_id_seq') PRIMARY KEY,
            event_day date NOT NULL,
            run_id character(26) COLLATE "C" NOT NULL,
            workflow varchar(64) COLLATE "C" NOT NULL,
            source_key integer NOT NULL,
            rule varchar(64) COLLATE "C" NOT NULL DEFAULT '',
            replaced_by character(26) COLLATE "C" NOT NULL,
            replaced_at timestamptz NOT NULL,
            row_count integer NOT NULL,
            attrs text[] NOT NULL,
            raw_length integer NOT NULL,
            data bytea NOT NULL
        );
        ALTER TABLE row_history ALTER COLUMN data SET STORAGE EXTERNAL;
        CREATE INDEX ix_row_history_workflow_day ON row_history (workflow, rule, event_day);
        CREATE INDEX ix_row_history_run ON row_history (run_id);
        CREATE INDEX ix_row_history_replaced_by ON row_history (replaced_by);
        """;

    public const string Drop = """
        DROP TABLE IF EXISTS row_history;
        DROP SEQUENCE IF EXISTS row_history_seg_id_seq;
        DROP TABLE IF EXISTS row_keys;
        """;
}
