using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Has every rule that Do Not Disturb does not silence, a Critical one or one that alerts during it, and that waits while another alert is <c>firing</c> wait while it is <c>delivered</c>
    /// (docs/alerts/engine-semantics.md §4), so an alert that Do Not Disturb muted no longer holds it back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A rule waits on an <c>alert_state</c> under an odd number of <c>not</c>s. <c>delivered</c> is never true where
    /// <c>firing</c> is false, so such a rule can only become true more often. Anywhere else, an escalation that
    /// asks for the other alert to be firing, the same rewrite would make it quieter, so it is left as it is.
    /// </para>
    /// <para>
    /// The auto-resolve tree of such a rule closes its alert when it is true, and the suggested one is true while the
    /// other alert is firing, so it would close the alert as it opens. It is rewritten with the condition, under an
    /// even number of <c>not</c>s, where it can only become true less often.
    /// </para>
    /// <para>
    /// FORCE ROW LEVEL SECURITY hides a tenant's rows from the migrator until its tenant is set. Running it again
    /// changes nothing.
    /// </para>
    /// </remarks>
    [NotOverlapSafe("Rewrites the conditions of stored alert rules that alert during Do Not Disturb to a state an older version cannot read. An older version still serving would skip those rules until it stops.")]
    public partial class WaitForDeliveryInRulesThroughDnd : Migration
    {
        internal const string RewriteSql = """
            DO $$
            DECLARE
                t RECORD;
                r RECORD;
                leaf RECORD;
                body jsonb;
                resolve jsonb;
                rules bigint;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);
                    rules := 0;

                    FOR r IN
                        SELECT id, condition_type, condition_params, auto_resolve_params
                        FROM alert_rules
                        WHERE tenant_id = t.id AND (severity = 'critical' OR allow_through_dnd)
                    LOOP
                        body := r.condition_params;
                        resolve := r.auto_resolve_params;
                        FOR leaf IN
                            WITH RECURSIVE node(in_body, path, kind, payload, quiets) AS (
                                SELECT * FROM (VALUES
                                    (true, ARRAY[]::text[], r.condition_type::text, r.condition_params, false),
                                    (false, ARRAY[r.auto_resolve_params ->> 'type'], r.auto_resolve_params ->> 'type',
                                     r.auto_resolve_params -> (r.auto_resolve_params ->> 'type'), true)) AS root
                                UNION ALL
                                SELECT node.in_body,
                                       node.path || child.step || (child.item ->> 'type'),
                                       child.item ->> 'type',
                                       child.item -> (child.item ->> 'type'),
                                       node.quiets <> (node.kind = 'not')
                                FROM node
                                CROSS JOIN LATERAL (
                                    SELECT ARRAY['conditions', (position - 1)::text], item
                                    FROM jsonb_array_elements(
                                        CASE WHEN node.kind = 'composite'
                                                  AND jsonb_typeof(node.payload -> 'conditions') = 'array'
                                             THEN node.payload -> 'conditions'
                                             ELSE '[]'::jsonb
                                        END) WITH ORDINALITY AS listed(item, position)
                                    UNION ALL
                                    SELECT ARRAY['child'], node.payload -> 'child'
                                    WHERE node.kind IN ('not', 'sustained')
                                ) AS child(step, item)
                                WHERE child.item ->> 'type' IS NOT NULL
                            )
                            SELECT in_body, path
                            FROM node
                            WHERE kind = 'alert_state' AND quiets AND payload ->> 'state' = 'firing'
                        LOOP
                            IF leaf.in_body THEN
                                body := jsonb_set(body, leaf.path || 'state'::text, '"delivered"');
                            ELSE
                                resolve := jsonb_set(resolve, leaf.path || 'state'::text, '"delivered"');
                            END IF;
                        END LOOP;

                        IF body <> r.condition_params THEN
                            UPDATE alert_rules SET condition_params = body, auto_resolve_params = resolve
                            WHERE tenant_id = t.id AND id = r.id;
                            rules := rules + 1;
                        END IF;
                    END LOOP;

                    IF rules > 0 THEN
                        RAISE NOTICE 'Alert rules that now wait for a delivered alert in tenant %: % rows', t.id, rules;
                    END IF;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RewriteSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
