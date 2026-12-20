using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Keys the state spans the Nocturne Remote connector mirrored, live and deleted, as the connector now writes
    /// them: its prefix and the id the remote names the span by, the original id in its stored case
    /// (<see cref="LegacyIdCase.Stored"/>), or the row id of a span stored with none, which is the remote's row id.
    /// A Profile span keeps its id, which its profile activation is keyed by. A recreation block of an erased one
    /// gains a twin under the new key.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A prefixed key is new to the tenant, so a live row takes it unless a live row already holds it or another
    /// live row of the batch takes it first (two ids in two cases of one uuid). That row keeps its key, and the
    /// connector writes the span under the new key beside it, where the duplicate linker groups the two.
    /// </para>
    /// <para>
    /// A person's delete keeps refusing the old key, which a local connector writes the same span under: every
    /// block stays where it is, and a span a person deleted leaves a block under its old key as its tombstone moves
    /// to the new one.
    /// </para>
    /// <para>
    /// No row write-back sent is rekeyed. Write-back sends the treatments the v1 and v3 APIs and the connectors'
    /// treatment publishes write, and the connector's state spans reach the store through neither, but a row that
    /// keeps a send fingerprint is left as it is so the copy upstream stays named by its id.
    /// </para>
    /// <para>
    /// The rows keep <c>sys_updated_at</c>: a v3 client that read a span under its old id holds that copy either way,
    /// and announcing the row would add a second copy under the new id. Running it again changes nothing: every
    /// row whose old key it blocks was rekeyed, so it is not selected again, and every block it would add exists.
    /// </para>
    /// <para>
    /// A row whose prefixed key would not fit <c>original_id</c> keeps its key, as the connector keys that span
    /// (<c>ImportHelper.MirrorKey</c>).
    /// </para>
    /// </remarks>
    [WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Rewrites the original_id of the state spans the Nocturne Remote connector mirrored, which write-back never sends, and leaves any row that keeps a send fingerprint as it is.")]
    [NotOverlapSafe("Rewrites the original_id of existing state_spans rows. A build still serving mirrors the remote instance's spans under their unprefixed ids, and writes over the local connector's rows this migration separates.")]
    public partial class RekeyMirroredStateSpans : Migration
    {
        internal const string Prefix = "nocturneremote_";

        internal const string Source = "nocturne-remote-connector";

        internal static readonly string RekeySql = $$"""
            DO $$
            DECLARE
                t RECORD;
                spans bigint;
                blocks bigint;
            BEGIN
                FOR t IN SELECT id FROM tenants ORDER BY id LOOP
                    PERFORM set_config('app.current_tenant_id', t.id::text, true);

                    WITH keyed AS (
                        SELECT s.id, s.deleted_at IS NULL AS live, s.original_id, s.deleted_by_user,
                               s.writer_grant_id, s.deleted_at,
                               '{{Prefix}}' || CASE
                                   WHEN s.original_id IS NULL THEN s.id::text
                                   WHEN s.original_id ~ '{{LegacyIdCase.UuidShapedPattern}}' THEN lower(s.original_id)
                                   ELSE s.original_id
                               END AS rekeyed
                        FROM state_spans s
                        WHERE s.tenant_id = t.id
                          AND s.source = '{{Source}}'
                          AND s.category <> 'Profile'
                          AND s.write_back_sent_fingerprint IS NULL
                          AND (s.original_id IS NULL OR NOT starts_with(s.original_id, '{{Prefix}}'))
                          AND length('{{Prefix}}') + length(coalesce(s.original_id, s.id::text)) <= {{ColumnLengths.StateSpan.LegacyId}}
                    ),
                    ranked AS (
                        SELECT k.id, k.live, k.rekeyed,
                               row_number() OVER (PARTITION BY k.rekeyed, k.live ORDER BY k.id) AS rank
                        FROM keyed k
                    ),
                    still_blocked AS (
                        INSERT INTO recreation_blocks
                            (tenant_id, record_table, key_kind, key, data_source, writer_grant_id, deleted_at)
                        SELECT t.id, 'state_spans', 'legacy_id', k.original_id, '{{Source}}', k.writer_grant_id, k.deleted_at
                        FROM keyed k
                        WHERE k.deleted_by_user AND NOT k.live AND k.original_id IS NOT NULL
                        ON CONFLICT DO NOTHING
                    )
                    UPDATE state_spans s
                    SET original_id = r.rekeyed
                    FROM ranked r
                    WHERE s.tenant_id = t.id
                      AND s.id = r.id
                      AND (NOT r.live OR (r.rank = 1 AND NOT EXISTS (
                          SELECT 1 FROM state_spans h
                          WHERE h.tenant_id = t.id AND h.deleted_at IS NULL AND h.original_id = r.rekeyed)));
                    GET DIAGNOSTICS spans = ROW_COUNT;

                    INSERT INTO recreation_blocks
                        (tenant_id, record_table, key_kind, key, data_source, device, writer_grant_id, deleted_at)
                    SELECT b.tenant_id, b.record_table, b.key_kind,
                           '{{Prefix}}' || CASE
                               WHEN b.key ~ '{{LegacyIdCase.UuidShapedPattern}}' THEN lower(b.key)
                               ELSE b.key
                           END,
                           b.data_source, b.device, b.writer_grant_id, b.deleted_at
                    FROM recreation_blocks b
                    WHERE b.tenant_id = t.id
                      AND b.record_table = 'state_spans'
                      AND b.key_kind = 'legacy_id'
                      AND b.data_source = '{{Source}}'
                      AND NOT starts_with(b.key, '{{Prefix}}')
                    ON CONFLICT DO NOTHING;
                    GET DIAGNOSTICS blocks = ROW_COUNT;

                    IF spans + blocks > 0 THEN
                        RAISE NOTICE 'Mirrored state spans rekeyed in tenant %: % rows, % recreation blocks added', t.id, spans, blocks;
                    END IF;
                END LOOP;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RekeySql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
