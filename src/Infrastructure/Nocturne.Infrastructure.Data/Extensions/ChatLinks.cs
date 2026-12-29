using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The reads of chat identity links by tenant and by member.
/// </summary>
public static class ChatLinks
{
    /// <summary>
    /// Every entry linking a chat account to <paramref name="tenantId"/>, on a context of any
    /// tenant, whether or not its subject is active. For what only lists or names a link; a read that
    /// delivers or routes through it uses <see cref="ReachableOfTenant"/>.
    /// </summary>
    public static IQueryable<ChatIdentityDirectoryEntry> OfTenant(NocturneDbContext db, Guid tenantId) =>
        db.ChatIdentityDirectory.Where(d => d.TenantId == tenantId);

    /// <summary>
    /// The entries of <see cref="OfTenant"/> whose subject is active (<see cref="ChatLinkSubjectFilter"/>),
    /// which is who an alert may be delivered to.
    /// </summary>
    public static IQueryable<ChatIdentityDirectoryEntry> ReachableOfTenant(NocturneDbContext db, Guid tenantId) =>
        OfTenant(db, tenantId).WithActiveSubject(db);

    /// <summary>
    /// The entries linking <paramref name="subjectId"/>'s chat accounts to <paramref name="tenantId"/>,
    /// whether or not the subject is active, since a removal takes them all away.
    /// </summary>
    public static IQueryable<ChatIdentityDirectoryEntry> OfMemberInTenant(
        NocturneDbContext db, Guid tenantId, Guid subjectId) =>
        db.ChatIdentityDirectory.Where(d => d.TenantId == tenantId && d.NocturneUserId == subjectId);

    /// <summary>
    /// The member each chat account of <paramref name="tenantId"/> belongs to, keyed by platform and
    /// platform user id, whether or not the subject is active. A direct message to a deactivated
    /// member's account names that member and is held back with them; without the link it would be
    /// taken for a typed destination and reach them until its stop.
    /// </summary>
    /// <param name="db">The context to read on.</param>
    /// <param name="tenantId">The tenant whose links are read.</param>
    /// <param name="ct">Cancels the read.</param>
    public static async Task<IReadOnlyDictionary<(string Platform, string PlatformUserId), Guid>> KeyMapOfTenantAsync(
        NocturneDbContext db, Guid tenantId, CancellationToken ct)
    {
        var map = new Dictionary<(string Platform, string PlatformUserId), Guid>();
        foreach (var link in await OfTenant(db, tenantId)
                     .AsNoTracking()
                     .Select(d => new { d.Platform, d.PlatformUserId, d.NocturneUserId })
                     .ToListAsync(ct))
            map.TryAdd((link.Platform, link.PlatformUserId), link.NocturneUserId);
        return map;
    }
}
