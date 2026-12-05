// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

namespace Fbmcp.Api.Data.Migrations;

/// <summary>
/// Rule rows and rule rollups (docs/features/rules.md). Rule rows are segments like match rows, told apart by
/// <c>rule</c>: '' for match rows, the rule's name for rule rows. Every row query names the rule it reads, so match rows
/// never mix with rule rows. Existing rows get '' without a table rewrite (a constant default).
/// </summary>
internal static class RulesSql
{
    public const string Create = """
        ALTER TABLE row_segments ADD COLUMN rule varchar(64) COLLATE "C" NOT NULL DEFAULT '';
        ALTER TABLE row_rollup_1m ADD COLUMN rule varchar(64) COLLATE "C" NOT NULL DEFAULT '';
        ALTER TABLE row_rollup_num_1m ADD COLUMN rule varchar(64) COLLATE "C" NOT NULL DEFAULT '';
        CREATE INDEX ix_row_segments_rule_ts ON row_segments (workflow, rule, ts_max) WHERE rule <> '';

        -- Rule instances per minute of their first step, per outcome: what rule charts read. Append-only; readers add
        -- up duplicates. sketch is the duration histogram {"b":[…],"n":[…]}, null when no instance has a duration.
        CREATE TABLE rule_rollup_1m (
            run_id character(26) COLLATE "C" NOT NULL,
            workflow varchar(64) COLLATE "C" NOT NULL,
            rule varchar(64) COLLATE "C" NOT NULL,
            outcome varchar(16) COLLATE "C" NOT NULL,
            source_key integer NOT NULL,
            minute bigint NOT NULL,
            n integer NOT NULL,
            dur_n integer NOT NULL,
            dur_sum bigint NOT NULL,
            dur_min bigint NOT NULL,
            dur_max bigint NOT NULL,
            sketch jsonb NULL
        );
        CREATE INDEX ix_rule_rollup_1m_rule_minute ON rule_rollup_1m (workflow, rule, minute);
        CREATE INDEX ix_rule_rollup_1m_run ON rule_rollup_1m (run_id);
        """;

    public const string Drop = """
        DROP TABLE IF EXISTS rule_rollup_1m;
        DROP INDEX IF EXISTS ix_row_segments_rule_ts;
        ALTER TABLE row_rollup_num_1m DROP COLUMN IF EXISTS rule;
        ALTER TABLE row_rollup_1m DROP COLUMN IF EXISTS rule;
        ALTER TABLE row_segments DROP COLUMN IF EXISTS rule;
        """;
}
