using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>The public year-in-review links a member made, read for the stop of what they made when they are removed.</summary>
public static class WrappedLinksMadeBy
{
    /// <summary>
    /// The ids of the links <paramref name="makerSubjectId"/> made on <paramref name="tenantId"/> that are live at
    /// <paramref name="now"/>, with one <see cref="AuthAuditEventType.WrappedLinkRevoked"/> row staged on
    /// <paramref name="unit"/> for each, naming the member. The caller revokes them in the same commit. Saves nothing.
    /// </summary>
    public static async Task<IReadOnlyList<Guid>> StageMemberRemovalAuditAsync(
        DbUnitOfWork unit, Guid tenantId, Guid makerSubjectId, DateTime now, CancellationToken ct)
    {
        var made = await unit.Context.WrappedLinks
            .Where(l => l.TenantId == tenantId && l.CreatedBySubjectId == makerSubjectId && l.RevokedAt == null && l.ExpiresAt > now)
            .OrderBy(l => l.CreatedAt)
            .Select(l => l.Id)
            .ToListAsync(ct);
        foreach (var link in made)
            MemberAccessAudit.StageWrappedLinkRevoked(unit.Context, tenantId, makerSubjectId, link);
        return made;
    }
}
