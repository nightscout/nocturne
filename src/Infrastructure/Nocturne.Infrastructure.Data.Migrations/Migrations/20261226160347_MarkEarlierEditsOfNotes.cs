using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Extensions;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Marks the fields that a person changed on a connector's note before the table kept the names of such fields
    /// (<see cref="PersonEdits"/>). Until then the audit log alone said so.
    /// </summary>
    /// <remarks>
    /// A field is marked when the row still holds what the person gave it last: a sync may have written over it since, and
    /// a mark would then hold the source's value. The rows keep <c>sys_updated_at</c>, since no value of them changes. An
    /// edit that the audit log no longer holds stays unmarked, and <see cref="PersonEdits"/> still counts its row as
    /// edited. FORCE ROW LEVEL SECURITY hides a tenant's rows from the
    /// migrator until its tenant is set. Running it again changes nothing.
    /// </remarks>
    [OverlapSafe("Fills a column that an older version neither reads nor writes. An edit such a version saves after this pass is not marked, and the row still counts as edited by the audit log, which a copied record is read from as before.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets edited_fields on the notes of connectors, which names the fields a person changed. No field that upstream holds changes.")]
    public partial class MarkEarlierEditsOfNotes : Migration
    {
        internal const string MarkSql = """
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    WITH changed AS (
                        SELECT DISTINCT ON (a.entity_id, c.key)
                               a.entity_id, c.key, c.value ->> 'old' AS before, c.value ->> 'new' AS given
                        FROM mutation_audit_log a
                        CROSS JOIN LATERAL jsonb_each(a.changes) AS c(key, value)
                        WHERE a.tenant_id = t.id
                          AND a.entity_type = 'Note'
                          AND a.action = 'update'
                          AND a.actor_subject_id IS NOT NULL
                          AND (a.auth_type IN ('SessionCookie', 'RemoteSession', 'PlatformAccess')
                               OR (a.auth_type = 'LegacyJwt' AND a.token_id IS NULL))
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
