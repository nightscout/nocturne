using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Converts to mg/dL the targets and sensitivities the Glooko connector stored in mmol/L under a <c>mg/dL</c> label,
    /// and those of the copies a person made of them in Nocturne. The values come out as <c>ProfileDecomposer</c>
    /// stores them for a mmol/L account, and a document converted whole gets that account's label.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A target is in mmol/L when each of its values is from 0.5 to 22.2 or 0 (not set, and left 0): no mg/dL target is
    /// that low. A sensitivity in that band can be a mg/dL one, so its unit is proven by such a target of its document,
    /// which Glooko sends in one unit. A copy is one version entered in Nocturne, of a tenant that has Glooko settings,
    /// and its sensitivity must also be the one of a converted or synced Glooko document, since a person can have typed
    /// another. One that equals a sensitivity a person corrected, or said is mg/dL, is never converted.
    /// </para>
    /// <para>
    /// A document, or all versions of a copy, is converted only when nothing in it is in doubt. A right target beside a
    /// sensitivity that is still 18 times too low looks right, and an app that refused the wrong target takes both.
    /// Only values that are right stay behind in converted settings: those a person corrected that can be mg/dL ones,
    /// and in a copy those over the highest mmol/L ones. In doubt is all else.
    /// </para>
    /// <para>
    /// The audit log reaches back only so far, and the import changes the rows it wrote without a record. So a
    /// sensitivity changed with no record of it is in doubt only when a person can have typed a value of it: when any is
    /// 9 mg/dL or more. One such value is enough, since a person can have corrected some blocks and not the others. A
    /// copy follows the same rule, because the value alone decides it.
    /// </para>
    /// <para>
    /// The audit log records the old and the new values, and a value that is the result of a recorded change is not
    /// converted, so running it again changes nothing. <c>Down</c> puts the old values back in the settings that still
    /// hold all the new ones. The converted rows carry no mark of a correction, so a sync goes on to change them.
    /// </para>
    /// <para>
    /// It commits after each tenant. With statistics older than a long tenant's rows the planner expects a few and
    /// would compare every row with every other, hence no nested loops, and no JIT for the few that stay.
    /// </para>
    /// </remarks>
    [NotOverlapSafe("Rewrites existing sensitivity_schedules, target_range_schedules and therapy_settings rows. A build older than the one that reads the unit of a Glooko account writes mmol/L values labelled mg/dL over them with its next sync, and this migration does not revisit the rows it writes meanwhile: the next sync of this build corrects those Glooko still sends.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Rewrites the glucose targets, the sensitivities and the units label of Glooko connector profiles, and the targets and sensitivities of profiles entered in Nocturne. A connector publishes its profiles as live writes, so write-back may have sent the former as Nightscout profile documents, and upstream keeps the values it was sent until the profile changes again. A profile entered in Nocturne has no legacy id and is not sent. None of insulin, carbs, time, duration or rate, and no identity column, is written.")]
    public partial class ConvertGlookoMmolProfiles : Migration
    {
        internal const string Endpoint = "migration:convert-glooko-mmol-profiles";

        private const string Factor = "18.0182";

        private const string Glooko = "glooko-connector";

        private const string Copy = "manual";

        private const string HighestMmolTarget = "22.2";

        /// <summary>The highest sensitivity a pump takes, 600 mg/dL per unit, in mmol/L.</summary>
        private const string HighestMmolSensitivity = "33.3";

        /// <summary>The lowest values this takes for mg/dL ones when a person wrote them.</summary>
        private const string LowestTarget = "22.3", LowestSensitivity = "9";

        private static string Ours(string row) =>
            $"""
            {row}.tenant_id = t.id AND {row}.deleted_at IS NULL
                          AND ({row}.data_source = '{Glooko}' AND {row}.legacy_id LIKE '%:%'
                               OR {row}.data_source = '{Copy}' AND {row}.legacy_id IS NULL AND {row}.correlation_id IS NOT NULL)
            """;

        private static string Keys(string row) =>
            $"""
            {row}.id, {row}.data_source = '{Copy}' AS copied, {row}.profile_name,
                               CASE WHEN {row}.data_source = '{Copy}' THEN {row}.correlation_id || ':' || {row}.profile_name
                                    ELSE split_part({row}.legacy_id, ':', 1) END AS document,
                               CASE WHEN {row}.data_source = '{Copy}' THEN {row}.correlation_id || ':' || {row}.profile_name
                                    ELSE {row}.legacy_id END AS store
            """;

        /// <summary>
        /// The schedules of one table. <c>given</c>: a value is not 0. <c>mmol</c>: one is from 0.5 to 22.2, and every
        /// other one is too or is 0. <c>over</c>: every one is over what the kind can be in mmol/L, or is 0.
        /// <c>fits</c>: every one can be a mg/dL value or is 0, and they are not on both sides of 22.2, as after a
        /// correction of only some blocks. <c>some_fit</c>: one is high enough for a mg/dL value.
        /// </summary>
        private static string Schedules(string kind, string table, string highest, string lowest, string import, params string[] fields) =>
            $"""
            SELECT {Keys("r")},
                               '{kind}' AS kind, r.entries_json AS entries, n.given, n.mmol AND {import} AS mmol, n.over, n.fits, n.some_fit, n.held, n.converted,
                               coalesce(r.additional_properties ? 'correctedHere', false) OR coalesce(a.settled, false) AS settled,
                               a.entity_id IS NULL AND r.sys_updated_at > r.sys_created_at + interval '1 minute' AS unrecorded
                        FROM {table} r
                        CROSS JOIN LATERAL (
                            SELECT coalesce(bool_or(x.v IS DISTINCT FROM 0), false) AS given,
                                   coalesce(bool_or(x.v BETWEEN 0.5 AND 22.2)
                                            AND bool_and(coalesce(x.v = 0 OR x.v BETWEEN 0.5 AND 22.2, false)), false) AS mmol,
                                   coalesce(bool_and(coalesce(x.v = 0 OR x.v > {highest}, false)), false) AS over,
                                   coalesce(bool_and(coalesce(x.v = 0 OR x.v >= {lowest}, false))
                                            AND NOT (bool_or(x.v BETWEEN 0.5 AND 22.2) AND bool_or(x.v > 22.2)), false) AS fits,
                                   coalesce(bool_or(x.v >= {lowest}), false) AS some_fit,
                                   array_agg(DISTINCT x.v ORDER BY x.v) FILTER (WHERE x.v <> 0) AS held,
                                   array_agg(DISTINCT round(x.v * {Factor}) ORDER BY round(x.v * {Factor})) FILTER (WHERE x.v <> 0) AS converted
                            FROM jsonb_array_elements(CASE WHEN jsonb_typeof(r.entries_json) = 'array' THEN r.entries_json ELSE '[]' END) e
                            CROSS JOIN LATERAL (VALUES {string.Join(", ", fields.Select(field => $"(e->'{field}')"))}) f(j)
                            CROSS JOIN LATERAL (SELECT CASE WHEN jsonb_typeof(f.j) = 'number' THEN f.j::numeric END AS v) x) n
                        LEFT JOIN (
                            SELECT m.entity_id,
                                   bool_or(CASE WHEN pg_input_is_valid(m.changes->'EntriesJson'->>'new', 'jsonb')
                                                THEN (m.changes->'EntriesJson'->>'new')::jsonb = o.entries_json END) AS settled
                            FROM mutation_audit_log m
                            JOIN {table} o ON o.tenant_id = t.id AND o.id = m.entity_id
                            WHERE m.tenant_id = t.id AND m.entity_type = '{kind}' AND m.action = 'update' AND m.changes ? 'EntriesJson'
                            GROUP BY m.entity_id) a ON a.entity_id = r.id
                        WHERE {Ours("r")}
            """;

        private static string Converted(string entries, params string[] fields) =>
            $"""
            (SELECT jsonb_agg(e || jsonb_build_object({string.Join(", ", fields.Select(field => $"'{field}', round((e->'{field}')::numeric * {Factor})"))}) ORDER BY o)
                                              FROM jsonb_array_elements({entries}) WITH ORDINALITY x(e, o))
            """;

        /// <remarks>
        /// The rows are locked before they are read, so a sync of an older build that is writing them ends first, and one
        /// that comes later writes over what this wrote. The rows of one document share a trace id in the audit log.
        /// </remarks>
        internal static readonly string ConvertSql = $$"""
            DO $$
            DECLARE
                t RECORD;
                converted_at timestamptz;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);
                    PERFORM set_config('enable_nestloop', 'off', true);
                    PERFORM set_config('jit', 'off', true);

                    CONTINUE WHEN NOT EXISTS (
                        SELECT 1 FROM therapy_settings s WHERE s.tenant_id = t.id AND s.data_source = '{{Glooko}}');

                    PERFORM 1 FROM therapy_settings r WHERE {{Ours("r")}} FOR UPDATE;
                    PERFORM 1 FROM sensitivity_schedules r WHERE {{Ours("r")}} FOR UPDATE;
                    PERFORM 1 FROM target_range_schedules r WHERE {{Ours("r")}} FOR UPDATE;
                    converted_at := date_trunc('milliseconds', clock_timestamp());

                    WITH owners AS MATERIALIZED (
                        SELECT o.*, bool_and(o.mgdl) OVER (PARTITION BY o.document) AS labelled
                        FROM (
                            SELECT {{Keys("s")}}, s.units,
                                   coalesce(s.units, '') = 'mg/dL' AS mgdl,
                                   coalesce(s.additional_properties->>'isfIsMgdl', '') = 'true' AS isf_is_mgdl
                            FROM therapy_settings s
                            WHERE {{Ours("s")}}) o
                    ),
                    schedules AS MATERIALIZED (
                        SELECT r.*, coalesce(s.mgdl, false) AS mgdl, coalesce(s.mmoll, false) AS mmoll, coalesce(s.isf_is_mgdl, false) AS isf_is_mgdl
                        FROM (
                        {{Schedules(
                            "TargetRangeSchedule", "target_range_schedules", HighestMmolTarget, LowestTarget,
                            "NOT jsonb_path_exists(r.entries_json, '$[*] ? (@.VeryLow != null || @.TightLow != null || @.TightHigh != null || @.VeryHigh != null)')",
                            "Low", "High")}}
                        UNION ALL
                        {{Schedules("SensitivitySchedule", "sensitivity_schedules", HighestMmolSensitivity, LowestSensitivity, "true", "Value")}}) r
                        LEFT JOIN (
                            SELECT store, bool_and(labelled) AS mgdl, bool_and(units = 'mmol/L') AS mmoll, bool_or(isf_is_mgdl) AS isf_is_mgdl
                            FROM owners
                            GROUP BY store) s ON s.store = r.store
                    ),
                    related AS MATERIALIZED (
                        SELECT s.*,
                               bool_or(s.kind = 'TargetRangeSchedule' AND s.mmol AND s.mgdl AND NOT s.settled)
                                   OVER (PARTITION BY s.document) AS proof,
                               bool_or(s.kind = 'TargetRangeSchedule' AND s.given AND s.settled)
                                   OVER (PARTITION BY s.store) AS target_settled
                        FROM schedules s
                    ),
                    judged AS MATERIALIZED (
                        SELECT r.*,
                               mmol AND mgdl AND NOT settled
                               AND (kind = 'TargetRangeSchedule'
                                    OR proof AND NOT target_settled AND NOT (unrecorded AND some_fit)
                                       AND held NOT IN (SELECT held FROM related WHERE (isf_is_mgdl OR settled AND fits) AND kind = 'SensitivitySchedule' AND held IS NOT NULL)) AS wrong,
                               fits AND (settled OR copied AND over) AS is_right
                        FROM related r
                        WHERE given
                    ),
                    glooko AS MATERIALIZED (
                        SELECT j.*, wrong AND NOT bool_or(NOT wrong AND NOT is_right) OVER (PARTITION BY document) AS proven
                        FROM judged j
                        WHERE NOT copied
                    ),
                    copies AS (
                        SELECT c.*, known AND NOT bool_or(NOT known AND NOT is_right) OVER (PARTITION BY profile_name) AS proven
                        FROM (
                            SELECT j.*,
                                   wrong AND (kind = 'TargetRangeSchedule'
                                              OR held IN (SELECT held FROM glooko WHERE proven AND kind = 'SensitivitySchedule')
                                              OR converted IN (SELECT held FROM glooko WHERE mmoll AND NOT settled AND kind = 'SensitivitySchedule' AND held IS NOT NULL)) AS known
                            FROM judged j
                            WHERE copied) c
                    ),
                    decided AS MATERIALIZED (
                        SELECT kind, id, copied, document, entries, proven FROM glooko
                        UNION ALL
                        SELECT kind, id, copied, document, entries, proven FROM copies
                    ),
                    target_range AS (
                        UPDATE target_range_schedules r
                        SET entries_json = {{Converted("r.entries_json", "Low", "High")}},
                            sys_updated_at = converted_at
                        FROM decided j
                        WHERE j.proven AND j.kind = 'TargetRangeSchedule' AND r.tenant_id = t.id AND r.id = j.id
                        RETURNING j.kind, r.id, j.document, 'EntriesJson' AS property, j.entries::text AS was, r.entries_json::text AS now
                    ),
                    sensitivity AS (
                        UPDATE sensitivity_schedules r
                        SET entries_json = {{Converted("r.entries_json", "Value")}},
                            sys_updated_at = converted_at
                        FROM decided j
                        WHERE j.proven AND j.kind = 'SensitivitySchedule' AND r.tenant_id = t.id AND r.id = j.id
                        RETURNING j.kind, r.id, j.document, 'EntriesJson' AS property, j.entries::text AS was, r.entries_json::text AS now
                    ),
                    settings AS (
                        UPDATE therapy_settings r
                        SET units = 'mmol/L', sys_updated_at = converted_at
                        FROM owners o
                        JOIN (SELECT document FROM decided WHERE NOT copied GROUP BY document HAVING bool_and(proven)) w ON w.document = o.document
                        WHERE NOT o.copied AND r.tenant_id = t.id AND r.id = o.id
                        RETURNING 'TherapySettings' AS kind, r.id, o.document, 'Units' AS property, o.units::text AS was, r.units::text AS now
                    )
                    INSERT INTO mutation_audit_log
                      (id, tenant_id, entity_type, entity_id, action, changes, auth_type, correlation_id, endpoint, created_at)
                    SELECT {{AddJobLedger.UuidV7}}, t.id, c.kind, c.id, 'update',
                           jsonb_build_object(c.property, jsonb_build_object('old', c.was, 'new', c.now)),
                           'system', md5(t.id || c.document || converted_at)::uuid::text, '{{Endpoint}}', converted_at
                    FROM (SELECT * FROM target_range UNION ALL SELECT * FROM sensitivity UNION ALL SELECT * FROM settings) c;

                    COMMIT;
                END LOOP;
            END $$;
            """;

        internal static readonly string UndoSql = $$"""
            DO $$
            DECLARE
                t RECORD;
                undone_at timestamptz;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);
                    PERFORM set_config('enable_nestloop', 'off', true);
                    PERFORM set_config('jit', 'off', true);
                    undone_at := date_trunc('milliseconds', clock_timestamp());

                    WITH recorded AS MATERIALIZED (
                        SELECT DISTINCT ON (m.entity_id) m.entity_id AS id, m.entity_type AS kind, m.correlation_id AS document,
                               m.changes->'EntriesJson'->>'old' AS entries_was, m.changes->'EntriesJson'->>'new' AS entries_now,
                               m.changes->'Units'->>'old' AS units_was, m.changes->'Units'->>'new' AS units_now
                        FROM mutation_audit_log m
                        WHERE m.tenant_id = t.id AND m.endpoint = '{{Endpoint}}'
                        ORDER BY m.entity_id, m.created_at DESC
                    ),
                    held AS (
                        SELECT id, entries_json, NULL AS units FROM target_range_schedules WHERE tenant_id = t.id
                        UNION ALL
                        SELECT id, entries_json, NULL FROM sensitivity_schedules WHERE tenant_id = t.id
                        UNION ALL
                        SELECT id, NULL, units FROM therapy_settings WHERE tenant_id = t.id
                    ),
                    undone AS MATERIALIZED (
                        SELECT r.*, bool_and(coalesce(CASE WHEN r.kind = 'TherapySettings' THEN h.units = r.units_now
                                                           ELSE h.entries_json = r.entries_now::jsonb END, false))
                                        OVER (PARTITION BY r.document) AS whole
                        FROM recorded r
                        LEFT JOIN held h ON h.id = r.id
                    ),
                    target_range AS (
                        UPDATE target_range_schedules r SET entries_json = u.entries_was::jsonb, sys_updated_at = undone_at
                        FROM undone u WHERE u.whole AND u.kind = 'TargetRangeSchedule' AND r.tenant_id = t.id AND r.id = u.id
                    ),
                    sensitivity AS (
                        UPDATE sensitivity_schedules r SET entries_json = u.entries_was::jsonb, sys_updated_at = undone_at
                        FROM undone u WHERE u.whole AND u.kind = 'SensitivitySchedule' AND r.tenant_id = t.id AND r.id = u.id
                    )
                    UPDATE therapy_settings r SET units = u.units_was, sys_updated_at = undone_at
                    FROM undone u WHERE u.whole AND u.kind = 'TherapySettings' AND r.tenant_id = t.id AND r.id = u.id;

                    COMMIT;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ConvertSql, suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(UndoSql, suppressTransaction: true);
        }
    }
}
