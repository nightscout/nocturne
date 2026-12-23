using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary>
/// The one predicate for "a linked OIDC identity the holder can sign in with".
/// </summary>
/// <remarks>
/// A provider that is disabled, de-configured or whose stored client secret cannot be decrypted cannot
/// sign in, so an identity pointing at one is not a credential. Nor is a Nocturne Relay identity issued
/// to another client id than the relay row holds now: the relay's subjects are pairwise per instance
/// id, and connecting as a new instance changes every one of them. Every check that asks whether a
/// subject or tenant can sign in now must agree with this, or a locked-out account goes unnoticed (<see
/// cref="OrphanedSubjectFilter"/>). Whether a tenant is past first-run setup is a different question
/// (<see cref="SetupCredentialFilter"/>).
/// </remarks>
public static class WorkingOidcIdentityFilter
{
    /// <summary>
    /// The linked OIDC identities whose provider exists, is enabled, has no unreadable client secret and,
    /// for Nocturne Relay, holds the client id the identity was issued to.
    /// </summary>
    public static IQueryable<SubjectOidcIdentityEntity> WorkingOidcIdentities(
        this NocturneDbContext db) =>
        db.SubjectOidcIdentities.Where(i =>
            db.OidcProviders.Any(p => p.Id == i.ProviderId
                && p.IsEnabled
                && !p.ClientSecretUnreadable
                && (p.ProviderType != OidcProvider.NocturneRelayType || p.ClientId == i.ClientId)));

    /// <summary>The working identities (<see cref="WorkingOidcIdentities"/>) of Nocturne Relay.</summary>
    public static IQueryable<SubjectOidcIdentityEntity> WorkingRelayIdentities(this NocturneDbContext db) =>
        db.WorkingOidcIdentities().Where(i =>
            db.OidcProviders.Any(p => p.Id == i.ProviderId && p.ProviderType == OidcProvider.NocturneRelayType));

    /// <summary>
    /// The Nocturne Relay identities issued to the client id the relay row holds now, whether or not the
    /// row is enabled: the ones that work again when relay sign-in comes back on.
    /// </summary>
    /// <remarks>
    /// The owner rule reads these, not <see cref="WorkingRelayIdentities"/>. Turning relay sign-in off,
    /// or the plan lapsing, disables the row but keeps its client id, so a person given the owner role
    /// meanwhile would be an owner who signs in only through the relay once it is back on.
    /// </remarks>
    public static IQueryable<SubjectOidcIdentityEntity> RelayIdentitiesOfCurrentClient(this NocturneDbContext db) =>
        db.SubjectOidcIdentities.Where(i =>
            db.OidcProviders.Any(p => p.Id == i.ProviderId
                && p.ProviderType == OidcProvider.NocturneRelayType
                && p.ClientId == i.ClientId));

    /// <summary>
    /// The working identities (<see cref="WorkingOidcIdentities"/>) of every provider but Nocturne Relay:
    /// the ones that still sign their holder in when the relay is down or its plan ends.
    /// </summary>
    public static IQueryable<SubjectOidcIdentityEntity> WorkingIdentitiesBesideRelay(this NocturneDbContext db) =>
        db.WorkingOidcIdentities().Where(i =>
            !db.OidcProviders.Any(p => p.Id == i.ProviderId && p.ProviderType == OidcProvider.NocturneRelayType));

    /// <summary>Whether a loaded identity, with its provider, works: <see cref="WorkingOidcIdentities"/>, compiled.</summary>
    public static bool Works(SubjectOidcIdentityEntity identity) =>
        identity.Provider is { IsEnabled: true, ClientSecretUnreadable: false } provider
        && (provider.ProviderType != OidcProvider.NocturneRelayType || provider.ClientId == identity.ClientId);
}
