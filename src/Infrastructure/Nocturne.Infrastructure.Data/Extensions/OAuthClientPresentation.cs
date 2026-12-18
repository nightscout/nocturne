using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The entity-side entry points to <see cref="KnownOAuthClients.Present"/>: a read that builds a
/// client from a stored row calls <see cref="Presented"/>, and a read that needs only a grant's
/// client name calls <see cref="ReadGrantClientsAsync"/>.
/// </summary>
internal static class OAuthClientPresentation
{
    public static PresentedClientIdentity Presented(this OAuthClientEntity client) =>
        KnownOAuthClients.Present(
            client.IsKnown, client.SoftwareId, client.DisplayName, client.ClientName, client.ClientUri, client.LogoUri);

    /// <summary>
    /// Each grant's label and its client's presented identity, from only the client columns that
    /// decide the name. The client is null when the grant has none or the tenant filter hides it.
    /// </summary>
    public static async Task<Dictionary<Guid, GrantClientIdentity>> ReadGrantClientsAsync(
        this NocturneDbContext db, IReadOnlyCollection<Guid> grantIds, CancellationToken ct)
    {
        var rows = await db.OAuthGrants.AsNoTracking()
            .Where(g => grantIds.Contains(g.Id))
            .Select(g => new
            {
                g.Id,
                g.Label,
                Client = g.Client == null
                    ? null
                    : new OAuthClientEntity
                    {
                        IsKnown = g.Client.IsKnown,
                        SoftwareId = g.Client.SoftwareId,
                        DisplayName = g.Client.DisplayName,
                        ClientName = g.Client.ClientName,
                    },
            })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => new GrantClientIdentity(r.Label, r.Client?.Presented()));
    }
}

/// <summary>A grant's own label and the identity its client is shown with.</summary>
internal readonly record struct GrantClientIdentity(string? Label, PresentedClientIdentity? Client);
