using Nocturne.Core.Models.Authorization;

namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// Stores the OIDC and OAuth2 identity providers an instance signs in through. Secrets cross as
/// ciphertext only: the service holding the key encrypts before a write and decrypts after a read.
/// </summary>
/// <remarks>
/// <c>oidc_providers</c> is not tenant-scoped and carries no policy, so every method runs as the
/// scope's reader, or on the caller's unit; the startup sync resolves its repository in a scope of
/// its own, which reads as no one.
/// </remarks>
public interface IOidcProviderRepository
{
    /// <summary>Every provider, or with <paramref name="enabledOnly"/> the enabled ones, by display order then name.</summary>
    Task<IReadOnlyList<OidcProviderRecord>> ListAsync(bool enabledOnly, CancellationToken ct);

    /// <summary>The provider with <paramref name="providerId"/>; null when there is none.</summary>
    Task<OidcProviderRecord?> GetAsync(Guid providerId, CancellationToken ct);

    /// <summary>
    /// The id of the provider whose issuer is <paramref name="provider"/>'s, matched as
    /// <see cref="SyncConfiguredAsync"/> matches them (both sides in stored form, preferring a row
    /// already stored in that form), or, when there is none, of <paramref name="provider"/> stored
    /// with its issuer in that form. It runs in the caller's unit under the lock
    /// <see cref="SyncConfiguredAsync"/> holds, so a sync running at the same time reads the row this
    /// one stores, or this one reads the row the sync stored.
    /// </summary>
    /// <exception cref="InvalidOperationException">The repository is not on a unit, whose transaction holds the lock to the commit.</exception>
    Task<Guid> FindOrCreateByIssuerAsync(NewOidcProvider provider, CancellationToken ct);

    /// <summary>Stores a provider and returns its id.</summary>
    Task<Guid> CreateAsync(NewOidcProvider provider, CancellationToken ct);

    /// <summary>Applies <paramref name="edit"/>; null when there is none.</summary>
    Task<OidcProviderRecord?> UpdateAsync(Guid providerId, OidcProviderEdit edit, CancellationToken ct);

    /// <summary>Deletes the provider; false when there is none.</summary>
    Task<bool> DeleteAsync(Guid providerId, CancellationToken ct);

    /// <summary>Enables or disables the provider; false when there is none.</summary>
    Task<bool> SetEnabledAsync(Guid providerId, bool enabled, CancellationToken ct);

    /// <summary>
    /// Replaces the stored client secret <paramref name="stored"/> with <paramref name="secret"/>, which
    /// may be the same bytes, and records whether it is unreadable. False, and nothing is written, when
    /// the provider holds another secret by now.
    /// </summary>
    Task<bool> ReplaceSecretAsync(Guid providerId, byte[] stored, byte[] secret, bool unreadable, CancellationToken ct);

    /// <summary>
    /// Keeps the discovery document fetched from <paramref name="issuerUrl"/> at <paramref name="cachedAt"/>;
    /// false when no such provider holds that issuer.
    /// </summary>
    Task<bool> CacheDiscoveryDocumentAsync(Guid providerId, string issuerUrl, string documentJson, DateTime cachedAt, CancellationToken ct);

    /// <summary>
    /// Makes the stored providers match <paramref name="configured"/>, each of which names the id a
    /// new row takes. Every configured provider is matched to its row by that id first; one with no
    /// such row then takes a row with its stored issuer (both sides in stored form) that no other
    /// provider kept, preferring a row whose issuer is already in stored form. The row it finds
    /// keeps its own id and its linked identities, and takes the configured values and its issuer
    /// in stored form. A provider with no row is added, and an enabled row not among them is
    /// disabled, in one save. Stored secrets, claim mappings and discovery documents are left as
    /// they are. An existing row whose values are unchanged is recorded as updated at
    /// <paramref name="now"/>.
    /// </summary>
    /// <returns>The id of the row of each configured provider, by its issuer in stored form: the ids to serve.</returns>
    Task<IReadOnlyDictionary<string, Guid>> SyncConfiguredAsync(IReadOnlyList<NewOidcProvider> configured, DateTime now, CancellationToken ct);

    /// <summary>
    /// Writes the one row Nocturne Relay signs in through (<see cref="OidcProvider.NocturneRelayType"/>):
    /// the row that holds <paramref name="issuer"/>, else the relay row, else a new one. It takes
    /// <paramref name="clientId"/> and signs in only when <paramref name="enabled"/>; a null client id
    /// keeps the stored one. Another relay row is disabled. No row is added only to be disabled. Holds
    /// the lock <see cref="SyncConfiguredAsync"/> holds, which leaves the relay row alone.
    /// </summary>
    Task SaveNocturneRelayAsync(string issuer, string? clientId, bool enabled, DateTime now, CancellationToken ct);

    /// <summary>
    /// The Nocturne Relay row (<see cref="OidcProvider.NocturneRelayType"/>) stored under
    /// <paramref name="issuer"/> in its stored form; null when there is none.
    /// </summary>
    Task<OidcProviderRecord?> FindNocturneRelayAsync(string issuer, CancellationToken ct);

    /// <summary>When any provider was last updated; null when there is none.</summary>
    Task<DateTime?> LastModifiedAsync(CancellationToken ct);
}
