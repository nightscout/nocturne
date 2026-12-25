using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Soft-deletes, as a system delete, every profile document of the Tandem connector that repeats the one before it.
    /// The connector once stored the pump's unchanged settings as a new document on every sync, and every profile read
    /// ranks all of a tenant's documents. The first document of each run stays, so settings A, then B, then A keep all
    /// three. Each tenant that had any gets one <c>bulk_delete</c> summary row a table in <c>mutation_audit_log</c>, with
    /// the system as its actor, naming <see cref="Scope"/> and the count.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A document goes only when every time reads the same therapy settings without it; what does move is when a
    /// profile last changed, to the first document of the run. Its rows in all five tables equal the rows of
    /// the document before it, but for their ids, times, <c>start_date</c> and default mark. No other live row of the
    /// five tables lies between the two or at the time of either, since a schedule or a store in force is the newest
    /// one written. A document whose rows hold different times or two default marks counts as such other rows, as do
    /// documents of one time that differ, since only their row ids say which is read. And both read the same default
    /// store (<c>ProfileStoreTimeline</c>): the tenant's chosen default when the document recorded it, or
    /// recorded none and holds it; otherwise only when neither holds the <c>is_default</c> mark and an uploaded document
    /// follows, because the chosen default then does not reach them.
    /// </para>
    /// <para>
    /// The mark moves from the newest marked document of a run to the document kept. A removed row keeps its own, so
    /// clearing <c>deleted_at</c> undoes the pass: the newest mark is the one read.
    /// </para>
    /// <para>
    /// Unlike the audited soft delete it leaves <c>sys_updated_at</c>, on the removed rows and on the one that takes the
    /// mark: a client that is up to date holds the same settings under another id, and is not sent years of deletes.
    /// No scheduled purge reaches these tables, so the rows stay until a later release erases those this scope names.
    /// </para>
    /// <para>
    /// It commits after each tenant, and running it again changes nothing: no repeat is left. With statistics older
    /// than a long tenant's rows the planner expects a few, and would compare every document with every other: hence
    /// no nested loops, and <c>tenant</c> read once. The one loop left, over that single row, is costed so high that
    /// the statement would be compiled, hence no JIT.
    /// </para>
    /// </remarks>
    [NotOverlapSafe("Soft-deletes existing rows of therapy_settings and the four schedule tables. A build older than the one that publishes a Tandem profile only when it changes stores a repeat on every sync, and this migration does not revisit the rows it writes meanwhile.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Soft-deletes, as a system delete that stays local, the Tandem connector's profile documents that repeat the one before them, and moves the is_default mark to the document kept. A connector publishes its profiles as live writes, so write-back may have sent them as Nightscout profile documents, and upstream keeps those copies. Only a Nightscout that takes a uuid as a profile's id stored them, and a pull from it can store one again, as a system delete holds no id: it equals the document kept, so nothing reads other settings. No insulin, carbs, time, duration or rate and no identity column of a live row changes.")]
    public partial class RetireRepeatedTandemProfiles : Migration
    {
        internal const string Scope = "tandem_repeated_profile_cleanup";

        internal const string Endpoint = "migration:tandem-repeated-profile-cleanup";

        private const string Source = "tconnectsync-connector";

        /// <summary>The live rows of one table of the tenant <c>t</c>, each with a hash of what a repeat holds equally.</summary>
        private static string RowsOf(string kind, string table, string recorded = "NULL::text", string marked = "false", string own = "true") =>
            $$"""
            SELECT '{{kind}}' AS kind, r.id, r.timestamp AS at, r.profile_name AS store, {{recorded}} AS recorded, {{marked}} AS marked,
                   r.legacy_id IS NOT NULL AS uploaded,
                   CASE WHEN r.device = '{{Source}}' AND coalesce(r.data_source, '{{Source}}') = '{{Source}}'
                             AND r.legacy_id LIKE '%:%' AND {{own}}
                        THEN split_part(r.legacy_id, ':', 1) END AS document,
                   encode(sha256(convert_to((to_jsonb(r) - '{id,tenant_id,timestamp,start_date,legacy_id,correlation_id,is_default,sys_created_at,sys_updated_at,deleted_at,deleted_by_user}'::text[])::text, 'UTF8')), 'hex') AS content
            FROM {{table}} r
            WHERE r.tenant_id = t.id AND r.deleted_at IS NULL
            """;

        internal static readonly string CleanupSql = $$"""
            DO $$
            DECLARE
                t RECORD;
                marked_at timestamptz;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);
                    PERFORM set_config('enable_nestloop', 'off', true);
                    PERFORM set_config('jit', 'off', true);
                    marked_at := date_trunc('milliseconds', clock_timestamp());

                    CONTINUE WHEN NOT EXISTS (
                        SELECT 1 FROM therapy_settings s
                        WHERE s.tenant_id = t.id AND s.deleted_at IS NULL AND s.device = '{{Source}}');

                    WITH live AS MATERIALIZED (
            {{RowsOf("TherapySettings", "therapy_settings", "r.document_default_profile", "r.is_default", $"r.entered_by = '{Source}'")}}
                        UNION ALL
            {{RowsOf("BasalSchedule", "basal_schedules")}}
                        UNION ALL
            {{RowsOf("CarbRatioSchedule", "carb_ratio_schedules")}}
                        UNION ALL
            {{RowsOf("SensitivitySchedule", "sensitivity_schedules")}}
                        UNION ALL
            {{RowsOf("TargetRangeSchedule", "target_range_schedules")}}
                    ),
                    tenant AS MATERIALIZED (
                        SELECT (array_agg(store ORDER BY at DESC, id DESC) FILTER (WHERE marked))[1] AS chosen,
                               max(at) FILTER (WHERE uploaded) AS last_uploaded
                        FROM live
                        WHERE kind = 'TherapySettings'
                    ),
                    documents AS MATERIALIZED (
                        SELECT c.*
                        FROM (
                            SELECT w.*, min(w.content) OVER (PARTITION BY w.at) = max(w.content) OVER (PARTITION BY w.at) AS agrees
                            FROM (
                                SELECT document, min(at) AS at,
                                       string_agg(kind || content, ',' ORDER BY kind, store) AS content,
                                       min(recorded) AS recorded,
                                       array_agg(store) FILTER (WHERE kind = 'TherapySettings') AS stores,
                                       min(store) FILTER (WHERE marked) AS marked
                                FROM live
                                WHERE document IS NOT NULL
                                GROUP BY document
                                HAVING min(at) = max(at) AND bool_or(kind = 'TherapySettings') AND count(*) FILTER (WHERE marked) <= 1) w) c
                        WHERE c.agrees
                    ),
                    moments AS (
                        SELECT at, others, sum(others) OVER (ORDER BY at) AS others_through
                        FROM (
                            SELECT l.at, count(*) FILTER (WHERE d.document IS NULL) AS others
                            FROM live l
                            LEFT JOIN documents d ON d.document = l.document
                            GROUP BY l.at) counted
                    ),
                    paired AS (
                        SELECT d.*, m.others_through,
                               lag(d.content) OVER earlier AS content_before,
                               lag(d.marked) OVER earlier AS marked_before,
                               lag(m.others_through - m.others) OVER earlier AS others_before
                        FROM documents d
                        JOIN moments m ON m.at = d.at
                        WINDOW earlier AS (ORDER BY d.at, d.document COLLATE "C")
                    ),
                    judged AS (
                        SELECT p.document, p.at, p.marked,
                               coalesce(
                                   p.content = p.content_before
                                   AND p.others_through = p.others_before
                                   AND coalesce(p.marked = p.marked_before, true)
                                   AND (n.chosen IS NULL
                                        OR (n.chosen = ANY (p.stores) AND coalesce(p.recorded, n.chosen) = n.chosen)
                                        OR (p.marked IS NULL AND p.marked_before IS NULL AND p.at < n.last_uploaded)),
                                   false) AS repeats
                        FROM paired p
                        CROSS JOIN tenant n
                    ),
                    runs AS MATERIALIZED (
                        SELECT j.*, count(*) FILTER (WHERE NOT j.repeats) OVER (ORDER BY j.at, j.document COLLATE "C") AS run
                        FROM judged j
                    ),
                    removed AS MATERIALIZED (
                        SELECT l.kind, l.id
                        FROM live l
                        JOIN runs r ON r.document = l.document
                        WHERE r.repeats
                    ),
                    marks AS (
                        SELECT l.id, l.store = newest.marked AS marked
                        FROM (
                            SELECT DISTINCT ON (r.run) r.run, r.marked
                            FROM runs r
                            WHERE r.repeats AND r.marked IS NOT NULL
                            ORDER BY r.run, r.at DESC, r.document COLLATE "C" DESC) newest
                        JOIN runs kept ON kept.run = newest.run AND NOT kept.repeats
                        JOIN live l ON l.document = kept.document AND l.kind = 'TherapySettings'
                    ),
                    marking AS (
                        UPDATE therapy_settings s
                        SET is_default = m.marked
                        FROM marks m
                        WHERE s.tenant_id = t.id AND s.id = m.id AND s.is_default <> m.marked
                    ),
                    settings AS (
                        UPDATE therapy_settings s
                        SET deleted_at = marked_at, deleted_by_user = false
                        FROM removed x
                        WHERE x.kind = 'TherapySettings' AND s.tenant_id = t.id AND s.id = x.id
                    ),
                    basal AS (
                        UPDATE basal_schedules s
                        SET deleted_at = marked_at, deleted_by_user = false
                        FROM removed x
                        WHERE x.kind = 'BasalSchedule' AND s.tenant_id = t.id AND s.id = x.id
                    ),
                    carb_ratio AS (
                        UPDATE carb_ratio_schedules s
                        SET deleted_at = marked_at, deleted_by_user = false
                        FROM removed x
                        WHERE x.kind = 'CarbRatioSchedule' AND s.tenant_id = t.id AND s.id = x.id
                    ),
                    sensitivity AS (
                        UPDATE sensitivity_schedules s
                        SET deleted_at = marked_at, deleted_by_user = false
                        FROM removed x
                        WHERE x.kind = 'SensitivitySchedule' AND s.tenant_id = t.id AND s.id = x.id
                    ),
                    target_range AS (
                        UPDATE target_range_schedules s
                        SET deleted_at = marked_at, deleted_by_user = false
                        FROM removed x
                        WHERE x.kind = 'TargetRangeSchedule' AND s.tenant_id = t.id AND s.id = x.id
                    )
                    INSERT INTO mutation_audit_log
                      (id, tenant_id, entity_type, entity_id, action, changes, auth_type, correlation_id, endpoint, created_at)
                    SELECT {{AddJobLedger.UuidV7}}, t.id, x.kind, NULL, 'bulk_delete',
                           jsonb_build_object('count', count(*), 'scope', '{{Scope}}'),
                           'system', ({{AddJobLedger.UuidV7}})::text, '{{Endpoint}}', marked_at
                    FROM removed x
                    GROUP BY x.kind;

                    COMMIT;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CleanupSql, suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
