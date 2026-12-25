using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Makes each Tandem exercise one row named by its start event (<c>tandem_usermode_&lt;start key&gt;</c>), as the
    /// connector now names it while it runs and after it ends. A sync during an exercise stored it open under that
    /// name, and the sync after its stop stored a finished copy as <c>tandem_usermode_&lt;start key&gt;_&lt;stop key&gt;</c>
    /// beside it. Per start name: the live open row takes the start, end and state of the live finished copy that
    /// ends last and keeps its id; without a live open row that copy is renamed to the start name. Every other live
    /// finished copy is soft-deleted as a system delete. Where a copy takes the name, a person's delete of the open
    /// copy no longer blocks it. A finished copy a person deleted, with no row of the start name, takes the name, so
    /// it still blocks the exercise from coming back; a recreation block on a finished name is copied to the start
    /// name when no live row holds it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only rows of the Tandem connector's source in the Exercise category are read, through
    /// <c>ix_state_spans_tenant_source_category_start</c>, once per tenant; each start name is then looked up once
    /// through the <c>original_id</c> indexes. A finished name is told by its shape and by its end:
    /// <c>[qualifier.][group-]number</c> twice, the same qualifier on both sides (<see cref="StartOf"/>). A row with
    /// no end is never read as finished, so the open row of a pump whose qualifier itself reads as
    /// <c>X.[group-]number_X</c> is left alone. A start name a live row of another source or category holds is left
    /// alone too, since renaming onto it would break the unique live name.
    /// </para>
    /// <para>
    /// A soft delete fires no foreign key action, so a live span superseded by a removed copy is superseded by the
    /// row kept, and a duplicate group a removed copy heads gets the primary
    /// <c>DuplicateGroupPrimaries.RepointAwayFromAsync</c> would pick with the kept row first; each moved record's
    /// duplicate flag is set from its link, as <c>KeyStateSpansOnLegacyId</c> does. A system delete writes no
    /// mutation audit row, as the repository's own does not. Every row written gets <c>sys_updated_at</c>, so a
    /// history reader sees it, and a row whose content changes gets <c>updated_at</c>. Running it again changes
    /// nothing: no live finished copy is left, and each start name already holds its row.
    /// </para>
    /// </remarks>
    [NotOverlapSafe("Merges and renames existing state_spans rows. A build still serving stores a running Tandem exercise and its finished copy under two names again, and this migration does not revisit the rows it writes meanwhile.")]
    [WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Renames original_id of tconnectsync-connector exercise spans to the start name (and rewrites the open span's start, end and state). The connector's own writes are never sent, and only a person's PUT of such a span as an activity could have sent one: none was, by a count of the spans of this source with a sent fingerprint in every tenant of the hosted instance before a release carried this migration.")]
    public partial class MergeTandemExerciseCopies : Migration
    {
        internal const string Source = "tconnectsync-connector";

        /// <summary>
        /// The start name a finished exercise name holds, or <c>NULL</c> for any other id: the one place the
        /// migration splits a name.
        /// </summary>
        private static string StartOf(string column) =>
            $$"""
            ('tandem_usermode_' || coalesce(
                (regexp_match({{column}}, '^tandem_usermode_((?:\d+-)?\d+)_(?:\d+-)?\d+$'))[1],
                (regexp_match({{column}}, '^tandem_usermode_((.+)\.(?:\d+-)?\d+)_\2\.(?:\d+-)?\d+$'))[1]))
            """;

        /// <summary>
        /// The Tandem exercises of the tenant <c>t</c> with a finished name and an end, live or deleted by a person,
        /// each with its start name and its rank among the live, or the deleted, copies of that start: the one that
        /// ends last first. Each statement reads it again, so it sees what the statements before it wrote.
        /// </summary>
        internal static readonly string Copies = $$"""
            copies AS (
                SELECT f.*,
                       row_number() OVER (
                           PARTITION BY f.start_name, f.is_live
                           ORDER BY f.end_timestamp DESC, f.sys_updated_at DESC, f.id DESC) AS rank
                FROM (
                    SELECT s.id, {{StartOf("s.original_id")}} AS start_name, s.deleted_at IS NULL AS is_live,
                           s.start_timestamp, s.end_timestamp, s.state, s.sys_updated_at
                    FROM state_spans s
                    WHERE s.tenant_id = t.id
                      AND s.source = '{{Source}}'
                      AND s.category = 'Exercise'
                      AND s.original_id LIKE 'tandem\_usermode\_%'
                      AND s.end_timestamp IS NOT NULL
                      AND (s.deleted_at IS NULL OR s.deleted_by_user)
                ) f
                WHERE f.start_name IS NOT NULL)
            """;

        /// <summary>
        /// Retires the copies <c>loser_ids</c> of the tenant <c>t</c> into the rows <c>kept_ids</c> holds at the same
        /// index: a live span superseded by a copy is superseded by its kept row, a duplicate group a copy heads is
        /// headed by the kept row (each moved record's duplicate flag set from its link, through <c>relinked_ids</c>),
        /// and each copy is soft-deleted as a system delete.
        /// </summary>
        internal const string Retire = """
                    UPDATE state_spans s
                    SET superseded_by_id = NULLIF(l.kept_id, s.id), updated_at = now(), sys_updated_at = now()
                    FROM unnest(loser_ids, kept_ids) AS l(id, kept_id)
                    WHERE s.tenant_id = t.id
                      AND s.deleted_at IS NULL
                      AND s.superseded_by_id = l.id
                      AND NOT s.id = ANY (loser_ids);

                    WITH headed AS (
                        SELECT DISTINCT lr.canonical_id, l.kept_id
                        FROM linked_records lr
                        JOIN unnest(loser_ids, kept_ids) AS l(id, kept_id) ON lr.record_id = l.id
                        WHERE lr.tenant_id = t.id AND lr.record_type = 'statespan' AND lr.is_primary
                    ),
                    members AS (
                        SELECT h.canonical_id, h.kept_id, m.record_id, m.source_timestamp,
                               s.id IS NOT NULL AS live, s.superseded_by_id, s.end_timestamp
                        FROM headed h
                        JOIN linked_records m
                          ON m.tenant_id = t.id AND m.record_type = 'statespan' AND m.canonical_id = h.canonical_id
                        LEFT JOIN state_spans s
                          ON s.tenant_id = t.id AND s.id = m.record_id AND s.deleted_at IS NULL
                             AND NOT s.id = ANY (loser_ids)
                    ),
                    picked AS (
                        SELECT DISTINCT ON (m.canonical_id) m.canonical_id, m.record_id
                        FROM members m
                        ORDER BY m.canonical_id,
                                 (m.live AND m.record_id = m.kept_id) DESC,
                                 CASE
                                     WHEN NOT m.live THEN 3
                                     WHEN EXISTS (
                                         SELECT 1 FROM members sup
                                         WHERE sup.canonical_id = m.canonical_id
                                           AND sup.live
                                           AND sup.record_id = m.superseded_by_id) THEN 2
                                     WHEN m.end_timestamp IS NOT NULL THEN 1
                                     ELSE 0
                                 END,
                                 m.source_timestamp,
                                 m.record_id
                    ),
                    relinked AS (
                        UPDATE linked_records lr
                        SET is_primary = (lr.record_id = p.record_id)
                        FROM picked p
                        WHERE lr.tenant_id = t.id
                          AND lr.record_type = 'statespan'
                          AND lr.canonical_id = p.canonical_id
                          AND lr.is_primary <> (lr.record_id = p.record_id)
                        RETURNING lr.record_id
                    )
                    SELECT coalesce(array_agg(record_id), '{}') INTO relinked_ids FROM relinked;

                    UPDATE state_spans s
                    SET is_duplicate = NOT s.is_duplicate, sys_updated_at = now()
                    WHERE s.tenant_id = t.id
                      AND s.id = ANY (relinked_ids)
                      AND s.deleted_at IS NULL
                      AND s.is_duplicate <> EXISTS (
                          SELECT 1 FROM linked_records lr
                          WHERE lr.tenant_id = t.id
                            AND lr.record_type = 'statespan'
                            AND lr.record_id = s.id
                            AND NOT lr.is_primary);

                    UPDATE state_spans
                    SET deleted_at = now(), deleted_by_user = false, sys_updated_at = now()
                    WHERE tenant_id = t.id AND id = ANY (loser_ids);
            """;

        internal static readonly string MergeSql = $$"""
            DO $$
            DECLARE
                t RECORD;
                loser_ids uuid[];
                kept_ids uuid[];
                merged_ids uuid[];
                renamed_names text[];
                relinked_ids uuid[];
                cleared bigint;
                tombstones bigint;
                blocks bigint;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    WITH {{Copies}}
                    SELECT coalesce(array_agg(c.id ORDER BY c.id), '{}'),
                           coalesce(array_agg(coalesce(o.id, w.id) ORDER BY c.id), '{}')
                    INTO loser_ids, kept_ids
                    FROM copies c
                    JOIN copies w
                      ON w.start_name = c.start_name AND w.is_live AND w.rank = 1
                    LEFT JOIN state_spans o
                      ON o.tenant_id = t.id AND o.original_id = c.start_name AND o.deleted_at IS NULL
                    WHERE c.is_live
                      AND (o.id IS NULL OR (o.source = '{{Source}}' AND o.category = 'Exercise'))
                      AND (o.id IS NOT NULL OR c.rank > 1);

                    WITH {{Copies}},
                    merged AS (
                        UPDATE state_spans o
                        SET start_timestamp = w.start_timestamp, end_timestamp = w.end_timestamp, state = w.state,
                            updated_at = now(), sys_updated_at = now()
                        FROM copies w
                        WHERE o.tenant_id = t.id
                          AND o.original_id = w.start_name
                          AND o.deleted_at IS NULL
                          AND o.source = '{{Source}}'
                          AND o.category = 'Exercise'
                          AND w.is_live AND w.rank = 1
                        RETURNING o.id
                    )
                    SELECT coalesce(array_agg(id), '{}') INTO merged_ids FROM merged;

            {{Retire}}

                    WITH {{Copies}},
                    renamed AS (
                        UPDATE state_spans s
                        SET original_id = w.start_name, updated_at = now(), sys_updated_at = now()
                        FROM copies w
                        WHERE s.tenant_id = t.id
                          AND s.id = w.id
                          AND w.is_live AND w.rank = 1
                          AND NOT EXISTS (
                              SELECT 1 FROM state_spans o
                              WHERE o.tenant_id = t.id AND o.original_id = w.start_name AND o.deleted_at IS NULL)
                        RETURNING s.original_id
                    )
                    SELECT coalesce(array_agg(original_id), '{}') INTO renamed_names FROM renamed;

                    UPDATE state_spans s
                    SET deleted_by_user = false, sys_updated_at = now()
                    WHERE s.tenant_id = t.id
                      AND s.original_id = ANY (renamed_names)
                      AND s.source = '{{Source}}'
                      AND s.category = 'Exercise'
                      AND s.deleted_by_user;
                    GET DIAGNOSTICS cleared = ROW_COUNT;

                    DELETE FROM recreation_blocks b
                    WHERE b.tenant_id = t.id
                      AND b.record_table = 'state_spans'
                      AND b.key_kind = 'legacy_id'
                      AND b.key = ANY (renamed_names);

                    WITH {{Copies}}
                    UPDATE state_spans s
                    SET original_id = c.start_name, sys_updated_at = now()
                    FROM copies c
                    WHERE s.tenant_id = t.id
                      AND s.id = c.id
                      AND NOT c.is_live AND c.rank = 1
                      AND NOT EXISTS (
                          SELECT 1 FROM copies l
                          WHERE l.start_name = c.start_name AND l.is_live)
                      AND NOT EXISTS (
                          SELECT 1 FROM state_spans o
                          WHERE o.tenant_id = t.id AND o.original_id = c.start_name
                            AND (o.deleted_at IS NULL OR o.deleted_by_user));
                    GET DIAGNOSTICS tombstones = ROW_COUNT;

                    INSERT INTO recreation_blocks (tenant_id, record_table, key_kind, key, data_source, deleted_at, device, writer_grant_id)
                    SELECT DISTINCT ON (named.start_name)
                           b.tenant_id, b.record_table, b.key_kind, named.start_name, b.data_source, b.deleted_at, b.device,
                           b.writer_grant_id
                    FROM recreation_blocks b
                    CROSS JOIN LATERAL (SELECT {{StartOf("b.key")}} AS start_name) named
                    WHERE b.tenant_id = t.id
                      AND b.record_table = 'state_spans'
                      AND b.key_kind = 'legacy_id'
                      AND b.key LIKE 'tandem\_usermode\_%'
                      AND b.data_source = '{{Source}}'
                      AND named.start_name IS NOT NULL
                      AND NOT EXISTS (
                          SELECT 1 FROM state_spans o
                          WHERE o.tenant_id = t.id AND o.original_id = named.start_name AND o.deleted_at IS NULL)
                      AND NOT EXISTS (
                          SELECT 1 FROM recreation_blocks k
                          WHERE k.tenant_id = t.id AND k.record_table = 'state_spans' AND k.key_kind = 'legacy_id'
                            AND k.key = named.start_name)
                    ORDER BY named.start_name, b.deleted_at DESC;
                    GET DIAGNOSTICS blocks = ROW_COUNT;

                    IF cardinality(loser_ids) + cardinality(renamed_names) + tombstones + blocks > 0 THEN
                        RAISE NOTICE 'Tandem exercises in tenant %: % merged, % renamed, % copies soft-deleted, % deletes released, % deleted copies renamed, % blocks moved',
                            t.id, cardinality(merged_ids), cardinality(renamed_names), cardinality(loser_ids), cleared,
                            tombstones, blocks;
                    END IF;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(MergeSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
