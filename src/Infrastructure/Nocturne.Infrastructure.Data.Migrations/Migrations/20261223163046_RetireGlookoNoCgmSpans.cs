using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Soft-deletes, as a system delete, every live state span the Glooko connector stored as a lost pump for a time
    /// without sensor data: a <c>Disconnected</c> span of <c>PumpConnectivity</c> whose metadata names the
    /// <c>camaps_no_cgm</c> series. The connector does not read that series, so no sync ends or removes them, and one
    /// with no end keeps the pump disconnected for good. Each tenant that had any gets one <c>bulk_delete</c> summary
    /// row in <c>mutation_audit_log</c>, with the system as its actor, naming <see cref="Scope"/> and the count.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The metadata names the series whatever the source, as a Nocturne that copied the rows from another one kept
    /// it. A row a person gave another state or category does not say that the pump was lost, and stays.
    /// </para>
    /// <para>
    /// A real lost connection that began at about the same time has the same category and state, so it can be hidden
    /// in the duplicate group of a false one. A group that a deleted span led is led by its next live span: an open
    /// one before an ended one, then the earliest. A deleted row keeps its link, so its duplicate flag follows it as a
    /// live row's does. The live primary of each group that held a deleted span is stamped, since the group can be
    /// served under another identity now. No span supersedes another in this category, so no end or pointer changes.
    /// </para>
    /// <para>
    /// As the audited soft delete does, each row written moves its <c>sys_updated_at</c>,
    /// <see cref="NocturneDbContext.SystemTimestampGroupSize"/> rows to a millisecond, so a history client is told in
    /// pages it can read. FORCE ROW LEVEL SECURITY hides a tenant's rows from the migrator until its tenant is set.
    /// Running it again changes nothing and writes no audit row. <c>Down</c> does nothing: a soft delete can be undone
    /// by hand from the audit row's time.
    /// </para>
    /// </remarks>
    [NotOverlapSafe("Soft-deletes existing state_spans rows. A build still serving can store a time without sensor data from Glooko as a lost pump again after this pass, and so can a copy from another Nocturne that is not updated. Nothing revisits those rows.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Soft-deletes, as a system delete that stays local, the live PumpConnectivity state spans of Glooko's camaps_no_cgm series, and shows the next live span of a duplicate group one of them led. It writes deleted_at, deleted_by_user, is_duplicate and sys_updated_at only: no insulin, carbs, time, duration or rate, and no identity column. The connector's rows are not sent, but one a person edited can have been, and it keeps its upstream copy.")]
    public partial class RetireGlookoNoCgmSpans : Migration
    {
        internal const string Scope = "glooko_no_cgm_span_cleanup";

        internal const string Endpoint = "migration:glooko-no-cgm-span-cleanup";

        internal static readonly string CleanupSql = $$"""
            DO $$
            DECLARE
                t RECORD;
                stamped_at timestamptz := date_trunc('milliseconds', now());
                false_ids uuid[];
                group_ids uuid[];
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    SELECT coalesce(array_agg(s.id ORDER BY s.id), '{}') INTO false_ids
                    FROM state_spans s
                    WHERE s.tenant_id = t.id
                      AND s.deleted_at IS NULL
                      AND s.category = 'PumpConnectivity'
                      AND s.state = 'Disconnected'
                      AND s.metadata ->> 'glookoType' = 'camaps_no_cgm';
                    CONTINUE WHEN cardinality(false_ids) = 0;

                    UPDATE state_spans s
                    SET deleted_at = stamped_at,
                        deleted_by_user = false,
                        sys_updated_at = stamped_at + ((f.position - 1) / {{NocturneDbContext.SystemTimestampGroupSize}}) * interval '1 millisecond'
                    FROM unnest(false_ids) WITH ORDINALITY AS f(id, position)
                    WHERE s.tenant_id = t.id
                      AND s.id = f.id;

                    SELECT coalesce(array_agg(DISTINCT lr.canonical_id), '{}') INTO group_ids
                    FROM linked_records lr
                    WHERE lr.tenant_id = t.id
                      AND lr.record_type = 'statespan'
                      AND lr.record_id = ANY (false_ids);

                    WITH picked AS (
                        SELECT DISTINCT ON (m.canonical_id) m.canonical_id, m.record_id
                        FROM linked_records p
                        JOIN linked_records m
                          ON m.tenant_id = t.id AND m.record_type = 'statespan' AND m.canonical_id = p.canonical_id
                        JOIN state_spans s
                          ON s.tenant_id = t.id AND s.id = m.record_id AND s.deleted_at IS NULL
                        WHERE p.tenant_id = t.id
                          AND p.record_type = 'statespan'
                          AND p.is_primary
                          AND p.record_id = ANY (false_ids)
                        ORDER BY m.canonical_id, s.end_timestamp IS NOT NULL, m.source_timestamp, m.record_id
                    )
                    UPDATE linked_records lr
                    SET is_primary = (lr.record_id = p.record_id)
                    FROM picked p
                    WHERE lr.tenant_id = t.id
                      AND lr.record_type = 'statespan'
                      AND lr.canonical_id = p.canonical_id
                      AND lr.is_primary <> (lr.record_id = p.record_id);

                    UPDATE state_spans s
                    SET is_duplicate = true
                    FROM linked_records lr
                    WHERE s.tenant_id = t.id
                      AND s.id = ANY (false_ids)
                      AND NOT s.is_duplicate
                      AND lr.tenant_id = t.id
                      AND lr.record_type = 'statespan'
                      AND lr.record_id = s.id
                      AND NOT lr.is_primary;

                    UPDATE state_spans s
                    SET is_duplicate = false,
                        sys_updated_at = stamped_at + ((shown.position - 1) / {{NocturneDbContext.SystemTimestampGroupSize}}) * interval '1 millisecond'
                    FROM (
                        SELECT lr.record_id, row_number() OVER (ORDER BY lr.record_id) AS position
                        FROM linked_records lr
                        WHERE lr.tenant_id = t.id
                          AND lr.record_type = 'statespan'
                          AND lr.is_primary
                          AND lr.canonical_id = ANY (group_ids)
                    ) shown
                    WHERE s.tenant_id = t.id
                      AND s.id = shown.record_id
                      AND s.deleted_at IS NULL;

                    INSERT INTO mutation_audit_log
                      (id, tenant_id, entity_type, entity_id, action, changes, auth_type, correlation_id, endpoint, created_at)
                    VALUES (
                      {{AddJobLedger.UuidV7}}, t.id, 'StateSpan', NULL, 'bulk_delete',
                      jsonb_build_object('count', cardinality(false_ids), 'scope', '{{Scope}}'),
                      'system', ({{AddJobLedger.UuidV7}})::text, '{{Endpoint}}', stamped_at);
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CleanupSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
