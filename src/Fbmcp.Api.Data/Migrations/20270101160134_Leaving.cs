// Copyright (c) 2026 Ioannis Brant-Ioannidis
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fbmcp.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class Leaving : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                -- What was done stays in the append-only tables, and who did it can be taken out of it. Only the function below
                -- can: the program's accounts have no right to change these rows, with this setting or without.
                CREATE OR REPLACE FUNCTION fbmcpc_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'DELETE' AND current_setting('fbmcpc.retention', true) = 'on' THEN
                        RETURN OLD;
                    END IF;
                    IF TG_OP = 'UPDATE' AND TG_TABLE_NAME = 'portal_actions' AND current_setting('fbmcpc.forget', true) = 'on' THEN
                        RETURN NEW;
                    END IF;
                    RAISE EXCEPTION '% is append-only (% refused)', TG_TABLE_NAME, TG_OP;
                END;
                $$;

                -- Everything of a person who deletes their account. What the installation has to remember stays without them.
                CREATE FUNCTION fbmcpc_forget_person(person text) RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
                DECLARE names text[];
                BEGIN
                    IF person IS NULL OR person IN ('', 'system', 'deleted') THEN
                        RAISE EXCEPTION 'This is no person.';
                    END IF;
                    -- Some tables hold the name of whoever changed something and not the id. Names are unique at the sign-in.
                    SELECT array_agg(DISTINCT n) INTO names FROM (
                        SELECT user_name FROM public.portal_actions WHERE user_id = person
                        UNION SELECT user_name FROM public.usage_events WHERE user_id = person
                        UNION SELECT user_name FROM public.assistant_usage WHERE user_id = person
                        UNION SELECT user_name FROM public.assistant_feedback WHERE user_id = person
                        UNION SELECT owner_name FROM public.dashboards WHERE owner_id = person
                        UNION SELECT owner_name FROM public.report_documents WHERE owner_id = person
                        UNION SELECT updated_by FROM public.workflow_revisions WHERE user_id = person
                        UNION SELECT requested_by FROM public.work_items WHERE requested_by_user_id = person) x (n)
                    WHERE n IS NOT NULL AND n NOT IN ('', 'system', 'deleted');

                    -- The shares of their boards go with the boards.
                    DELETE FROM public.dashboards WHERE owner_id = person;
                    DELETE FROM public.dashboard_shares WHERE user_id = person;
                    DELETE FROM public.report_documents WHERE owner_id = person;
                    DELETE FROM public.workflow_groups WHERE owner_id = person;
                    DELETE FROM public.saved_filters WHERE owner_id = person;
                    DELETE FROM public.assistant_feedback WHERE user_id = person;
                    DELETE FROM public.usage_events WHERE user_id = person;

                    -- The tokens were used, so they still count for the month.
                    INSERT INTO public.assistant_usage AS u (day, user_id, model, user_name, questions, input_tokens, output_tokens)
                        SELECT day, 'deleted', model, '', questions, input_tokens, output_tokens FROM public.assistant_usage WHERE user_id = person
                        ON CONFLICT (day, user_id, model) DO UPDATE SET questions = u.questions + excluded.questions,
                            input_tokens = u.input_tokens + excluded.input_tokens, output_tokens = u.output_tokens + excluded.output_tokens;
                    DELETE FROM public.assistant_usage WHERE user_id = person;
                    UPDATE public.assistant_reservations SET user_id = 'deleted', user_name = '' WHERE user_id = person;

                    PERFORM set_config('fbmcpc.forget', 'on', true);
                    UPDATE public.portal_actions SET user_id = 'deleted', user_name = '' WHERE user_id = person;
                    -- Others may have shared a board with them.
                    UPDATE public.portal_actions SET data = replace(data::text, person, 'deleted')::jsonb WHERE action = 'dashboard.shared' AND strpos(data::text, person) > 0;
                    PERFORM set_config('fbmcpc.forget', '', true);

                    UPDATE public.workflow_revisions SET user_id = NULL WHERE user_id = person;
                    UPDATE public.work_items SET requested_by_user_id = NULL WHERE requested_by_user_id = person;
                    IF names IS NULL THEN
                        RETURN;
                    END IF;
                    UPDATE public.agents SET created_by = 'deleted' WHERE created_by = ANY (names);
                    UPDATE public.agent_credentials SET created_by = 'deleted' WHERE created_by = ANY (names);
                    UPDATE public.alert_instances SET acknowledged_by = 'deleted' WHERE acknowledged_by = ANY (names);
                    UPDATE public.alert_instances SET resolved_by = 'deleted' WHERE resolved_by = ANY (names);
                    UPDATE public.alert_instances SET silenced_by = 'deleted' WHERE silenced_by = ANY (names);
                    UPDATE public.alert_silences SET created_by = 'deleted' WHERE created_by = ANY (names);
                    UPDATE public.alert_transitions SET actor = 'deleted' WHERE actor = ANY (names);
                    UPDATE public.assistant_budget SET updated_by = 'deleted' WHERE updated_by = ANY (names);
                    UPDATE public.assistant_prompts SET updated_by = 'deleted' WHERE updated_by = ANY (names);
                    UPDATE public.change_events SET actor = 'deleted' WHERE actor = ANY (names);
                    UPDATE public.detection_settings SET updated_by = 'deleted' WHERE updated_by = ANY (names);
                    UPDATE public.home_pairs SET answered_by = 'deleted' WHERE answered_by = ANY (names);
                    UPDATE public.licenses SET updated_by = 'deleted' WHERE updated_by = ANY (names);
                    UPDATE public.notification_channels SET created_by = 'deleted' WHERE created_by = ANY (names);
                    UPDATE public.report_schedules SET updated_by = 'deleted' WHERE updated_by = ANY (names);
                    UPDATE public.work_items SET requested_by = 'deleted' WHERE requested_by = ANY (names);
                    UPDATE public.workflow_retention_policies SET updated_by = 'deleted' WHERE updated_by = ANY (names);
                    UPDATE public.workflow_revisions SET updated_by = 'deleted' WHERE updated_by = ANY (names);
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP FUNCTION fbmcpc_forget_person(text);
                CREATE OR REPLACE FUNCTION fbmcpc_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF TG_OP = 'DELETE' AND current_setting('fbmcpc.retention', true) = 'on' THEN
                        RETURN OLD;
                    END IF;
                    RAISE EXCEPTION '% is append-only (% refused)', TG_TABLE_NAME, TG_OP;
                END;
                $$;
                """);
        }
    }
}
