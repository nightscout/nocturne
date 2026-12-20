using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Sets <c>therapy_settings.dia</c> to 0 (not set) on the rows written before the DIA of 3 an earlier
    /// release stored for a profile with none was removed, where the 3 is certainly not a person's: a MyLife or
    /// Glooko connector row (externally managed, with a legacy id, the connector as <c>entered_by</c> and <c>device</c>),
    /// and a guided-setup row (<c>manual</c>, no <c>legacy_id</c>, device, app or <c>entered_by</c>, with a
    /// correlation id) whose <c>mutation_audit_log</c> history holds no change to <c>Dia</c>. It then removes
    /// <c>Dia</c> from the snapshot of each native, uncustomised profile switch whose active settings row it
    /// cleared in the same run.
    /// </summary>
    /// <remarks>
    /// A row an uploader wrote is left as it is, since a 3 a person sent cannot be told from an invented one,
    /// and so is a switch snapshot that no cleared row fed. A row written from 2026-12-03T05:30:00Z holds what
    /// its writer meant. The next sync of a Glooko settings snapshot writes the DIA Glooko holds. Run per tenant,
    /// since FORCE ROW LEVEL SECURITY hides a tenant's rows from the migrator until its tenant is set. Running it
    /// again changes nothing: a cleared row no longer holds 3, and a cleared snapshot no longer holds the key.
    /// </remarks>
    [NotOverlapSafe("Rewrites existing therapy_settings and profile_activations rows. A v0.3 build still serving stores a DIA of 3 for a profile written without one, and this migration does not revisit the rows it writes meanwhile.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentDoseOrTimeLocally, "Sets therapy_settings.dia (the duration of insulin action) to 0 on connector rows (MyLife, Glooko) and guided-setup rows, and removes Dia from the snapshot of native profile switches. A connector publishes its profiles as live writes, so write-back may have sent a connector row as a Nightscout profile document holding dia 3, which upstream keeps. A guided-setup row has no legacy id and a native switch is written by the v4 profile endpoints, neither of which write-back sends. The migration does not filter on written_live. No identity column is written.")]
    public partial class ClearInventedDiaFromTherapySettings : Migration
    {
        internal const string RepairSql = """
            DO $$
            DECLARE
                t RECORD;
                cutoff constant timestamptz := '2026-12-03T05:30:00Z';
            BEGIN
                FOR t IN SELECT id FROM tenants LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    WITH cleared AS (
                        UPDATE therapy_settings s
                        SET dia = 0, sys_updated_at = now()
                        WHERE s.tenant_id = t.id
                          AND s.dia = 3
                          AND s.sys_created_at < cutoff
                          AND (
                              s.is_externally_managed
                                  AND s.entered_by IN ('MyLife', 'Glooko')
                                  AND s.device = s.entered_by
                                  AND s.legacy_id IS NOT NULL
                              OR s.data_source = 'manual'
                                  AND NOT s.is_externally_managed
                                  AND s.legacy_id IS NULL
                                  AND s.correlation_id IS NOT NULL
                                  AND s.device IS NULL
                                  AND s.app IS NULL
                                  AND s.entered_by IS NULL
                                  AND NOT EXISTS (
                                      SELECT 1
                                      FROM mutation_audit_log m
                                      WHERE m.tenant_id = t.id
                                        AND m.entity_type = 'TherapySettings'
                                        AND m.entity_id = s.id
                                        AND m.action = 'update'
                                        AND m.changes -> 'Dia' IS NOT NULL)
                          )
                        RETURNING s.id
                    )
                    UPDATE profile_activations a
                    SET snapshot = a.snapshot - 'Dia', sys_updated_at = now()
                    FROM (SELECT id FROM cleared) c
                    WHERE a.tenant_id = t.id
                      AND a.origin = 'User'
                      AND a.legacy_id IS NULL
                      AND a.data_source = 'manual'
                      AND NOT a.snapshot_is_customized
                      AND a.snapshot -> 'Dia' = '3'::jsonb
                      AND c.id = (
                          SELECT x.id
                          FROM therapy_settings x
                          WHERE x.tenant_id = t.id
                            AND x.profile_name = a.base_profile_name
                            AND x.timestamp <= a.start_timestamp
                            AND (x.deleted_at IS NULL OR x.deleted_at > a.start_timestamp)
                          ORDER BY x.timestamp DESC, x.id DESC
                          LIMIT 1);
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
