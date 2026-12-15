using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// The id of the <c>oidc_providers</c> row of each configured provider, as the startup sync left
/// it. The sync keeps an existing row under its own id when it matches by issuer, so an id cannot
/// be computed from the issuer: config-managed reads serve the id held here. Empty until the sync
/// has run.
/// </summary>
public sealed class ConfiguredOidcProviderIds
{
    private volatile IReadOnlyDictionary<string, Guid> _ids = new Dictionary<string, Guid>();

    /// <summary>Takes the sync's result, by issuer in stored form.</summary>
    public void Replace(IReadOnlyDictionary<string, Guid> ids) => _ids = ids;

    /// <summary>The row id of the provider configured at <paramref name="issuerUrl"/>; false when the sync gave it none.</summary>
    public bool TryGet(string issuerUrl, out Guid id) => _ids.TryGetValue(OidcIssuer.Stored(issuerUrl), out id);
}
