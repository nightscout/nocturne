namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// Rewrites stored APS snapshots into the shape <c>ApsSnapshotCurves</c> in the API writes and
/// reads: curves the <c>predicted_*</c> columns hold leave the command blobs, Loop's copies of
/// <c>loop.recommended</c>, <c>loop.enacted</c> and <c>loop.predicted.values</c> go, a default curve
/// that copies the IOB curve goes (<see cref="Mappers.V4.ApsSnapshotMapper.DefaultIsIobCurve"/>), and
/// null-valued keys go.
/// </summary>
/// <remarks>
/// A page (<see cref="ApsSnapshotWalk"/>) computes the new values in the UPDATE's own SET and WHERE from the
/// target row, so a row an upload changes mid-statement is rewritten from the upload's version rather than
/// overwritten with a rewrite of the version it replaced.
/// </remarks>
public static class ApsSnapshotCurvesRewriter
{
    /// <summary>The curves the <c>predicted_*</c> columns hold, as a command's <c>predBGs</c> carries them.</summary>
    public const string Curves = """
        NULLIF(jsonb_strip_nulls(jsonb_build_object(
            'IOB', predicted_iob_json, 'ZT', predicted_zt_json,
            'COB', predicted_cob_json, 'UAM', predicted_uam_json)), '{}'::jsonb)
        """;

    private static readonly string OrefSuggested = StripCommand("a.suggested_json");
    private static readonly string OrefEnacted = StripCommand("a.enacted_json");

    private const string OrefDefault = """
        CASE WHEN a.aps_system <> 'Trio' AND a.predicted_default_json = a.predicted_iob_json
             THEN NULL ELSE a.predicted_default_json END
        """;

    private const string LoopSuggested =
        "CASE WHEN a.suggested_json = a.loop_json -> 'recommended' THEN NULL ELSE a.suggested_json END";

    private const string LoopEnacted =
        "CASE WHEN a.enacted_json = a.loop_json -> 'enacted' THEN NULL ELSE a.enacted_json END";

    private const string LoopLoop = """
        jsonb_strip_nulls(CASE WHEN a.loop_json #> '{predicted,values}' = a.predicted_default_json
                               THEN a.loop_json #- '{predicted,values}' ELSE a.loop_json END)
        """;

    private static readonly string PageSql = $$"""
        WITH {{ApsSnapshotWalk.PageCte}},
        oref AS (
            UPDATE aps_snapshots a
            SET suggested_json = {{Kept("a.suggested_json", OrefSuggested)}},
                enacted_json = {{Kept("a.enacted_json", OrefEnacted)}},
                predicted_default_json = {{OrefDefault}}
            FROM page
            WHERE a.id = page.id
              AND a.loop_json IS NULL
              AND (a.suggested_json ? 'predBGs' OR a.enacted_json ? 'predBGs'
                   OR a.predicted_default_json = a.predicted_iob_json)
              AND (a.suggested_json IS DISTINCT FROM {{OrefSuggested}}
                   OR a.enacted_json IS DISTINCT FROM {{OrefEnacted}}
                   OR a.predicted_default_json IS DISTINCT FROM {{OrefDefault}})
            RETURNING 1),
        loop AS (
            UPDATE aps_snapshots a
            SET suggested_json = {{LoopSuggested}}, enacted_json = {{LoopEnacted}},
                loop_json = {{Kept("a.loop_json", LoopLoop)}}
            FROM page
            WHERE a.id = page.id
              AND a.loop_json IS NOT NULL
              AND (a.suggested_json IS NOT NULL OR a.enacted_json IS NOT NULL
                   OR a.loop_json #> '{predicted,values}' IS NOT NULL)
              AND (a.suggested_json IS DISTINCT FROM {{LoopSuggested}}
                   OR a.enacted_json IS DISTINCT FROM {{LoopEnacted}}
                   OR a.loop_json IS DISTINCT FROM {{LoopLoop}})
            RETURNING 1)
        SELECT (SELECT count(*) FROM oref) + (SELECT count(*) FROM loop), last.sys_updated_at, last.id
        FROM {{ApsSnapshotWalk.LastOfPage}}
        """;

    /// <summary>
    /// Rewrites the snapshots of the tenant <paramref name="db"/> is pinned to, by <see cref="ApsSnapshotWalk"/>.
    /// </summary>
    /// <inheritdoc cref="ApsSnapshotWalk.RunAsync" path="/param"/>
    public static Task<ApsSnapshotWalk.Pass> RewriteTenantAsync(
        NocturneDbContext db,
        Guid tenantId,
        (DateTime At, Guid Id)? after,
        int maxPages,
        int pageSize,
        TimeSpan pauseAfterWrite,
        TimeSpan pauseAfterRead,
        CancellationToken ct) =>
        ApsSnapshotWalk.RunAsync(db, tenantId, PageSql, after, maxPages, pageSize, pauseAfterWrite, pauseAfterRead, ct);

    /// <summary>
    /// The rewrite of <paramref name="column"/>, or the stored value when the rewrite equals it: a value
    /// the rewrite rebuilds is a new datum, which PostgreSQL compresses and TOASTs again even when it is equal.
    /// </summary>
    private static string Kept(string column, string rewrite) =>
        $"CASE WHEN {column} IS DISTINCT FROM {rewrite} THEN {rewrite} ELSE {column} END";

    private static string StripCommand(string column) => $$"""
        CASE WHEN jsonb_strip_nulls({{column}} -> 'predBGs') = {{Curves}} THEN jsonb_strip_nulls({{column}} - 'predBGs')
             WHEN {{column}} -> 'predBGs' = 'null'::jsonb AND {{Curves}} IS NOT NULL
                 THEN jsonb_strip_nulls({{column}}) || '{"predBGs": null}'::jsonb
             ELSE jsonb_strip_nulls({{column}}) END
        """;
}
