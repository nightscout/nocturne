using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Marks the amounts, rates, times and insulins that a person changed on a connector's record before the row could
    /// remember it, so the next sync does not undo them.
    /// </summary>
    /// <remarks>
    /// The change log names the person's change. A change that the row no longer holds was replaced since, so it is not
    /// marked, and one older than the log is kept is not known. Left out are the kind and unabsorbed insulin of a
    /// bolus, fat and protein, the type of a BG check and all of a device event. The length of a temp basal is judged, not its end, as <c>PersonEdits</c> does. FORCE ROW LEVEL SECURITY hides a tenant's
    /// rows until its tenant is set, and the rows keep <c>sys_updated_at</c>, since nothing a client reads changes.
    /// Running it again changes nothing.
    /// </remarks>
    [NotOverlapSafe("Marks existing rows a person edited. An edit made through a build still serving after this pass leaves a temp basal or a basal injection unmarked, and a later sync can undo it.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets only edited_fields, which is Nocturne's own mark and is on no document. No dose, time or identity column changes.")]
    public partial class MarkEarlierPersonEdits : Migration
    {
        internal const string MarkSql = """
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    UPDATE temp_basals b
                    SET edited_fields = m.fields
                    FROM (
                        SELECT r.id, string_agg(DISTINCT f.name, ',' ORDER BY f.name) AS fields
                        FROM mutation_audit_log a
                        CROSS JOIN LATERAL (SELECT a.changes) p
                        JOIN temp_basals r ON r.id = a.entity_id AND r.tenant_id = t.id
                        CROSS JOIN LATERAL (SELECT CASE WHEN NOT p.changes ? 'Timestamp' THEN r.start_timestamp
                                WHEN p.changes -> 'Timestamp' ->> 'old' ~ '^\d{4}-' THEN (p.changes -> 'Timestamp' ->> 'old')::timestamptz END AS old_at,
                            CASE WHEN NOT p.changes ? 'Timestamp' THEN r.start_timestamp
                                WHEN p.changes -> 'Timestamp' ->> 'new' ~ '^\d{4}-' THEN (p.changes -> 'Timestamp' ->> 'new')::timestamptz END AS new_at) s
                        CROSS JOIN LATERAL (SELECT CASE WHEN NOT p.changes ? 'EndTimestamp' THEN r.end_timestamp
                                WHEN p.changes -> 'EndTimestamp' ->> 'old' ~ '^\d{4}-' THEN (p.changes -> 'EndTimestamp' ->> 'old')::timestamptz END AS old_at,
                            CASE WHEN NOT p.changes ? 'EndTimestamp' THEN r.end_timestamp
                                WHEN p.changes -> 'EndTimestamp' ->> 'new' ~ '^\d{4}-' THEN (p.changes -> 'EndTimestamp' ->> 'new')::timestamptz END AS new_at) e
                        CROSS JOIN LATERAL (VALUES
                            ('EndTimestamp', (p.changes ?| ARRAY['Timestamp', 'EndTimestamp']
                                AND (e.new_at - s.new_at IS NULL) = (r.end_timestamp IS NULL)
                                AND coalesce(abs(extract(epoch FROM (e.new_at - s.new_at) - (r.end_timestamp - r.start_timestamp))), 0) < 1
                                AND ((e.new_at IS NULL) <> (e.old_at IS NULL)
                                    OR abs(extract(epoch FROM (e.new_at - s.new_at) - (e.old_at - s.old_at))) >= 1))),
                            ('Rate', (p.changes ? 'Rate' AND (CASE WHEN jsonb_typeof(p.changes -> 'Rate' -> 'new') = 'number'
                                THEN (p.changes -> 'Rate' ->> 'new')::float8 END) IS NOT DISTINCT FROM r.rate)
                                OR (p.changes ? 'Origin' AND p.changes -> 'Origin' ->> 'new' = r.origin)),
                            ('Timestamp', (p.changes ? 'Timestamp' AND date_trunc('milliseconds', CASE WHEN p.changes -> 'Timestamp' ->> 'new' ~ '^\d{4}-'
                                THEN (p.changes -> 'Timestamp' ->> 'new')::timestamptz END) IS NOT DISTINCT FROM date_trunc('milliseconds', r.start_timestamp)))) f(name, holds)
                        WHERE a.tenant_id = t.id AND a.entity_type = 'TempBasal' AND a.action = 'update'
                          AND a.actor_subject_id IS NOT NULL
                          AND (a.auth_type IN ('SessionCookie', 'RemoteSession', 'PlatformAccess')
                               OR (a.auth_type = 'LegacyJwt' AND a.token_id IS NULL))
                          AND r.deleted_at IS NULL AND r.edited_fields IS NULL AND r.data_source ILIKE '%-connector'
                          AND f.holds
                        GROUP BY r.id) m
                    WHERE b.tenant_id = t.id AND b.id = m.id;

                    UPDATE basal_injections b
                    SET edited_fields = m.fields
                    FROM (
                        SELECT r.id, string_agg(DISTINCT f.name, ',' ORDER BY f.name) AS fields
                        FROM mutation_audit_log a
                        CROSS JOIN LATERAL (SELECT a.changes) p
                        JOIN basal_injections r ON r.id = a.entity_id AND r.tenant_id = t.id
                        CROSS JOIN LATERAL (VALUES
                            ('Timestamp', (p.changes ? 'Timestamp' AND date_trunc('milliseconds', CASE WHEN p.changes -> 'Timestamp' ->> 'new' ~ '^\d{4}-'
                                THEN (p.changes -> 'Timestamp' ->> 'new')::timestamptz END) IS NOT DISTINCT FROM date_trunc('milliseconds', r.timestamp))),
                            ('InsulinContext', (p.changes ? 'InsulinContextJson'
                                    AND substring(p.changes -> 'InsulinContextJson' ->> 'new' FROM '"PatientInsulinId": *"([^"]+)"')
                                        = r.insulin_context ->> 'PatientInsulinId'
                                    AND substring(p.changes -> 'InsulinContextJson' ->> 'old' FROM '"PatientInsulinId": *"([^"]+)"')
                                        IS DISTINCT FROM r.insulin_context ->> 'PatientInsulinId')),
                            ('Notes', (p.changes ? 'Notes' AND coalesce(p.changes -> 'Notes' ->> 'new', '') = coalesce(r.notes, ''))),
                            ('Units', (p.changes ? 'Units' AND (CASE WHEN jsonb_typeof(p.changes -> 'Units' -> 'new') = 'number'
                                THEN (p.changes -> 'Units' ->> 'new')::float8 END) IS NOT DISTINCT FROM r.units))) f(name, holds)
                        WHERE a.tenant_id = t.id AND a.entity_type = 'BasalInjection' AND a.action = 'update'
                          AND a.actor_subject_id IS NOT NULL
                          AND (a.auth_type IN ('SessionCookie', 'RemoteSession', 'PlatformAccess')
                               OR (a.auth_type = 'LegacyJwt' AND a.token_id IS NULL))
                          AND r.deleted_at IS NULL AND r.edited_fields IS NULL AND r.data_source ILIKE '%-connector'
                          AND f.holds
                        GROUP BY r.id) m
                    WHERE b.tenant_id = t.id AND b.id = m.id;

                    UPDATE boluses b
                    SET edited_fields = m.fields
                    FROM (
                        SELECT r.id, string_agg(DISTINCT f.name, ',' ORDER BY f.name) AS fields
                        FROM mutation_audit_log a
                        CROSS JOIN LATERAL (SELECT a.changes) p
                        JOIN boluses r ON r.id = a.entity_id AND r.tenant_id = t.id
                        CROSS JOIN LATERAL (VALUES
                            ('BolusType', (p.changes ? 'BolusType' AND p.changes -> 'BolusType' ->> 'new' = r.bolus_type)),
                            ('Delivered', (p.changes ? 'Delivered' AND (CASE WHEN jsonb_typeof(p.changes -> 'Delivered' -> 'new') = 'number'
                                THEN (p.changes -> 'Delivered' ->> 'new')::float8 END) IS NOT DISTINCT FROM r.delivered)),
                            ('Duration', (p.changes ? 'Duration' AND (CASE WHEN jsonb_typeof(p.changes -> 'Duration' -> 'new') = 'number'
                                THEN (p.changes -> 'Duration' ->> 'new')::float8 END) IS NOT DISTINCT FROM r.duration)),
                            ('ImmediateInsulin', (p.changes ? 'ImmediateInsulin' AND (CASE WHEN jsonb_typeof(p.changes -> 'ImmediateInsulin' -> 'new') = 'number'
                                THEN (p.changes -> 'ImmediateInsulin' ->> 'new')::float8 END) = r.immediate_insulin)),
                            ('InsulinType', ((p.changes ? 'InsulinType' AND p.changes -> 'InsulinType' ->> 'new' IS NOT DISTINCT FROM r.insulin_type
                                    AND r.insulin_context ->> 'PatientInsulinId' IS NULL)
                                OR (p.changes ? 'InsulinContextJson'
                                    AND substring(p.changes -> 'InsulinContextJson' ->> 'new' FROM '"PatientInsulinId": *"([^"]+)"')
                                        = r.insulin_context ->> 'PatientInsulinId'
                                    AND substring(p.changes -> 'InsulinContextJson' ->> 'old' FROM '"PatientInsulinId": *"([^"]+)"')
                                        IS DISTINCT FROM r.insulin_context ->> 'PatientInsulinId'))),
                            ('Programmed', (p.changes ? 'Programmed' AND (CASE WHEN jsonb_typeof(p.changes -> 'Programmed' -> 'new') = 'number'
                                THEN (p.changes -> 'Programmed' ->> 'new')::float8 END) IS NOT DISTINCT FROM r.programmed)),
                            ('Insulin', (p.changes ? 'Insulin' AND (CASE WHEN jsonb_typeof(p.changes -> 'Insulin' -> 'new') = 'number'
                                THEN (p.changes -> 'Insulin' ->> 'new')::float8 END) IS NOT DISTINCT FROM r.insulin)),
                            ('Timestamp', (p.changes ? 'Timestamp' AND date_trunc('milliseconds', CASE WHEN p.changes -> 'Timestamp' ->> 'new' ~ '^\d{4}-'
                                THEN (p.changes -> 'Timestamp' ->> 'new')::timestamptz END) IS NOT DISTINCT FROM date_trunc('milliseconds', r.timestamp)))) f(name, holds)
                        WHERE a.tenant_id = t.id AND a.entity_type = 'Bolus' AND a.action = 'update'
                          AND a.actor_subject_id IS NOT NULL
                          AND (a.auth_type IN ('SessionCookie', 'RemoteSession', 'PlatformAccess')
                               OR (a.auth_type = 'LegacyJwt' AND a.token_id IS NULL))
                          AND r.deleted_at IS NULL AND r.edited_fields IS NULL AND r.data_source ILIKE '%-connector'
                          AND f.holds
                        GROUP BY r.id) m
                    WHERE b.tenant_id = t.id AND b.id = m.id;

                    UPDATE carb_intakes b
                    SET edited_fields = m.fields
                    FROM (
                        SELECT r.id, string_agg(DISTINCT f.name, ',' ORDER BY f.name) AS fields
                        FROM mutation_audit_log a
                        CROSS JOIN LATERAL (SELECT a.changes) p
                        JOIN carb_intakes r ON r.id = a.entity_id AND r.tenant_id = t.id
                        CROSS JOIN LATERAL (VALUES
                            ('AbsorptionTime', (p.changes ? 'AbsorptionTime' AND (CASE WHEN jsonb_typeof(p.changes -> 'AbsorptionTime' -> 'new') = 'number'
                                THEN (p.changes -> 'AbsorptionTime' ->> 'new')::float8 END) IS NOT DISTINCT FROM r.absorption_time)),
                            ('CarbTime', (p.changes ? 'CarbTime' AND (CASE WHEN jsonb_typeof(p.changes -> 'CarbTime' -> 'new') = 'number'
                                THEN (p.changes -> 'CarbTime' ->> 'new')::float8 END) IS NOT DISTINCT FROM r.carb_time)),
                            ('Carbs', (p.changes ? 'Carbs' AND (CASE WHEN jsonb_typeof(p.changes -> 'Carbs' -> 'new') = 'number'
                                THEN (p.changes -> 'Carbs' ->> 'new')::float8 END) IS NOT DISTINCT FROM r.carbs)),
                            ('Timestamp', (p.changes ? 'Timestamp' AND date_trunc('milliseconds', CASE WHEN p.changes -> 'Timestamp' ->> 'new' ~ '^\d{4}-'
                                THEN (p.changes -> 'Timestamp' ->> 'new')::timestamptz END) IS NOT DISTINCT FROM date_trunc('milliseconds', r.timestamp)))) f(name, holds)
                        WHERE a.tenant_id = t.id AND a.entity_type = 'CarbIntake' AND a.action = 'update'
                          AND a.actor_subject_id IS NOT NULL
                          AND (a.auth_type IN ('SessionCookie', 'RemoteSession', 'PlatformAccess')
                               OR (a.auth_type = 'LegacyJwt' AND a.token_id IS NULL))
                          AND r.deleted_at IS NULL AND r.edited_fields IS NULL AND r.data_source ILIKE '%-connector'
                          AND f.holds
                        GROUP BY r.id) m
                    WHERE b.tenant_id = t.id AND b.id = m.id;

                    UPDATE bg_checks b
                    SET edited_fields = m.fields
                    FROM (
                        SELECT r.id, string_agg(DISTINCT f.name, ',' ORDER BY f.name) AS fields
                        FROM mutation_audit_log a
                        CROSS JOIN LATERAL (SELECT a.changes) p
                        JOIN bg_checks r ON r.id = a.entity_id AND r.tenant_id = t.id
                        CROSS JOIN LATERAL (VALUES
                            ('Glucose', (p.changes ? 'Glucose' AND (CASE WHEN jsonb_typeof(p.changes -> 'Glucose' -> 'new') = 'number'
                                THEN (p.changes -> 'Glucose' ->> 'new')::float8 END) IS NOT DISTINCT FROM r.glucose)),
                            ('Timestamp', (p.changes ? 'Timestamp' AND date_trunc('milliseconds', CASE WHEN p.changes -> 'Timestamp' ->> 'new' ~ '^\d{4}-'
                                THEN (p.changes -> 'Timestamp' ->> 'new')::timestamptz END) IS NOT DISTINCT FROM date_trunc('milliseconds', r.timestamp)))) f(name, holds)
                        WHERE a.tenant_id = t.id AND a.entity_type = 'BGCheck' AND a.action = 'update'
                          AND a.actor_subject_id IS NOT NULL
                          AND (a.auth_type IN ('SessionCookie', 'RemoteSession', 'PlatformAccess')
                               OR (a.auth_type = 'LegacyJwt' AND a.token_id IS NULL))
                          AND r.deleted_at IS NULL AND r.edited_fields IS NULL AND r.data_source ILIKE '%-connector'
                          AND f.holds
                        GROUP BY r.id) m
                    WHERE b.tenant_id = t.id AND b.id = m.id;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(MarkSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
