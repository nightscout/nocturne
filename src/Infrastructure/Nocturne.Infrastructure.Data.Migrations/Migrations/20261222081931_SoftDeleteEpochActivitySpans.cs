using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Soft-deletes, as a system delete, every live activity span (<c>Exercise</c>, <c>Illness</c>, <c>Travel</c>,
    /// <c>Motion</c>) that starts exactly at the Unix epoch: the known ones are activities an earlier build imported
    /// with no time of their own. An import now skips such an activity. Each tenant that had any gets one <c>bulk_delete</c> summary row in
    /// <c>mutation_audit_log</c>, with the system as its actor, naming <see cref="Scope"/> and the count.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The categories are listed literally so the migration does not follow later changes to the enum. As the audited
    /// soft delete does, the rows' <c>sys_updated_at</c> moves, <see cref="NocturneDbContext.SystemTimestampGroupSize"/>
    /// rows to a millisecond, so a v3 history client is told of the delete in pages it can read.
    /// </para>
    /// <para>
    /// Nothing is repointed. A duplicate group holds spans within the matching window of each other, so the group of
    /// an epoch span holds epoch spans, which are all deleted here, and at most a span dated within that window of
    /// the epoch, which stays hidden if a deleted one led it. Supersession ends a span only by one that starts
    /// later, so an epoch span ends no span that starts after the epoch.
    /// </para>
    /// <para>
    /// FORCE ROW LEVEL SECURITY hides a tenant's rows from the migrator until its tenant is set. Running it again
    /// changes nothing and writes no audit row, since no live epoch span is left. <c>Down</c> does nothing: a soft
    /// delete can be undone by hand from the audit row's time.
    /// </para>
    /// </remarks>
    [NotOverlapSafe("Soft-deletes existing state_spans rows. A build still serving dates an imported activity by a created_at of 1970-01-01T00:00:00Z, so it can store an epoch span after this pass, which nothing revisits.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Soft-deletes, as a system delete that stays local, the live Exercise, Illness, Travel and Motion state spans that start at the Unix epoch. It writes deleted_at, deleted_by_user and sys_updated_at only: no insulin, carbs, time, duration or rate, and no identity column. The known rows come from a Nightscout import, which write-back never sends, but the migration takes any source, so a live upload dated at the epoch, or a span a person edited since, keeps its upstream copy.")]
    public partial class SoftDeleteEpochActivitySpans : Migration
    {
        internal const string Scope = "epoch_activity_span_cleanup";

        internal const string Endpoint = "migration:epoch-activity-span-cleanup";

        internal static readonly string CleanupSql = $$"""
            DO $$
            DECLARE
                t RECORD;
                stamped_at timestamptz := date_trunc('milliseconds', now());
                spans bigint;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    WITH epoch AS (
                        SELECT s.id,
                               (row_number() OVER (ORDER BY s.id) - 1) / {{NocturneDbContext.SystemTimestampGroupSize}} AS stamp_group
                        FROM state_spans s
                        WHERE s.tenant_id = t.id
                          AND s.deleted_at IS NULL
                          AND s.category IN ('Exercise', 'Illness', 'Travel', 'Motion')
                          AND s.start_timestamp = '1970-01-01T00:00:00Z'
                    )
                    UPDATE state_spans s
                    SET deleted_at = stamped_at,
                        deleted_by_user = false,
                        sys_updated_at = stamped_at + e.stamp_group * interval '1 millisecond'
                    FROM epoch e
                    WHERE s.tenant_id = t.id
                      AND s.id = e.id;
                    GET DIAGNOSTICS spans = ROW_COUNT;

                    IF spans > 0 THEN
                        INSERT INTO mutation_audit_log
                          (id, tenant_id, entity_type, entity_id, action, changes, auth_type, correlation_id, endpoint, created_at)
                        VALUES (
                          {{AddJobLedger.UuidV7}}, t.id, 'StateSpan', NULL, 'bulk_delete',
                          jsonb_build_object('count', spans, 'scope', '{{Scope}}'),
                          'system', ({{AddJobLedger.UuidV7}})::text, '{{Endpoint}}', stamped_at);
                    END IF;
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
