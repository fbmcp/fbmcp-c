// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <summary>
    /// What the row rules need: a share also holds the owner of its dashboard, only the installation has automatic reports,
    /// and the program, whose accounts own no tables, makes and drops the month tables through functions.
    /// </summary>
    public partial class OwnersAndPartitionFunctions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "owner_id", table: "dashboard_shares", type: "character varying(64)", maxLength: 64, nullable: true);
            migrationBuilder.Sql(
                """
                -- An id alone is unique already. The foreign key below needs the pair.
                ALTER TABLE dashboards ADD CONSTRAINT ak_dashboards_id_owner_id UNIQUE (id, owner_id);
                UPDATE dashboard_shares s SET owner_id = d.owner_id FROM dashboards d WHERE d.id = s.dashboard_id;
                ALTER TABLE dashboard_shares ALTER COLUMN owner_id SET NOT NULL,
                    ADD CONSTRAINT fk_dashboard_shares_dashboards_owner FOREIGN KEY (dashboard_id, owner_id) REFERENCES dashboards (id, owner_id)
                        ON UPDATE CASCADE ON DELETE CASCADE;

                CREATE FUNCTION fbmcpc_dashboard_owner() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    SELECT d.owner_id INTO NEW.owner_id FROM public.dashboards d WHERE d.id = NEW.dashboard_id;
                    IF NOT FOUND THEN
                        RAISE foreign_key_violation USING MESSAGE = 'There is no such dashboard for this user.';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER owner BEFORE INSERT OR UPDATE OF dashboard_id ON dashboard_shares FOR EACH ROW EXECUTE FUNCTION fbmcpc_dashboard_owner();

                -- These run with the rights of the tables' owner. They take a day and nothing else, so nobody can make them do more.
                CREATE FUNCTION fbmcpc_add_month(day date) RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
                DECLARE first_day date := date_trunc('month', day)::date;
                BEGIN
                    EXECUTE format('CREATE TABLE IF NOT EXISTS public.%I PARTITION OF public.row_segments FOR VALUES FROM (%L) TO (%L)',
                        'row_segments_p' || to_char(first_day, 'YYYYMM'), first_day, (first_day + interval '1 month')::date);
                END $$;
                CREATE FUNCTION fbmcpc_drop_month(day date) RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
                BEGIN
                    IF day < '1970-02-01' THEN
                        RAISE EXCEPTION 'The month of the rows without a time is kept.';
                    END IF;
                    EXECUTE format('DROP TABLE public.%I', 'row_segments_p' || to_char(day, 'YYYYMM'));
                END $$;
                CREATE FUNCTION fbmcpc_analyze_rows() RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
                BEGIN
                    ANALYZE public.row_segments, public.row_rollup_1m, public.row_rollup_num_1m, public.sources;
                END $$;
                """);
            migrationBuilder.AddCheckConstraint(
                name: "ck_report_documents_automatic", table: "report_documents", sql: "cadence IS NULL OR owner_id = 'system'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(name: "ck_report_documents_automatic", table: "report_documents");
            migrationBuilder.Sql(
                """
                DROP FUNCTION fbmcpc_analyze_rows();
                DROP FUNCTION fbmcpc_drop_month(date);
                DROP FUNCTION fbmcpc_add_month(date);
                DROP FUNCTION fbmcpc_dashboard_owner() CASCADE;
                -- With the row rules that name it.
                ALTER TABLE dashboard_shares DROP COLUMN owner_id CASCADE;
                ALTER TABLE dashboards DROP CONSTRAINT ak_dashboards_id_owner_id;
                """);
        }
    }
}
