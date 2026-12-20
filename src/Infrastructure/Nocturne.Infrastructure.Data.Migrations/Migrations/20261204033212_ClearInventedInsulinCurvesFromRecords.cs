using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Clears the insulin action time an earlier release invented on dose records and on the insulins
    /// the Glooko connector created, which <c>RetireInventedGlookoInsulinCurves</c> left in place. A
    /// record's own <c>Dia</c> or <c>Peak</c> outranks the profile for insulin on board, so each is set
    /// to 0, which every reader takes as unset. No other key of the record's context changes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Three rules, run per tenant in this order, since FORCE ROW LEVEL SECURITY hides a tenant's rows
    /// from the migrator until its tenant is set:
    /// </para>
    /// <list type="number">
    /// <item><see cref="FallbackInsulins"/>: insulins the connector created from a name the catalogue
    /// did not hold, by taking its first word and the longest catalogue id whose name contains it, so
    /// "Insulin Lispro" became NovoRapid U10. Only rows where that fallback provably ran are taken, with
    /// the creation markers <c>RetireInventedGlookoInsulinCurves</c> uses. The records that name one and
    /// still hold its values (<see cref="HoldsAFallbackInsulinsValues"/>) are cleared in the same
    /// statement, before the row loses the formulation they are matched by. The row keeps its name and
    /// takes the shape that migration leaves: no formulation, no action time, not primary.</item>
    /// <item><see cref="GlookoRecordWithTheInventedBolusCurve"/> and
    /// <see cref="GlookoRecordWithTheInventedBasalCurve"/>: Glooko records that hold the curve the
    /// mapper gave every name it could not match, Humalog's on a bolus and Lantus's on an injection.
    /// A record whose name is a catalogue insulin with that same curve, by name or brand alias, keeps
    /// it, and so does one naming an insulin linked to a formulation, which the publisher may have
    /// copied it from.</item>
    /// <item><see cref="CopiedFromARetiredInsulin"/>: records of other sources that copied the invented
    /// curve from such an insulin while it was primary. They name it, by id and name, and it now holds
    /// the shape the repair leaves and no person has edited it.</item>
    /// </list>
    /// <para>
    /// The name and alias lists, and the catalogue, are frozen as they were when this was written.
    /// Running it again changes nothing: a cleared record no longer holds the curve, and a repaired
    /// insulin no longer has a formulation.
    /// </para>
    /// </remarks>
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets the Dia and Peak of insulin_context to 0 on the boluses, basal injections and temp basals an earlier release gave an invented curve, and clears the matching insulins. The insulin amount, time, duration and rate are untouched, and no identity column.")]
    public partial class ClearInventedInsulinCurvesFromRecords : Migration
    {
        internal static readonly string[] BolusCurveNames =
            ["Humalog (Insulin Lispro)", "Admelog (Insulin Lispro)", "NovoRapid (Insulin Aspart)", "Apidra (Insulin Glulisine)"];

        internal static readonly string[] BolusCurveAliases = ["Liprolog", "NovoLog"];

        internal static readonly string[] BasalCurveNames = ["Lantus (Insulin Glargine)"];

        internal static readonly string[] BasalCurveAliases = ["Basaglar", "Abasaglar", "Semglee", "Rezvoglar"];

        private const string BolusCurve = """'{"Dia": 4.0, "Peak": 75, "Curve": "rapid-acting", "Concentration": 100}'::jsonb""";

        private const string BasalCurve = """'{"Dia": 24.0, "Peak": 480, "Curve": "bilinear", "Concentration": 100}'::jsonb""";

        private const string Cleared = "jsonb_set(jsonb_set(r.insulin_context, '{Dia}', '0'), '{Peak}', '0')";

        private const string Catalogue = """
            catalogue (id, name, category, dia, peak, curve, concentration) AS (
                VALUES
                    ('humalog', 'Humalog (Insulin Lispro)', 'RapidActing', 4.0, 75, 'rapid-acting', 100),
                    ('humalog-u200', 'Humalog U200 (Insulin Lispro)', 'RapidActing', 4.0, 75, 'rapid-acting', 200),
                    ('admelog', 'Admelog (Insulin Lispro)', 'RapidActing', 4.0, 75, 'rapid-acting', 100),
                    ('novorapid', 'NovoRapid (Insulin Aspart)', 'RapidActing', 4.0, 75, 'rapid-acting', 100),
                    ('apidra', 'Apidra (Insulin Glulisine)', 'RapidActing', 4.0, 75, 'rapid-acting', 100),
                    ('fiasp', 'Fiasp (Faster Aspart)', 'RapidActing', 3.5, 55, 'ultra-rapid', 100),
                    ('lyumjev', 'Lyumjev (URLi Lispro)', 'RapidActing', 3.5, 55, 'ultra-rapid', 100),
                    ('lyumjev-u200', 'Lyumjev U200 (URLi Lispro)', 'RapidActing', 3.5, 55, 'ultra-rapid', 200),
                    ('humalog-u10', 'Humalog U10 (Insulin Lispro)', 'RapidActing', 4.0, 75, 'rapid-acting', 10),
                    ('humalog-u40', 'Humalog U40 (Insulin Lispro)', 'RapidActing', 4.0, 75, 'rapid-acting', 40),
                    ('humalog-u50', 'Humalog U50 (Insulin Lispro)', 'RapidActing', 4.0, 75, 'rapid-acting', 50),
                    ('novorapid-u10', 'NovoRapid U10 (Insulin Aspart)', 'RapidActing', 4.0, 75, 'rapid-acting', 10),
                    ('novorapid-u40', 'NovoRapid U40 (Insulin Aspart)', 'RapidActing', 4.0, 75, 'rapid-acting', 40),
                    ('novorapid-u50', 'NovoRapid U50 (Insulin Aspart)', 'RapidActing', 4.0, 75, 'rapid-acting', 50),
                    ('fiasp-u10', 'Fiasp U10 (Faster Aspart)', 'RapidActing', 3.5, 55, 'ultra-rapid', 10),
                    ('humulin-r', 'Humulin R (Regular)', 'ShortActing', 5.0, 90, 'bilinear', 100),
                    ('humulin-r-u500', 'Humulin R U500 (Regular)', 'ShortActing', 5.0, 90, 'bilinear', 500),
                    ('actrapid', 'Actrapid (Regular)', 'ShortActing', 5.0, 90, 'bilinear', 100),
                    ('lantus', 'Lantus (Insulin Glargine)', 'LongActing', 24.0, 480, 'bilinear', 100),
                    ('levemir', 'Levemir (Insulin Detemir)', 'LongActing', 18.0, 420, 'bilinear', 100),
                    ('tresiba', 'Tresiba (Insulin Degludec)', 'UltraLongActing', 42.0, 660, 'bilinear', 100),
                    ('tresiba-u200', 'Tresiba U200 (Insulin Degludec)', 'UltraLongActing', 42.0, 660, 'bilinear', 200),
                    ('toujeo', 'Toujeo (Insulin Glargine)', 'UltraLongActing', 36.0, 720, 'bilinear', 300),
                    ('custom', 'Custom', 'RapidActing', 4.0, 75, 'rapid-acting', 100))
            """;

        /// <remarks>
        /// The fallback ran when a Glooko bolus's name, with its marks, hyphens and spaces removed,
        /// held no catalogue id. Basal injections keep no Glooko name, so a basal insulin is taken only
        /// when its formulation is no basal insulin at all; any insulin with a U10 formulation is
        /// taken, as no Glooko name holds "U10".
        /// </remarks>
        internal const string FallbackInsulins = """
            SELECT pi.id,
                   jsonb_build_object('InsulinName', c.name, 'Dia', c.dia, 'Peak', c.peak,
                                      'Curve', c.curve, 'Concentration', c.concentration) AS held
            FROM patient_insulins pi
            JOIN catalogue c ON c.id = pi.formulation_id
            WHERE pi.tenant_id = t.id
              AND pi.deleted_at IS NULL
              AND pi.notes IS NULL
              AND pi.start_date IS NULL
              AND pi.end_date IS NULL
              AND pi.is_current
              AND pi.name = c.name
              AND pi.insulin_category = c.category
              AND pi.dia = c.dia
              AND pi.peak = c.peak
              AND pi.curve = c.curve
              AND pi.concentration = c.concentration
              AND pi.sys_updated_at - pi.sys_created_at < interval '1 millisecond'
              AND NOT EXISTS (
                  SELECT 1 FROM mutation_audit_log a
                  WHERE a.tenant_id = t.id AND a.entity_type = 'PatientInsulin' AND a.entity_id = pi.id)
              AND CASE pi.role
                  WHEN 'Bolus' THEN EXISTS (
                      SELECT 1 FROM boluses r
                      WHERE r.tenant_id = t.id
                        AND r.data_source = 'glooko-connector'
                        AND r.insulin_context ->> 'PatientInsulinId' = pi.id::text
                        AND r.sys_created_at >= pi.sys_created_at
                        AND r.sys_created_at < pi.sys_created_at + interval '10 minutes'
                        AND (c.id IN ('novorapid-u10', 'fiasp-u10')
                          OR (r.insulin_type IS NOT NULL AND NOT EXISTS (
                              SELECT 1 FROM catalogue k
                              WHERE strpos(
                                  lower(replace(replace(replace(replace(r.insulin_type, '®', ''), '™', ''), '-', ''), ' ', '')),
                                  replace(k.id, '-', '')) > 0))))
                  WHEN 'Basal' THEN EXISTS (
                      SELECT 1 FROM basal_injections r
                      WHERE r.tenant_id = t.id
                        AND r.data_source = 'glooko-connector'
                        AND r.insulin_context ->> 'PatientInsulinId' = pi.id::text
                        AND r.sys_created_at >= pi.sys_created_at
                        AND r.sys_created_at < pi.sys_created_at + interval '10 minutes')
                    AND (c.id IN ('novorapid-u10', 'fiasp-u10') OR c.category NOT IN ('LongActing', 'UltraLongActing'))
                  ELSE false
                  END
            """;

        internal const string HoldsAFallbackInsulinsValues = """
            r.insulin_context ->> 'PatientInsulinId' = f.id::text
            AND r.insulin_context @> f.held
            """;

        internal static readonly string GlookoRecordWithTheInventedBolusCurve =
            GlookoRecordWithTheInventedCurve(BolusCurve, BolusCurveNames, BolusCurveAliases);

        internal static readonly string GlookoRecordWithTheInventedBasalCurve =
            GlookoRecordWithTheInventedCurve(BasalCurve, BasalCurveNames, BasalCurveAliases);

        internal const string CopiedFromARetiredInsulin = $$"""
            r.data_source IS DISTINCT FROM 'glooko-connector'
            AND (r.insulin_context @> {{BolusCurve}} OR r.insulin_context @> {{BasalCurve}})
            AND EXISTS (
                SELECT 1 FROM patient_insulins pi
                WHERE pi.tenant_id = t.id
                  AND pi.id::text = r.insulin_context ->> 'PatientInsulinId'
                  AND pi.name = r.insulin_context ->> 'InsulinName'
                  AND pi.formulation_id IS NULL
                  AND pi.dia = 0
                  AND pi.peak = 0
                  AND pi.concentration = 100
                  AND NOT EXISTS (
                      SELECT 1 FROM mutation_audit_log a
                      WHERE a.tenant_id = t.id AND a.entity_type = 'PatientInsulin' AND a.entity_id = pi.id)
                  AND ((pi.role = 'Bolus' AND pi.insulin_category = 'RapidActing' AND pi.curve = 'rapid-acting'
                        AND r.insulin_context @> {{BolusCurve}})
                    OR (pi.role = 'Basal' AND pi.insulin_category = 'LongActing' AND pi.curve = 'bilinear'
                        AND r.insulin_context @> {{BasalCurve}})))
            """;

        internal static readonly string RepairSql = $$"""
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    WITH {{Catalogue}},
                    fallback AS ({{FallbackInsulins}}),
                    fallback_boluses AS (
                        UPDATE boluses r SET insulin_context = {{Cleared}}, sys_updated_at = now()
                        FROM fallback f WHERE r.tenant_id = t.id AND {{HoldsAFallbackInsulinsValues}}),
                    fallback_basal_injections AS (
                        UPDATE basal_injections r SET insulin_context = {{Cleared}}, sys_updated_at = now()
                        FROM fallback f WHERE r.tenant_id = t.id AND {{HoldsAFallbackInsulinsValues}}),
                    fallback_temp_basals AS (
                        UPDATE temp_basals r SET insulin_context = {{Cleared}}, sys_updated_at = now()
                        FROM fallback f WHERE r.tenant_id = t.id AND {{HoldsAFallbackInsulinsValues}})
                    UPDATE patient_insulins pi
                    SET formulation_id = NULL, dia = 0, peak = 0, is_primary = false, concentration = 100,
                        curve = CASE pi.role WHEN 'Bolus' THEN 'rapid-acting' ELSE 'bilinear' END,
                        insulin_category = CASE pi.role WHEN 'Bolus' THEN 'RapidActing' ELSE 'LongActing' END,
                        sys_updated_at = now()
                    FROM fallback f
                    WHERE pi.id = f.id;

                    UPDATE boluses r SET insulin_context = {{Cleared}}, sys_updated_at = now()
                    WHERE r.tenant_id = t.id AND {{GlookoRecordWithTheInventedBolusCurve}};

                    UPDATE basal_injections r SET insulin_context = {{Cleared}}, sys_updated_at = now()
                    WHERE r.tenant_id = t.id AND {{GlookoRecordWithTheInventedBasalCurve}};

                    UPDATE boluses r SET insulin_context = {{Cleared}}, sys_updated_at = now()
                    WHERE r.tenant_id = t.id AND {{CopiedFromARetiredInsulin}};

                    UPDATE basal_injections r SET insulin_context = {{Cleared}}, sys_updated_at = now()
                    WHERE r.tenant_id = t.id AND {{CopiedFromARetiredInsulin}};

                    UPDATE temp_basals r SET insulin_context = {{Cleared}}, sys_updated_at = now()
                    WHERE r.tenant_id = t.id AND {{CopiedFromARetiredInsulin}};
                END LOOP;
            END $$;
            """;

        /// <summary>
        /// Counts, read-only, what each rule matches before <see cref="RepairSql"/> runs, as one notice
        /// per tenant and rule with a count above zero. The rules after the first are counted before
        /// it repairs any insulin, so they leave out the records it brings into them.
        /// </summary>
        internal static readonly string DryRunSql = $$"""
            DO $$
            DECLARE
                t RECORD;
                n bigint;
            BEGIN
                FOR t IN SELECT id FROM tenants LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    WITH {{Catalogue}}, fallback AS ({{FallbackInsulins}})
                    SELECT count(*) INTO n FROM fallback;
                    IF n > 0 THEN RAISE NOTICE '% fallback-insulins %', t.id, n; END IF;

                    WITH {{Catalogue}}, fallback AS ({{FallbackInsulins}})
                    SELECT count(*) INTO n FROM (
                        SELECT r.data_source FROM boluses r, fallback f WHERE r.tenant_id = t.id AND {{HoldsAFallbackInsulinsValues}}
                        UNION ALL
                        SELECT r.data_source FROM basal_injections r, fallback f WHERE r.tenant_id = t.id AND {{HoldsAFallbackInsulinsValues}}
                        UNION ALL
                        SELECT r.data_source FROM temp_basals r, fallback f WHERE r.tenant_id = t.id AND {{HoldsAFallbackInsulinsValues}}
                    ) held WHERE held.data_source = 'glooko-connector';
                    IF n > 0 THEN RAISE NOTICE '% fallback-glooko-records %', t.id, n; END IF;

                    WITH {{Catalogue}}, fallback AS ({{FallbackInsulins}})
                    SELECT count(*) INTO n FROM (
                        SELECT r.data_source FROM boluses r, fallback f WHERE r.tenant_id = t.id AND {{HoldsAFallbackInsulinsValues}}
                        UNION ALL
                        SELECT r.data_source FROM basal_injections r, fallback f WHERE r.tenant_id = t.id AND {{HoldsAFallbackInsulinsValues}}
                        UNION ALL
                        SELECT r.data_source FROM temp_basals r, fallback f WHERE r.tenant_id = t.id AND {{HoldsAFallbackInsulinsValues}}
                    ) held WHERE held.data_source IS DISTINCT FROM 'glooko-connector';
                    IF n > 0 THEN RAISE NOTICE '% fallback-other-records %', t.id, n; END IF;

                    SELECT count(*) INTO n FROM boluses r
                    WHERE r.tenant_id = t.id AND {{GlookoRecordWithTheInventedBolusCurve}};
                    IF n > 0 THEN RAISE NOTICE '% glooko-boluses %', t.id, n; END IF;

                    SELECT count(*) INTO n FROM basal_injections r
                    WHERE r.tenant_id = t.id AND {{GlookoRecordWithTheInventedBasalCurve}};
                    IF n > 0 THEN RAISE NOTICE '% glooko-basal-injections %', t.id, n; END IF;

                    SELECT count(*) INTO n FROM (
                        SELECT 1 FROM boluses r WHERE r.tenant_id = t.id AND {{CopiedFromARetiredInsulin}}
                        UNION ALL
                        SELECT 1 FROM basal_injections r WHERE r.tenant_id = t.id AND {{CopiedFromARetiredInsulin}}
                        UNION ALL
                        SELECT 1 FROM temp_basals r WHERE r.tenant_id = t.id AND {{CopiedFromARetiredInsulin}}
                    ) copied;
                    IF n > 0 THEN RAISE NOTICE '% copied-records %', t.id, n; END IF;
                END LOOP;
            END $$;
            """;

        private static string GlookoRecordWithTheInventedCurve(string curve, string[] names, string[] aliases) => $$"""
            r.data_source = 'glooko-connector'
            AND r.insulin_context @> {{curve}}
            AND NOT (
                lower(coalesce(r.insulin_context ->> 'InsulinName', '')) IN ({{string.Join(", ", names.Select(n => $"'{n.ToLowerInvariant()}'"))}})
                OR (coalesce(r.insulin_context ->> 'InsulinName', '') ~* '\m({{string.Join("|", aliases)}})\M'
                    AND coalesce(r.insulin_context ->> 'InsulinName', '') !~* 'mix'))
            AND NOT EXISTS (
                SELECT 1 FROM patient_insulins pi
                WHERE pi.tenant_id = t.id
                  AND pi.id::text = r.insulin_context ->> 'PatientInsulinId'
                  AND pi.formulation_id IS NOT NULL)
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RepairSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
