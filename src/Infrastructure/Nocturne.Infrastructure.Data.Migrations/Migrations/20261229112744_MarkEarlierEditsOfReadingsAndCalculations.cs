using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Extensions;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Marks the fields that a person changed on a connector's meter reading, calibration or bolus calculation before the
    /// tables kept the names of such fields (<see cref="PersonEdits"/>). Until then the audit log alone said so.
    /// </summary>
    /// <remarks>By the rules of <see cref="MarkEarlierEditsOfReadingsAndSpans"/>. Running it again changes nothing.</remarks>
    [NotOverlapSafe("Marks existing rows a person edited. An edit made through a build still serving after this pass leaves a record unmarked, and a later write of its source can undo it.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets edited_fields on the meter readings, calibrations and bolus calculations of connectors, which names the fields a person changed. No field that upstream holds changes.")]
    public partial class MarkEarlierEditsOfReadingsAndCalculations : Migration
    {
        internal const string MarkSql = """
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    UPDATE meter_glucose b
                    SET edited_fields = m.fields
                    FROM (
                        SELECT r.id, string_agg(DISTINCT f.name COLLATE "C", ',' ORDER BY f.name COLLATE "C") AS fields
                        FROM mutation_audit_log a
                        CROSS JOIN LATERAL (SELECT a.changes) p
                        JOIN meter_glucose r ON r.id = a.entity_id AND r.tenant_id = t.id
                        CROSS JOIN LATERAL (VALUES
                            ('Mgdl', (p.changes ? 'Mgdl' AND (CASE WHEN jsonb_typeof(p.changes -> 'Mgdl' -> 'new') = 'number'
                                THEN (p.changes -> 'Mgdl' ->> 'new')::float8 END) = r.mgdl)),
                            ('Timestamp', (p.changes ? 'Timestamp' AND date_trunc('milliseconds', CASE WHEN p.changes -> 'Timestamp' ->> 'new' ~ '^\d{4}-' THEN (p.changes -> 'Timestamp' ->> 'new')::timestamptz END)
                                = date_trunc('milliseconds', r."timestamp")))) f(name, holds)
                        WHERE a.tenant_id = t.id AND a.entity_type = 'MeterGlucose' AND a.action = 'update'
                          AND a.actor_subject_id IS NOT NULL
                          AND (a.auth_type IN ('SessionCookie', 'RemoteSession', 'PlatformAccess')
                               OR (a.auth_type = 'LegacyJwt' AND a.token_id IS NULL))
                          AND r.deleted_at IS NULL AND r.edited_fields IS NULL AND r.data_source ILIKE '%-connector'
                          AND f.holds
                        GROUP BY r.id) m
                    WHERE b.tenant_id = t.id AND b.id = m.id;

                    UPDATE calibrations b
                    SET edited_fields = m.fields
                    FROM (
                        SELECT r.id, string_agg(DISTINCT f.name COLLATE "C", ',' ORDER BY f.name COLLATE "C") AS fields
                        FROM mutation_audit_log a
                        CROSS JOIN LATERAL (SELECT a.changes) p
                        JOIN calibrations r ON r.id = a.entity_id AND r.tenant_id = t.id
                        CROSS JOIN LATERAL (VALUES
                            ('Slope', (p.changes ? 'Slope' AND (CASE WHEN jsonb_typeof(p.changes -> 'Slope' -> 'new') = 'number'
                                THEN (p.changes -> 'Slope' ->> 'new')::float8 END) = r.slope)
                                OR (p.changes ? 'Intercept' AND (CASE WHEN jsonb_typeof(p.changes -> 'Intercept' -> 'new') = 'number'
                                THEN (p.changes -> 'Intercept' ->> 'new')::float8 END) = r.intercept)
                                OR (p.changes ? 'Scale' AND (CASE WHEN jsonb_typeof(p.changes -> 'Scale' -> 'new') = 'number'
                                THEN (p.changes -> 'Scale' ->> 'new')::float8 END) = r.scale)),
                            ('Timestamp', (p.changes ? 'Timestamp' AND date_trunc('milliseconds', CASE WHEN p.changes -> 'Timestamp' ->> 'new' ~ '^\d{4}-' THEN (p.changes -> 'Timestamp' ->> 'new')::timestamptz END)
                                = date_trunc('milliseconds', r."timestamp")))) f(name, holds)
                        WHERE a.tenant_id = t.id AND a.entity_type = 'Calibration' AND a.action = 'update'
                          AND a.actor_subject_id IS NOT NULL
                          AND (a.auth_type IN ('SessionCookie', 'RemoteSession', 'PlatformAccess')
                               OR (a.auth_type = 'LegacyJwt' AND a.token_id IS NULL))
                          AND r.deleted_at IS NULL AND r.edited_fields IS NULL AND r.data_source ILIKE '%-connector'
                          AND f.holds
                        GROUP BY r.id) m
                    WHERE b.tenant_id = t.id AND b.id = m.id;

                    UPDATE bolus_calculations b
                    SET edited_fields = m.fields
                    FROM (
                        SELECT r.id, string_agg(DISTINCT f.name COLLATE "C", ',' ORDER BY f.name COLLATE "C") AS fields
                        FROM mutation_audit_log a
                        CROSS JOIN LATERAL (SELECT a.changes) p
                        JOIN bolus_calculations r ON r.id = a.entity_id AND r.tenant_id = t.id
                        CROSS JOIN LATERAL (VALUES
                            ('BloodGlucoseInput', (p.changes ? 'BloodGlucoseInput' AND (CASE WHEN jsonb_typeof(p.changes -> 'BloodGlucoseInput' -> 'new') = 'number'
                                THEN (p.changes -> 'BloodGlucoseInput' ->> 'new')::float8 END) = r.blood_glucose_input)
                                OR (p.changes ? 'BloodGlucoseInputSource' AND p.changes -> 'BloodGlucoseInputSource' ->> 'new' = r.blood_glucose_input_source)),
                            ('CalculationType', (p.changes ? 'CalculationType' AND p.changes -> 'CalculationType' ->> 'new' = r.calculation_type)),
                            ('CarbInput', (p.changes ? 'CarbInput' AND (CASE WHEN jsonb_typeof(p.changes -> 'CarbInput' -> 'new') = 'number'
                                THEN (p.changes -> 'CarbInput' ->> 'new')::float8 END) = r.carb_input)),
                            ('CarbRatio', (p.changes ? 'CarbRatio' AND (CASE WHEN jsonb_typeof(p.changes -> 'CarbRatio' -> 'new') = 'number'
                                THEN (p.changes -> 'CarbRatio' ->> 'new')::float8 END) = r.carb_ratio)),
                            ('EnteredInsulin', (p.changes ? 'EnteredInsulin' AND (CASE WHEN jsonb_typeof(p.changes -> 'EnteredInsulin' -> 'new') = 'number'
                                THEN (p.changes -> 'EnteredInsulin' ->> 'new')::float8 END) = r.entered_insulin)),
                            ('InsulinOnBoard', (p.changes ? 'InsulinOnBoard' AND (CASE WHEN jsonb_typeof(p.changes -> 'InsulinOnBoard' -> 'new') = 'number'
                                THEN (p.changes -> 'InsulinOnBoard' ->> 'new')::float8 END) = r.insulin_on_board)),
                            ('InsulinProgrammed', (p.changes ? 'InsulinProgrammed' AND (CASE WHEN jsonb_typeof(p.changes -> 'InsulinProgrammed' -> 'new') = 'number'
                                THEN (p.changes -> 'InsulinProgrammed' ->> 'new')::float8 END) = r.insulin_programmed)),
                            ('InsulinRecommendation', (p.changes ? 'InsulinRecommendation' AND (CASE WHEN jsonb_typeof(p.changes -> 'InsulinRecommendation' -> 'new') = 'number'
                                THEN (p.changes -> 'InsulinRecommendation' ->> 'new')::float8 END) = r.insulin_recommendation)
                                OR (p.changes ? 'InsulinRecommendationForCorrection' AND (CASE WHEN jsonb_typeof(p.changes -> 'InsulinRecommendationForCorrection' -> 'new') = 'number'
                                THEN (p.changes -> 'InsulinRecommendationForCorrection' ->> 'new')::float8 END) = r.insulin_recommendation_for_correction)
                                OR (p.changes ? 'InsulinRecommendationForCarbs' AND (CASE WHEN jsonb_typeof(p.changes -> 'InsulinRecommendationForCarbs' -> 'new') = 'number'
                                THEN (p.changes -> 'InsulinRecommendationForCarbs' ->> 'new')::float8 END) = r.insulin_recommendation_for_carbs)),
                            ('PreBolus', (p.changes ? 'PreBolus' AND (CASE WHEN jsonb_typeof(p.changes -> 'PreBolus' -> 'new') = 'number'
                                THEN (p.changes -> 'PreBolus' ->> 'new')::float8 END) = r.pre_bolus)),
                            ('SplitNow', (p.changes ? 'SplitNow' AND (CASE WHEN jsonb_typeof(p.changes -> 'SplitNow' -> 'new') = 'number'
                                THEN (p.changes -> 'SplitNow' ->> 'new')::float8 END) = r.split_now)
                                OR (p.changes ? 'SplitExt' AND (CASE WHEN jsonb_typeof(p.changes -> 'SplitExt' -> 'new') = 'number'
                                THEN (p.changes -> 'SplitExt' ->> 'new')::float8 END) = r.split_ext)),
                            ('Timestamp', (p.changes ? 'Timestamp' AND date_trunc('milliseconds', CASE WHEN p.changes -> 'Timestamp' ->> 'new' ~ '^\d{4}-' THEN (p.changes -> 'Timestamp' ->> 'new')::timestamptz END)
                                = date_trunc('milliseconds', r."timestamp")))) f(name, holds)
                        WHERE a.tenant_id = t.id AND a.entity_type = 'BolusCalculation' AND a.action = 'update'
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
