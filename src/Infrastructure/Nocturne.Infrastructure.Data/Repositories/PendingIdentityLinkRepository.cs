using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="IPendingIdentityLinkRepository"/> over <c>pending_identity_links</c>, one platform
/// context per call. Relational providers only: consumption is a <c>DELETE</c>, so the database
/// decides which of two concurrent redemptions wins.
/// </summary>
public class PendingIdentityLinkRepository : IPendingIdentityLinkRepository
{
    private readonly INocturneDbContextFactory _contexts;

    public PendingIdentityLinkRepository(INocturneDbContextFactory contexts)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
    }

    /// <inheritdoc/>
    public virtual async Task<Guid> CreateAsync(PendingIdentityLink link, CancellationToken ct)
    {
        await using var db = await _contexts.CreatePlatformAsync(ct);
        var entity = new PendingIdentityLinkEntity
        {
            Id = Guid.CreateVersion7(),
            SubjectId = link.SubjectId,
            ProviderId = link.ProviderId,
            OidcSubjectId = link.OidcSubjectId,
            Issuer = link.Issuer,
            Email = link.Email,
            BoundTenantId = link.BoundTenantId,
            CreatedAt = DateTime.SpecifyKind(link.CreatedAt, DateTimeKind.Utc),
            ExpiresAt = DateTime.SpecifyKind(link.ExpiresAt, DateTimeKind.Utc),
        };
        db.PendingIdentityLinks.Add(entity);
        await db.SaveChangesAsync(ct);
        return entity.Id;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The row is read, then deleted by id: only the call whose delete removed it returns it, so a
    /// concurrent redemption that read the same row gets null.
    /// </remarks>
    public virtual async Task<PendingIdentityLink?> ConsumeAsync(Guid id, DateTime now, CancellationToken ct)
    {
        var at = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        await using var db = await _contexts.CreatePlatformAsync(ct);
        var row = await db.PendingIdentityLinks.AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == id && l.ExpiresAt > at, ct);
        if (row is null)
            return null;

        var deleted = await db.PendingIdentityLinks.Where(l => l.Id == id).ExecuteDeleteAsync(ct);
        return deleted == 1
            ? new PendingIdentityLink(
                row.SubjectId, row.ProviderId, row.OidcSubjectId, row.Issuer, row.Email,
                row.BoundTenantId, row.CreatedAt, row.ExpiresAt)
            : null;
    }

    /// <inheritdoc/>
    public virtual async Task<int> DeleteExpiredAsync(DateTime cutoff, int batchSize, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);

        var before = DateTime.SpecifyKind(cutoff, DateTimeKind.Utc);
        await using var db = await _contexts.CreatePlatformAsync(ct);
        return await db.PendingIdentityLinks
            .Where(l => l.ExpiresAt < before)
            .OrderBy(l => l.ExpiresAt)
            .Take(batchSize)
            .ExecuteDeleteAsync(ct);
    }
}
