using System.Text.Json;
using Nocturne.Connectors.Core.Models;

namespace Nocturne.Connectors.Core.Interfaces;

/// <summary>
///     Lists the people a follower account sees, for a connector whose configuration names which one to read
///     (<see cref="Extensions.ConnectorPropertyAttribute.ListsPeople"/>). Registered per connector.
/// </summary>
/// <remarks>
///     The names are those of people who may have no part in this site, so an implementation keeps them out
///     of every store, cache and log.
/// </remarks>
public interface IConnectorPeopleReader
{
    /// <summary>The connector ID used for dispatch (lowercase, e.g., "librelinkup").</summary>
    string ConnectorId { get; }

    /// <summary>
    ///     Signs in once, apart from the session the syncs share, and reads whom the account follows.
    /// </summary>
    /// <param name="configuration">The non-secret configuration values, in the same shape the configuration PUT accepts.</param>
    /// <param name="secrets">The secret values keyed by camelCase property name.</param>
    /// <param name="storedSecrets">
    ///     The camelCase secret keys to take from the tenant's stored secrets instead of
    ///     <paramref name="secrets"/>. When any are named, the stored configuration signs in.
    ///     <paramref name="configuration"/> may then differ from it in anything but the values a sign-in is
    ///     made of; when it differs in those, nothing is sent and the result says
    ///     <see cref="ConnectorPeopleResult.SignInNeeded"/>.
    /// </param>
    /// <param name="ct">Cancels the sign-in and the read.</param>
    /// <exception cref="InvalidVerificationRequestException">
    ///     A stored key is not a secret of the connector or is also submitted.
    /// </exception>
    Task<ConnectorPeopleResult> ReadAsync(
        JsonDocument? configuration,
        Dictionary<string, string> secrets,
        IReadOnlyCollection<string> storedSecrets,
        CancellationToken ct = default);
}
