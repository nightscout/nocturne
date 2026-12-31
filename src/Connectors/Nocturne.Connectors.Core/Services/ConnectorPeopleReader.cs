using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     Base class for people readers: binds what was submitted (<see cref="SubmittedConfiguration{TConfig}"/>),
///     signs in on the verification client, and leaves only the read of the list to the connector.
/// </summary>
public abstract class ConnectorPeopleReader<TConfig, TTokenProvider>(
    CredentialVerificationTokenProvider<TTokenProvider> tokenProvider,
    IHttpClientFactory clients,
    IConnectorRegistration<TConfig> registration,
    [FromKeyedServices(ConnectorServiceKeys.Configuration)] IConnectorConfigurationService configService,
    ILogger logger)
    : IConnectorPeopleReader
    where TConfig : BaseConnectorConfiguration, new()
    where TTokenProvider : AuthTokenProviderBase<TConfig>
{
    private readonly SubmittedConfiguration<TConfig> _submitted = new(registration, configService);

    protected ILogger Logger { get; } = logger;

    public string ConnectorId => ConnectorRegistrationAttribute.DeclaredOn(typeof(TConfig)).ConnectorId;

    public async Task<ConnectorPeopleResult> ReadAsync(
        JsonDocument? configuration,
        Dictionary<string, string> secrets,
        IReadOnlyCollection<string> storedSecrets,
        CancellationToken ct = default)
    {
        // The person is what the form is about to change, so only another sign-in departs from the stored one.
        var submission = await _submitted.BindAsync(
            configuration, secrets, storedSecrets, ConnectorSignInHold.SignInDiffers, ct);
        if (submission.State == BoundSubmissionState.StoredUnreadable)
            return ConnectorPeopleResult.Failed(ConnectorSyncReason.UnreadableSettings);
        if (submission.Config is not { } config)
            return ConnectorPeopleResult.NeedsSignIn();

        var (token, refusal) = await tokenProvider.Provider.SignInUncachedAsync(config, ct);
        if (token is null)
            return ConnectorPeopleResult.Failed(refusal);

        try
        {
            using var client = clients.CreateClient(CredentialVerificationTokenProvider<TTokenProvider>.ClientName);
            var people = await ReadPeopleAsync(client, config, token, ct);
            var withoutId = people.Count(person => string.IsNullOrWhiteSpace(person.Id));
            if (withoutId > 0)
                Logger.LogWarning(
                    "{ConnectorId} listed {Count} followed people without an id, who cannot be chosen",
                    ConnectorId, withoutId);

            return ConnectorPeopleResult.Of(
            [
                .. people.Where(person => !string.IsNullOrWhiteSpace(person.Id))
                    .DistinctBy(person => person.Id, StringComparer.OrdinalIgnoreCase),
            ]);
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, ct))
        {
            Logger.LogWarning(ex, "{ConnectorId} did not list the people the account follows", ConnectorId);
            return ConnectorPeopleResult.Failed(ConnectorFaults.ReasonOf(ex) ?? ConnectorSyncReason.FetchFailed);
        }
    }

    /// <summary>
    ///     The people the account behind <paramref name="token"/> follows. A source that does not answer
    ///     usably throws, as <see cref="ConnectorFaults.IsSourceFailure"/> lists.
    /// </summary>
    protected abstract Task<IReadOnlyList<ConnectorPerson>> ReadPeopleAsync(
        HttpClient client, TConfig config, string token, CancellationToken ct);
}
