using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Infrastructure.Data.Extensions;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Marks the fields that a person changed on a connector's CGM reading or time span before the tables kept the names
    /// of such fields (<see cref="PersonEdits"/>). Until then the audit log alone said so.
    /// </summary>
    /// <remarks>
    /// A field is marked when the row still holds what the person gave it: a sync may have written over it since, and a
    /// mark would then hold the source's value. The rows keep <c>sys_updated_at</c>, since no value of them changes. An
    /// edit that the audit log no longer holds stays unmarked. A fold writes spans in the request of a person who deletes a
    /// pump event, so only a span changed through a route that edits spans is a person's. FORCE ROW LEVEL SECURITY hides a tenant's rows from the
    /// migrator until its tenant is set. Running it again changes nothing.
    /// </remarks>
    [NotOverlapSafe("Marks existing rows a person edited. An edit made through a build still serving after this pass leaves a reading or a time span unmarked, and a later sync can undo it.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets edited_fields on the readings and time spans of connectors, which names the fields a person changed. No field that upstream holds changes.")]
    public partial class MarkEarlierEditsOfReadingsAndSpans : Migration
    {
        internal const string MarkSql = """
            DO $$
            DECLARE
                t RECORD;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    UPDATE sensor_glucose b
                    SET edited_fields = m.fields
                    FROM (
                        SELECT r.id, string_agg(DISTINCT f.name COLLATE "C", ',' ORDER BY f.name COLLATE "C") AS fields
                        FROM mutation_audit_log a
                        CROSS JOIN LATERAL (SELECT a.changes) p
                        JOIN sensor_glucose r ON r.id = a.entity_id AND r.tenant_id = t.id
                        CROSS JOIN LATERAL (VALUES
                            ('Delta', (p.changes ? 'Delta' AND (CASE WHEN jsonb_typeof(p.changes -> 'Delta' -> 'new') = 'number'
                                THEN (p.changes -> 'Delta' ->> 'new')::float8 END) = r.delta)),
                            ('Direction', (p.changes ? 'Direction' AND p.changes -> 'Direction' ->> 'new' = r.direction)),
                            ('Filtered', (p.changes ? 'Filtered' AND (CASE WHEN jsonb_typeof(p.changes -> 'Filtered' -> 'new') = 'number'
                                THEN (p.changes -> 'Filtered' ->> 'new')::float8 END) = r.filtered)),
                            ('Mgdl', (p.changes ? 'Mgdl' AND (CASE WHEN jsonb_typeof(p.changes -> 'Mgdl' -> 'new') = 'number'
                                THEN (p.changes -> 'Mgdl' ->> 'new')::float8 END) = r.mgdl)),
                            ('Noise', (p.changes ? 'Noise' AND (CASE WHEN jsonb_typeof(p.changes -> 'Noise' -> 'new') = 'number'
                                THEN (p.changes -> 'Noise' ->> 'new')::float8 END) = r.noise)),
                            ('Quality', (p.changes ? 'Quality' AND p.changes -> 'Quality' ->> 'new' = r.quality) OR (p.changes ? 'SensorStatus' AND p.changes -> 'SensorStatus' ->> 'new' = r.sensor_status)),
                            ('Timestamp', (p.changes ? 'Timestamp' AND date_trunc('milliseconds', CASE WHEN p.changes -> 'Timestamp' ->> 'new' ~ '^\d{4}-' THEN (p.changes -> 'Timestamp' ->> 'new')::timestamptz END)
                                = date_trunc('milliseconds', r."timestamp"))),
                            ('TrendRate', (p.changes ? 'TrendRate' AND (CASE WHEN jsonb_typeof(p.changes -> 'TrendRate' -> 'new') = 'number'
                                THEN (p.changes -> 'TrendRate' ->> 'new')::float8 END) = r.trend_rate)),
                            ('Unfiltered', (p.changes ? 'Unfiltered' AND (CASE WHEN jsonb_typeof(p.changes -> 'Unfiltered' -> 'new') = 'number'
                                THEN (p.changes -> 'Unfiltered' ->> 'new')::float8 END) = r.unfiltered))) f(name, holds)
                        WHERE a.tenant_id = t.id AND a.entity_type = 'SensorGlucose' AND a.action = 'update'
                          AND a.actor_subject_id IS NOT NULL
                          AND (a.auth_type IN ('SessionCookie', 'RemoteSession', 'PlatformAccess')
                               OR (a.auth_type = 'LegacyJwt' AND a.token_id IS NULL))
                          AND r.deleted_at IS NULL AND r.edited_fields IS NULL AND r.data_source ILIKE '%-connector'
                          AND f.holds
                        GROUP BY r.id) m
                    WHERE b.tenant_id = t.id AND b.id = m.id;

                    UPDATE state_spans b
                    SET edited_fields = m.fields
                    FROM (
                        SELECT r.id, string_agg(DISTINCT f.name COLLATE "C", ',' ORDER BY f.name COLLATE "C") AS fields
                        FROM mutation_audit_log a
                        CROSS JOIN LATERAL (SELECT a.changes) p
                        JOIN state_spans r ON r.id = a.entity_id AND r.tenant_id = t.id
                        CROSS JOIN LATERAL (SELECT
                            CASE WHEN p.changes ? 'StartTimestamp' THEN CASE WHEN p.changes -> 'StartTimestamp' ->> 'old' ~ '^\d{4}-' THEN (p.changes -> 'StartTimestamp' ->> 'old')::timestamptz END ELSE r.start_timestamp END AS old_at,
                            CASE WHEN p.changes ? 'StartTimestamp' THEN CASE WHEN p.changes -> 'StartTimestamp' ->> 'new' ~ '^\d{4}-' THEN (p.changes -> 'StartTimestamp' ->> 'new')::timestamptz END ELSE r.start_timestamp END AS new_at) s
                        CROSS JOIN LATERAL (SELECT
                            CASE WHEN p.changes ? 'EndTimestamp' THEN CASE WHEN p.changes -> 'EndTimestamp' ->> 'old' ~ '^\d{4}-' THEN (p.changes -> 'EndTimestamp' ->> 'old')::timestamptz END ELSE r.end_timestamp END AS old_at,
                            CASE WHEN p.changes ? 'EndTimestamp' THEN CASE WHEN p.changes -> 'EndTimestamp' ->> 'new' ~ '^\d{4}-' THEN (p.changes -> 'EndTimestamp' ->> 'new')::timestamptz END ELSE r.end_timestamp END AS new_at) e
                        CROSS JOIN LATERAL (VALUES
                            ('Category', (p.changes ? 'Category' AND p.changes -> 'Category' ->> 'new' = r.category)),
                            ('EndTimestamp', (p.changes ? 'EndTimestamp' AND r.superseded_by_id IS NULL
                                AND NOT p.changes ? 'SupersededById'
                                AND e.new_at - s.new_at IS NOT DISTINCT FROM r.end_timestamp - r.start_timestamp
                                AND e.new_at IS DISTINCT FROM e.old_at)),
                            ('State', (p.changes ? 'State' AND p.changes -> 'State' ->> 'new' = r.state)),
                            ('Timestamp', (p.changes ? 'StartTimestamp' AND date_trunc('milliseconds', s.new_at)
                                = date_trunc('milliseconds', r.start_timestamp)))
                            UNION ALL
                            SELECT 'Metadata/' || k.key, (d.new -> k.key) = (r.metadata -> k.key)
                                AND (d.new -> k.key) IS DISTINCT FROM (d.old -> k.key)
                            FROM (SELECT CASE WHEN left(p.changes -> 'MetadataJson' ->> 'old', 1) = '{' THEN (p.changes -> 'MetadataJson' ->> 'old')::jsonb ELSE '{}'::jsonb END AS old,
                                CASE WHEN left(p.changes -> 'MetadataJson' ->> 'new', 1) = '{' THEN (p.changes -> 'MetadataJson' ->> 'new')::jsonb ELSE '{}'::jsonb END AS new) d
                            CROSS JOIN LATERAL (SELECT jsonb_object_keys(d.old || d.new)) k(key)
                            WHERE p.changes ? 'MetadataJson' AND NOT p.changes ? 'Category'
                              AND k.key NOT IN ('duration', 'durationInMilliseconds', 'expiredEnd', 'collection', 'originSource', 'utcOffset', 'enteredBy',
                                  'createdAt', 'dateString', 'timestamp') AND position(',' IN k.key) = 0) f(name, holds)
                        WHERE a.tenant_id = t.id AND a.entity_type = 'StateSpan' AND a.action = 'update'
                          AND a.actor_subject_id IS NOT NULL
                          AND (a.auth_type IN ('SessionCookie', 'RemoteSession', 'PlatformAccess')
                               OR (a.auth_type = 'LegacyJwt' AND a.token_id IS NULL))
                          AND r.deleted_at IS NULL AND r.edited_fields IS NULL AND r.source ILIKE '%-connector'
                          AND (a.endpoint ILIKE '%/state-spans%' OR a.endpoint ILIKE '%/activity%'
                               OR (a.endpoint ILIKE '%/treatments%' AND r.category <> 'PumpMode'))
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
