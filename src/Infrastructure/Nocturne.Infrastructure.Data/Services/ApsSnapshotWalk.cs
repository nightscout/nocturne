using Nocturne.Infrastructure.Data.Extensions;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// Walks a tenant's stored APS snapshots in pages along <c>(sys_updated_at, id)</c>, which
/// <c>ix_aps_snapshots_tenant_history</c> orders, for a one-off rewrite of them.
/// </summary>
/// <remarks>
/// Each page is one statement and commits on its own, so an interrupted run keeps every committed page. A
/// rewrite writes only the rows it changes and leaves <c>sys_updated_at</c> alone: a rerun writes nothing, the
/// walk does not meet its own writes, and v3 history does not resend documents whose projection is unchanged.
/// </remarks>
public static class ApsSnapshotWalk
{
    /// <summary>The rows of one page, as the <c>page</c> CTE a page statement starts with.</summary>
    internal const string PageCte = """
        page AS (
            SELECT id, sys_updated_at
            FROM aps_snapshots
            WHERE tenant_id = @tenant AND (sys_updated_at, id) > (@after_at, @after_id)
            ORDER BY sys_updated_at, id
            LIMIT @size)
        """;

    /// <summary>The last row of <see cref="PageCte"/>, which a page statement selects after its count of rows changed.</summary>
    internal const string LastOfPage =
        "(SELECT sys_updated_at, id FROM page ORDER BY sys_updated_at DESC, id DESC LIMIT 1) last";

    /// <summary>How far a walk got.</summary>
    /// <param name="Changed">Snapshots rewritten.</param>
    /// <param name="Next">The last row walked, to resume after; null once a page came back empty.</param>
    public readonly record struct Pass(int Changed, (DateTime At, Guid Id)? Next);

    /// <summary>
    /// Runs <paramref name="pageSql"/> a page at a time from after <paramref name="after"/> (the start when null),
    /// for up to <paramref name="maxPages"/> pages, each retried on a transient failure.
    /// </summary>
    /// <param name="db">A context pinned to <paramref name="tenantId"/>.</param>
    /// <param name="tenantId">The tenant whose snapshots to walk.</param>
    /// <param name="pageSql">
    /// A statement over <see cref="PageCte"/> that returns how many rows it changed and <see cref="LastOfPage"/>,
    /// or no row for an empty page.
    /// </param>
    /// <param name="after">A <see cref="Pass.Next"/> to resume after.</param>
    /// <param name="maxPages">Pages to walk before returning.</param>
    /// <param name="pageSize">Rows read per page.</param>
    /// <param name="pauseAfterWrite">The pause after a page that wrote; see <see cref="TenantSweepPaging.PauseAfterWrite"/>.</param>
    /// <param name="pauseAfterRead">The pause after a page that wrote nothing; see <see cref="TenantSweepPaging.PauseAfterRead"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<Pass> RunAsync(
        NocturneDbContext db,
        Guid tenantId,
        string pageSql,
        (DateTime At, Guid Id)? after,
        int maxPages,
        int pageSize,
        TimeSpan pauseAfterWrite,
        TimeSpan pauseAfterRead,
        CancellationToken ct)
    {
        var (afterAt, afterId) = after ?? (DateTime.UnixEpoch, Guid.Empty);
        var changed = 0;

        for (var pages = 0; pages < maxPages; pages++)
        {
            var page = await db.ExecuteInTransactionAsync(
                attemptCt => RunPageAsync(db, tenantId, pageSql, afterAt, afterId, pageSize, attemptCt),
                ct: ct);
            if (page is not { } read)
            {
                return new Pass(changed, null);
            }

            (afterAt, afterId) = (read.LastAt, read.LastId);
            changed += read.Changed;
            await Task.Delay(read.Changed > 0 ? pauseAfterWrite : pauseAfterRead, ct);
        }

        return new Pass(changed, (afterAt, afterId));
    }

    private static async Task<(int Changed, DateTime LastAt, Guid LastId)?> RunPageAsync(
        NocturneDbContext db,
        Guid tenantId,
        string pageSql,
        DateTime afterAt,
        Guid afterId,
        int pageSize,
        CancellationToken ct)
    {
        await using var command = db.TenantCommand(pageSql);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("after_at", afterAt);
        command.Parameters.AddWithValue("after_id", afterId);
        command.Parameters.AddWithValue("size", pageSize);

        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return ((int)reader.GetInt64(0), reader.GetDateTime(1), reader.GetGuid(2));
    }
}
