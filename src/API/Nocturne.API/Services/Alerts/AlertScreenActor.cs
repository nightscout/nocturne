using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The alert screen, such as a TV, behind a credential. It is the actor of what is done there, and not its owner:
/// anyone in the room holds its remote. It is an <see cref="AlertActorKind.App"/> here, since an older version of
/// Nocturne has to read the stored kind.
/// </summary>
internal static class AlertScreenActor
{
    /// <summary>The alert screen that <paramref name="grantId"/> was given to, or null for any other credential.</summary>
    public static async Task<AlertActor?> OfGrantAsync(NocturneDbContext db, Guid? grantId, CancellationToken ct)
    {
        if (grantId is not { } grant)
            return null;

        var devices = await db.ClientDevices.AsNoTracking()
            .Where(d => d.GrantId == grant)
            .Select(d => new { d.Kind, d.Label })
            .ToListAsync(ct);
        return devices.Find(d => DeviceKinds.IsAlertScreen(d.Kind)) is { } screen
            ? new AlertActor(AlertActorKind.App, grant, screen.Label ?? "TV")
            : null;
    }

    /// <summary>As <see cref="OfGrantAsync"/>, for the credential of the scope that <paramref name="db"/> serves.</summary>
    public static Task<AlertActor?> OfScopeAsync(NocturneDbContext db, CancellationToken ct) =>
        OfGrantAsync(db, db.AuditContext.GrantId(), ct);
}
