using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Merges the live finished Tandem exercise copies whose start name a live row of another writer holds into that
    /// row, when it is the same exercise: an open Exercise row that starts when the copy that ends last starts. The
    /// Nocturne Remote connector stores another instance's running exercise under that instance's name, which is the
    /// start name, so <see cref="MergeTandemExerciseCopies"/> left the copies beside it. The holder keeps its id and its
    /// source and takes the start, end and state of the copy that ends last. Every live copy of the start is retired
    /// into it as <see cref="MergeTandemExerciseCopies.Retire"/> retires one. Any other holder is left alone with its
    /// copies.
    /// </summary>
    /// <remarks>
    /// The copies are read as <see cref="MergeTandemExerciseCopies"/> reads them, so this runs after it, in the same
    /// start or a later one; a copy it merged or renamed is no longer a copy here. Running it again changes nothing:
    /// the holder has an end, and no live copy of its start is left.
    /// </remarks>
    [NotOverlapSafe("Merges existing state_spans rows. A build still serving mirrors the remote instance's open exercise over the merged row and clears its end, and this migration does not revisit the rows it writes meanwhile.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentDoseOrTimeLocally, "Sets start_timestamp, end_timestamp and state of an open exercise span another writer's source holds (the mirror of the remote instance) from the finished Tandem copy, and soft-deletes the copies as a system delete. A span of that source that was sent keeps its sent end upstream. original_id is not written.")]
    public partial class MergeTandemExercisesHeldByAnotherWriter : Migration
    {
        internal static readonly string MergeSql = $$"""
            DO $$
            DECLARE
                t RECORD;
                loser_ids uuid[];
                kept_ids uuid[];
                relinked_ids uuid[];
                merged bigint;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    WITH {{MergeTandemExerciseCopies.Copies}}
                    SELECT coalesce(array_agg(c.id ORDER BY c.id), '{}'),
                           coalesce(array_agg(o.id ORDER BY c.id), '{}')
                    INTO loser_ids, kept_ids
                    FROM copies c
                    JOIN copies w
                      ON w.start_name = c.start_name AND w.is_live AND w.rank = 1
                    JOIN state_spans o
                      ON o.tenant_id = t.id AND o.original_id = c.start_name AND o.deleted_at IS NULL
                    WHERE c.is_live
                      AND o.source IS DISTINCT FROM '{{MergeTandemExerciseCopies.Source}}'
                      AND o.category = 'Exercise'
                      AND o.end_timestamp IS NULL
                      AND o.start_timestamp = w.start_timestamp;

                    WITH {{MergeTandemExerciseCopies.Copies}}
                    UPDATE state_spans o
                    SET start_timestamp = w.start_timestamp, end_timestamp = w.end_timestamp, state = w.state,
                        updated_at = now(), sys_updated_at = now()
                    FROM copies w
                    WHERE o.tenant_id = t.id
                      AND o.id = ANY (kept_ids)
                      AND o.original_id = w.start_name
                      AND w.is_live AND w.rank = 1;
                    GET DIAGNOSTICS merged = ROW_COUNT;

            {{MergeTandemExerciseCopies.Retire}}

                    IF cardinality(loser_ids) > 0 THEN
                        RAISE NOTICE 'Tandem exercises held by another writer in tenant %: % merged, % copies soft-deleted',
                            t.id, merged, cardinality(loser_ids);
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
