using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Models;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Keys the state spans the Nocturne Remote connector mirrored, live and deleted, and the recreation blocks of
    /// the ones erased, as the connector now writes them: its prefix and the id the remote names the span by, the
    /// original id in its stored case (<see cref="LegacyIdCase.Stored"/>), or the row id of a span stored with
    /// none, which is the remote's row id. A Profile span keeps its id, which its profile activation is keyed by.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A prefixed key is new to the tenant, so a live row takes it unless a live row already holds it or another
    /// live row of the batch takes it first (two ids in two cases of one uuid). That row keeps its key, and the
    /// connector writes the span under the new key beside it, where the duplicate linker groups the two. A block
    /// whose new key a block already holds is dropped, since that block already refuses the key.
    /// </para>
    /// <para>
    /// No row write-back sent is rekeyed. Write-back sends the treatments the v1 and v3 APIs and the connectors'
    /// treatment publishes write, and the connector's state spans reach the store through neither, but a row that
    /// keeps a send fingerprint is left as it is so the copy upstream stays named by its id.
    /// </para>
    /// <para>
    /// The rows keep <c>sys_updated_at</c>: a v3 client that read a span under its old id holds that copy either way,
    /// and announcing the row would add a second copy under the new id. Running it again changes nothing: every
    /// key it writes starts with the prefix, and a key that does is left alone.
    /// </para>
    /// </remarks>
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
                        SELECT s.id, s.deleted_at IS NULL AS live,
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
                    ),
                    ranked AS (
                        SELECT k.id, k.live, k.rekeyed,
                               row_number() OVER (PARTITION BY k.rekeyed, k.live ORDER BY k.id) AS rank
                        FROM keyed k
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

                    WITH keyed AS (
                        SELECT b.key,
                               '{{Prefix}}' || CASE
                                   WHEN b.key ~ '{{LegacyIdCase.UuidShapedPattern}}' THEN lower(b.key)
                                   ELSE b.key
                               END AS rekeyed
                        FROM recreation_blocks b
                        WHERE b.tenant_id = t.id
                          AND b.record_table = 'state_spans'
                          AND b.key_kind = 'legacy_id'
                          AND b.data_source = '{{Source}}'
                          AND NOT starts_with(b.key, '{{Prefix}}')
                    ),
                    ranked AS (
                        SELECT k.key, k.rekeyed,
                               row_number() OVER (PARTITION BY k.rekeyed ORDER BY k.key) AS rank,
                               EXISTS (
                                   SELECT 1 FROM recreation_blocks h
                                   WHERE h.tenant_id = t.id AND h.record_table = 'state_spans'
                                     AND h.key_kind = 'legacy_id' AND h.key = k.rekeyed) AS held
                        FROM keyed k
                    ),
                    dropped AS (
                        DELETE FROM recreation_blocks b
                        USING ranked r
                        WHERE b.tenant_id = t.id AND b.record_table = 'state_spans' AND b.key_kind = 'legacy_id'
                          AND b.key = r.key AND (r.held OR r.rank > 1)
                        RETURNING b.key
                    )
                    UPDATE recreation_blocks b
                    SET key = r.rekeyed
                    FROM ranked r
                    WHERE b.tenant_id = t.id AND b.record_table = 'state_spans' AND b.key_kind = 'legacy_id'
                      AND b.key = r.key AND NOT r.held AND r.rank = 1;
                    GET DIAGNOSTICS blocks = ROW_COUNT;

                    IF spans + blocks > 0 THEN
                        RAISE NOTICE 'Mirrored state spans rekeyed in tenant %: % rows, % recreation blocks', t.id, spans, blocks;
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
