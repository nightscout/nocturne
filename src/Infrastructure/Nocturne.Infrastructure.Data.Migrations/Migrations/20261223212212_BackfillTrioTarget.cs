using System.Globalization;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Fills an empty <c>target_bg</c> on the stored Trio snapshots from the command it kept, by the rules of
    /// <see cref="ApsStoredColumns.FreshestCommand"/> and <see cref="ApsStoredColumns.TargetMgdl"/>.
    /// </summary>
    /// <remarks>
    /// Where both commands are stored and a timestamp is not ISO with a zone, as Trio sends it, SQL cannot say which is
    /// the freshest, and the row stays empty. <c>sys_updated_at</c> is the paging key (<see cref="PagedTenantSql"/>), so
    /// it is left as it is. Running it again changes nothing. The page's bounds stand on the updated table too: without
    /// them the planner can read the whole table for every page.
    /// </remarks>
    [NotOverlapSafe("Fills target_bg on existing aps_snapshots rows. An older version still serving leaves it empty on the Trio snapshots it writes meanwhile, which this migration does not revisit.")]
    [WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets aps_snapshots.target_bg, where it was null, from the command the row stores. A served device status takes the target from that command, not from the column, so the upstream document is the same. sys_updated_at is left alone; no identity column.")]
    public partial class BackfillTrioTarget : Migration
    {
        internal const int PageSize = 20_000;

        private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        internal static string UpSql(int pageSize = PageSize) => PagedTenantSql.ForTable("aps_snapshots", $$"""
            UPDATE aps_snapshots s
            SET target_bg = found.target
            FROM (
                SELECT stored.id, first_sent.target
                FROM (
                    SELECT id, CASE
                        WHEN jsonb_typeof(enacted_json) IS DISTINCT FROM 'object' THEN suggested_json
                        WHEN jsonb_typeof(suggested_json) IS DISTINCT FROM 'object' THEN enacted_json
                        WHEN NOT {{Readable("enacted_json")}} OR NOT {{Readable("suggested_json")}} THEN NULL
                        WHEN (suggested_json ->> 'timestamp')::timestamptz
                             > COALESCE((enacted_json ->> 'timestamp')::timestamptz, '-infinity') THEN suggested_json
                        ELSE enacted_json END AS command
                    FROM aps_snapshots
                    WHERE tenant_id = t.id
                      AND (sys_updated_at, id) > (after_at, after_id) AND (sys_updated_at, id) <= (last_at, last_id)
                      AND aps_system = 'Trio' AND deleted_at IS NULL AND target_bg IS NULL) stored
                CROSS JOIN LATERAL (
                    SELECT CASE WHEN sent.value < {{Number(ApsStoredColumns.MmolTargetCeiling)}}
                                THEN sent.value * {{Number(GlucoseConstants.MgdlPerMmol)}}::double precision
                                ELSE sent.value END AS target
                    FROM (VALUES (1, stored.command -> 'targetBG'),
                                 (2, stored.command -> '{{ApsStoredColumns.CurrentTargetName}}'),
                                 (3, stored.command -> '{{ApsStoredColumns.TargetBgName}}')) AS keys(rank, json)
                    CROSS JOIN LATERAL (
                        SELECT CASE WHEN jsonb_typeof(keys.json) = 'number'
                                         AND pg_input_is_valid(keys.json #>> '{}', 'double precision')
                                    THEN (keys.json #>> '{}')::double precision END AS value) sent
                    WHERE sent.value > 0
                    ORDER BY keys.rank
                    LIMIT 1) first_sent) found
            WHERE s.tenant_id = t.id AND s.id = found.id AND s.target_bg IS NULL
              AND (s.sys_updated_at, s.id) > (after_at, after_id) AND (s.sys_updated_at, s.id) <= (last_at, last_id);
            """, pageSize, "Trio targets filled in aps_snapshots");

        /// <summary>
        /// Whether a command has no timestamp, or one that the cast reads as
        /// <see cref="UploaderTimestamp"/> does.
        /// </summary>
        private static string Readable(string command) => $$"""
            COALESCE({{command}} ->> 'timestamp' ~ '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d{1,6})?(Z|[+-]\d\d:\d\d)$'
                     AND pg_input_is_valid({{command}} ->> 'timestamp', 'timestamptz'), true)
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(UpSql(), suppressTransaction: true);
        }

        /// <summary>Leaves the targets: an earlier version reads the column as mg/dL too.</summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
