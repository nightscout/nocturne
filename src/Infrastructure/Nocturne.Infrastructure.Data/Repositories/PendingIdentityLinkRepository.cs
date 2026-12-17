using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// <see cref="IPendingIdentityLinkRepository"/> over <c>pending_identity_links</c>, one platform
/// context per call. Relational providers only: an answer is a <c>DELETE</c>, so the database
/// decides which of two concurrent ones wins.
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
            LoginName = link.AccountName?.LoginName,
            DisplayName = link.AccountName?.DisplayName,
            BoundTenantId = link.BoundTenantId,
            CreatedAt = DateTime.SpecifyKind(link.CreatedAt, DateTimeKind.Utc),
            ExpiresAt = DateTime.SpecifyKind(link.ExpiresAt, DateTimeKind.Utc),
        };
        db.PendingIdentityLinks.Add(entity);
        await db.SaveChangesAsync(ct);
        return entity.Id;
    }

    /// <inheritdoc/>
    public virtual async Task<PendingIdentityLink?> FindAsync(Guid id, DateTime now, CancellationToken ct)
    {
        var at = DateTime.SpecifyKind(now, DateTimeKind.Utc);
        await using var db = await _contexts.CreatePlatformAsync(ct);
        return await db.PendingIdentityLinks.AsNoTracking()
            .Where(l => l.Id == id && l.ExpiresAt > at)
            .Select(l => new PendingIdentityLink(
                l.SubjectId, l.ProviderId, l.OidcSubjectId, l.Issuer, l.Email,
                l.LoginName == null && l.DisplayName == null ? null : new OidcAccountName(l.LoginName, l.DisplayName),
                l.BoundTenantId, l.CreatedAt, l.ExpiresAt))
            .FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var db = await _contexts.CreatePlatformAsync(ct);
        return await db.PendingIdentityLinks.Where(l => l.Id == id).ExecuteDeleteAsync(ct) == 1;
    }

    /// <inheritdoc/>
    public virtual async Task<int> DeleteForSubjectAsync(Guid subjectId, CancellationToken ct)
    {
        await using var db = await _contexts.CreatePlatformAsync(ct);
        return await db.PendingIdentityLinks.Where(l => l.SubjectId == subjectId).ExecuteDeleteAsync(ct);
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
