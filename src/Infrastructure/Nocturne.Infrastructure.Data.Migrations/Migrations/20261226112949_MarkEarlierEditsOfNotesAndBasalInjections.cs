using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Extensions;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Marks the fields that a person changed on a connector's note or basal injection before these tables kept the
    /// names of such fields (<see cref="PersonEdits"/>). Until then the audit log alone said so.
    /// </summary>
    /// <remarks>
    /// A field is marked when the row still holds what the person gave it last: a sync may have written over it since, and
    /// a mark would then hold the source's value. The rows keep <c>sys_updated_at</c>, since no value of them changes. An
    /// edit that the audit log no longer holds stays unmarked, and <see cref="PersonEdits"/> still counts its row as
    /// edited. FORCE ROW LEVEL SECURITY hides a tenant's rows from the
    /// migrator until its tenant is set. Running it again changes nothing.
    /// </remarks>
    [OverlapSafe("Fills a column that an older version neither reads nor writes. An edit such a version saves after this pass is not marked, and the row still counts as edited by the audit log, which a copied record is read from as before.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets edited_fields on notes and basal_injections of connectors, which names the fields a person changed. No field that upstream holds changes.")]
    public partial class MarkEarlierEditsOfNotesAndBasalInjections : Migration
    {
        private const string PersonsLastChanges = """
            SELECT DISTINCT ON (a.entity_id, c.key)
                           a.entity_id, c.key, c.value ->> 'old' AS before, c.value ->> 'new' AS given
                    FROM mutation_audit_log a
                    CROSS JOIN LATERAL jsonb_each(a.changes) AS c(key, value)
                    WHERE a.tenant_id = t.id
                      AND a.action = 'update'
                      AND a.actor_subject_id IS NOT NULL
                      AND a.auth_type IN ('SessionCookie', 'LegacyJwt', 'RemoteSession', 'PlatformAccess')
            """;

        internal const string MarkSql = $$"""
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    WITH changed AS (
                    {{PersonsLastChanges}}
                      AND a.entity_type = 'Note'
                    ORDER BY a.entity_id, c.key, a.created_at DESC, a.id DESC
                    ), edited AS (
                        SELECT r.id, string_agg(c.key, ',' ORDER BY c.key COLLATE "C") AS fields
                        FROM notes r
                        JOIN changed c ON c.entity_id = r.id
                        WHERE r.tenant_id = t.id
                          AND r.data_source ILIKE '%-connector'
                          AND CASE c.key
                              WHEN 'Timestamp' THEN date_trunc('milliseconds', r."timestamp") = date_trunc('milliseconds', c.given::timestamptz)
                              WHEN 'Text' THEN r.text = c.given
                              WHEN 'EventType' THEN COALESCE(r.event_type, '') = COALESCE(c.given, '') AND COALESCE(c.before, '') <> COALESCE(c.given, '')
                              WHEN 'IsAnnouncement' THEN r.is_announcement = c.given::boolean
                              ELSE false END
                        GROUP BY r.id
                    )
                    UPDATE notes r
                    SET edited_fields = e.fields
                    FROM edited e
                    WHERE r.tenant_id = t.id AND r.id = e.id AND r.edited_fields IS NULL;

                    WITH changed AS (
                    {{PersonsLastChanges}}
                      AND a.entity_type = 'BasalInjection'
                    ORDER BY a.entity_id, c.key, a.created_at DESC, a.id DESC
                    ), edited AS (
                        SELECT r.id, string_agg(replace(c.key, 'InsulinContextJson', 'InsulinContext'), ',' ORDER BY c.key COLLATE "C") AS fields
                        FROM basal_injections r
                        JOIN changed c ON c.entity_id = r.id
                        WHERE r.tenant_id = t.id
                          AND r.data_source ILIKE '%-connector'
                          AND CASE c.key
                              WHEN 'Timestamp' THEN date_trunc('milliseconds', r."timestamp") = date_trunc('milliseconds', c.given::timestamptz)
                              WHEN 'Units' THEN r.units = c.given::double precision
                              WHEN 'Notes' THEN COALESCE(r.notes, '') = COALESCE(c.given, '') AND COALESCE(c.before, '') <> COALESCE(c.given, '')
                              WHEN 'InsulinContextJson' THEN
                                  r.insulin_context ->> 'PatientInsulinId' = c.given::jsonb ->> 'PatientInsulinId'
                                  AND c.before::jsonb ->> 'PatientInsulinId' IS DISTINCT FROM c.given::jsonb ->> 'PatientInsulinId'
                              ELSE false END
                        GROUP BY r.id
                    )
                    UPDATE basal_injections r
                    SET edited_fields = e.fields
                    FROM edited e
                    WHERE r.tenant_id = t.id AND r.id = e.id AND r.edited_fields IS NULL;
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
