using System.Globalization;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// Fills an empty <c>target_bg</c> on the stored Trio snapshots from the command each keeps, by the rules of
/// <see cref="ApsStoredColumns.FreshestCommand"/> and <see cref="ApsStoredColumns.TargetMgdl"/>.
/// </summary>
/// <remarks>
/// <para>
/// Where both commands are stored and a timestamp is not ISO with a zone, as Trio sends it, SQL cannot say which is
/// the freshest, and the row stays empty. So does one whose command names no target: an empty target is no sign of
/// work left, only the position of <see cref="ApsSnapshotWalk"/> is.
/// </para>
/// <para>
/// The target is read from the row the UPDATE locked, for the reason <see cref="ApsSnapshotCurvesRewriter"/> gives.
/// </para>
/// </remarks>
public static class TrioTargetBackfill
{
    private static readonly string Target = $$"""
        (SELECT CASE WHEN sent.value < {{Number(ApsStoredColumns.MmolTargetCeiling)}}
                     THEN sent.value * {{Number(GlucoseConstants.MgdlPerMmol)}}::double precision
                     ELSE sent.value END
         FROM (SELECT CASE
                   WHEN jsonb_typeof(a.enacted_json) IS DISTINCT FROM 'object' THEN a.suggested_json
                   WHEN jsonb_typeof(a.suggested_json) IS DISTINCT FROM 'object' THEN a.enacted_json
                   WHEN NOT {{Readable("a.enacted_json")}} OR NOT {{Readable("a.suggested_json")}} THEN NULL
                   WHEN (a.suggested_json ->> 'timestamp')::timestamptz
                        > COALESCE((a.enacted_json ->> 'timestamp')::timestamptz, '-infinity') THEN a.suggested_json
                   ELSE a.enacted_json END AS command) freshest
         CROSS JOIN LATERAL (VALUES (1, freshest.command -> 'targetBG'),
                                    (2, freshest.command -> '{{ApsStoredColumns.CurrentTargetName}}'),
                                    (3, freshest.command -> '{{ApsStoredColumns.TargetBgName}}')) AS keys(rank, json)
         CROSS JOIN LATERAL (
             SELECT CASE WHEN jsonb_typeof(keys.json) = 'number'
                              AND pg_input_is_valid(keys.json #>> '{}', 'double precision')
                         THEN (keys.json #>> '{}')::double precision END AS value) sent
         WHERE sent.value > 0
         ORDER BY keys.rank
         LIMIT 1)
        """;

    private static readonly string PageSql = LiveRows.Expand($$"""
        WITH {{ApsSnapshotWalk.PageCte}},
        filled AS (
            UPDATE aps_snapshots a
            SET target_bg = {{Target}}
            FROM page
            WHERE a.id = page.id AND LIVE_ROWS(a)
              AND a.aps_system = 'Trio' AND a.target_bg IS NULL AND {{Target}} IS NOT NULL
            RETURNING 1)
        SELECT (SELECT count(*) FROM filled), last.sys_updated_at, last.id
        FROM {{ApsSnapshotWalk.LastOfPage}}
        """,
        // Stryker disable once String : the tenant parameter name is read only by Postgres, which the integration tests exercise and Stryker.NET does not run
        "@tenant",
        "a");

    /// <summary>
    /// Fills the targets of the tenant <paramref name="db"/> is pinned to, by <see cref="ApsSnapshotWalk"/>.
    /// </summary>
    /// <inheritdoc cref="ApsSnapshotWalk.RunAsync" path="/param"/>
    public static Task<ApsSnapshotWalk.Pass> FillTenantAsync(
        NocturneDbContext db,
        Guid tenantId,
        (DateTime At, Guid Id)? after,
        int maxPages,
        int pageSize,
        TimeSpan pauseAfterWrite,
        TimeSpan pauseAfterRead,
        CancellationToken ct) =>
        ApsSnapshotWalk.RunAsync(db, tenantId, PageSql, after, maxPages, pageSize, pauseAfterWrite, pauseAfterRead, ct);

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>
    /// Whether a command has no timestamp, or one that the cast reads as <see cref="UploaderTimestamp"/> does.
    /// </summary>
    private static string Readable(string command) => $$"""
        COALESCE({{command}} ->> 'timestamp' ~ '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d{1,6})?(Z|[+-]\d\d:\d\d)$'
                 AND pg_input_is_valid({{command}} ->> 'timestamp', 'timestamptz'), true)
        """;
}
