using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Services;

namespace Nocturne.Connectors.Core.Models;

/// <summary>
///     What a cached session was signed in with. A session can enter the cache after a save has emptied
///     it, so each run asks here whether the session is still one of the settings it loaded. A session
///     of older ones would read the account from before the save, and its token would be stored over
///     what the person saved.
/// </summary>
/// <remarks>
///     The run is held rather than its secrets: when it stores a rotated token, its
///     <see cref="BaseConnectorConfiguration.StoredSecrets"/> move on and the session stays valid. A token
///     that could not be stored leaves them as they are, so that the next run can still store it.
/// </remarks>
public sealed class ConnectorSignIn(BaseConnectorConfiguration run)
{
    private readonly string _settings = ConnectorSignInHold.Fingerprint(run);

    /// <summary>Whether <paramref name="config"/> signs in with the same settings and stored secrets.</summary>
    public bool IsOf(BaseConnectorConfiguration config) =>
        _settings == ConnectorSignInHold.Fingerprint(config)
        && (run.StoredSecrets is not { } used
            || config.StoredSecrets is not { } loaded
            || ConnectorSecretExtensions.SameSecrets(used, loaded));
}
