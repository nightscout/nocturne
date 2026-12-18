using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// The id of the <c>oidc_providers</c> row of each configured provider, as the startup sync left
/// it: the one answer to which row serves a configured issuer, for config-managed reads and for a
/// provisioned owner's identity. The sync keeps an existing row under its own id when it matches by
/// issuer, and may leave a configured provider with no row, so an id cannot be computed from the
/// issuer or found again by it. Empty until the sync has run.
/// </summary>
public sealed class ConfiguredOidcProviderIds
{
    private volatile Snapshot _snapshot = new(new HashSet<string>(), new Dictionary<string, Guid>());

    private sealed record Snapshot(IReadOnlySet<string> Configured, IReadOnlyDictionary<string, Guid> Ids);

    /// <summary>Takes the sync's result: the issuers it was given and the row it gave each, all in stored form.</summary>
    public void Replace(IEnumerable<string> configuredIssuers, IReadOnlyDictionary<string, Guid> ids) =>
        _snapshot = new Snapshot(configuredIssuers.ToHashSet(StringComparer.Ordinal), ids);

    /// <summary>The row id of the provider configured at <paramref name="issuerUrl"/>; false when the sync gave it none.</summary>
    public bool TryGet(string issuerUrl, out Guid id) => _snapshot.Ids.TryGetValue(OidcIssuer.Stored(issuerUrl), out id);

    /// <summary>Whether the sync was given a provider at <paramref name="issuerUrl"/>, whether or not it gave it a row.</summary>
    public bool IsConfigured(string issuerUrl) => _snapshot.Configured.Contains(OidcIssuer.Stored(issuerUrl));
}
