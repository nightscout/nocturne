using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Clears the action time an earlier release invented for an insulin the Glooko connector created
    /// from a name the catalogue does not hold: Humalog's for a bolus insulin, Lantus's for a basal one.
    /// Its duration and peak become 0, which is unknown until the person sets it, and it stops being
    /// primary, since an insulin with no action time never is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// No column records who created an insulin, so a row is repaired only when it holds every part
    /// of how that release wrote it. The record naming it is what tells the connector's insulin from a
    /// person's: it must be a Glooko import (its <c>data_source</c> is the connector's), of the
    /// insulin's role, and written within ten minutes of it, as the publisher created the insulin just
    /// before that batch. A person's insulin of the same shape, named by a dose the person logged, is
    /// never repaired.
    /// </para>
    /// <para>
    /// The rest narrows it to rows nobody has touched since. No formulation, the invented shape
    /// exactly, no notes or dates, and current: anything a person sets moves a row off it. Never
    /// updated: every update moves <c>sys_updated_at</c>, even the <c>SetPrimaryAsync</c> that follows
    /// a create by a few milliseconds, while an insert stamps both within one. No mutation audit row
    /// for the insulin, which a person's create or edit leaves and a connector's does not; this only
    /// covers rows written since 2026-11-14, when insulins became audited, and still within the audit
    /// log's retention, so it cannot stand in for the record's source.
    /// </para>
    /// <para>
    /// The shapes are those <see cref="Nocturne.Core.Models.V4.PatientInsulin.HoldsAnInventedGlookoCurve()"/>
    /// names. FORCE ROW LEVEL SECURITY hides every tenant's rows from the migrator until its tenant is
    /// set. A repaired row's <c>sys_updated_at</c> moves, so running it again matches nothing.
    /// </para>
    /// </remarks>
    public partial class RetireInventedGlookoInsulinCurves : Migration
    {
        internal const string RepairSql = """
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    UPDATE patient_insulins pi
                    SET dia = 0, peak = 0, is_primary = false, sys_updated_at = now()
                    WHERE pi.tenant_id = t.id
                      AND pi.deleted_at IS NULL
                      AND pi.formulation_id IS NULL
                      AND pi.notes IS NULL
                      AND pi.start_date IS NULL
                      AND pi.end_date IS NULL
                      AND pi.is_current
                      AND pi.concentration = 100
                      AND ((pi.role = 'Bolus' AND pi.insulin_category = 'RapidActing'
                            AND pi.dia = 4.0 AND pi.peak = 75 AND pi.curve = 'rapid-acting')
                        OR (pi.role = 'Basal' AND pi.insulin_category = 'LongActing'
                            AND pi.dia = 24.0 AND pi.peak = 480 AND pi.curve = 'bilinear'))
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
                                AND r.sys_created_at < pi.sys_created_at + interval '10 minutes')
                          ELSE EXISTS (
                              SELECT 1 FROM basal_injections r
                              WHERE r.tenant_id = t.id
                                AND r.data_source = 'glooko-connector'
                                AND r.insulin_context ->> 'PatientInsulinId' = pi.id::text
                                AND r.sys_created_at >= pi.sys_created_at
                                AND r.sys_created_at < pi.sys_created_at + interval '10 minutes')
                          END;
                END LOOP;
            END $$;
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
