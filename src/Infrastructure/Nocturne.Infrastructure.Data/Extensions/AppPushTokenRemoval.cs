using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>Stages the removal of push tokens that must get no more pushes. The caller saves.</summary>
public static class AppPushTokenRemoval
{
    /// <summary>
    /// Stages the removal of every push token registered under <paramref name="grantIds"/>. A revocation only stamps the
    /// grant, so the cascade of its row never runs.
    /// </summary>
    /// <remarks>
    /// Called inside the caller's transaction, on the grants' tenant. The grants are held to its commit, so a
    /// registration that came first is removed here, and one that comes later finds the grant as this change left it.
    /// </remarks>
    public static async Task RemovePushTokensOfGrantsAsync(
        this NocturneDbContext db, IReadOnlyCollection<Guid> grantIds, CancellationToken ct)
    {
        if (grantIds.Count == 0)
            return;

        var ids = grantIds.ToArray();
        await db.HoldGrantsAsync(ids, ct);
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM app_push_tokens WHERE grant_id = ANY({ids}) ORDER BY id FOR UPDATE", ct);
        db.StagePushTokenRemoval(await db.AppPushTokens.Where(t => ids.Contains(t.GrantId)).ToListAsync(ct));
    }

    /// <summary>
    /// Locks the rows of <paramref name="grantIds"/>. A change that also locks refresh tokens of a grant takes this first,
    /// the order in which a revocation takes them.
    /// </summary>
    internal static async Task HoldGrantsAsync(this NocturneDbContext db, Guid[] grantIds, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM oauth_grants WHERE id = ANY({grantIds}) ORDER BY id FOR NO KEY UPDATE", ct);
    }

    /// <summary>
    /// Stages the removal of <paramref name="tokens"/> with an audit row for each. The save records the removals of a
    /// person or an app itself, and none that the system makes, so those get their row here.
    /// </summary>
    internal static void StagePushTokenRemoval(this NocturneDbContext db, IReadOnlyCollection<AppPushTokenEntity> tokens)
    {
        db.AppPushTokens.RemoveRange(tokens);
        if (!db.AuditContext.IsSystemMutation())
            return;

        var now = db.NowAtStoredPrecision();
        db.MutationAuditLog.AddRange(tokens.Select(token => MutationAuditLogEntity.Create(
            token.TenantId, db.AuditContext, MutationAuditInterceptor.EntityName(typeof(AppPushTokenEntity)), token.Id,
            "delete", MutationAuditInterceptor.BuildDeleteSnapshot(db.Entry(token)), now)));
    }
}
