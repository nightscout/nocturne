using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     Base class for connector credential verifiers. Binds what was submitted
///     (<see cref="SubmittedConfiguration{TConfig}"/>), then delegates the live authentication attempt to the
///     connector.
/// </summary>
public abstract class ConnectorCredentialVerifier<TConfig>(
    IConnectorRegistration<TConfig> registration,
    [FromKeyedServices(ConnectorServiceKeys.Configuration)] IConnectorConfigurationService configService)
    : IConnectorCredentialVerifier
    where TConfig : BaseConnectorConfiguration, new()
{
    private readonly SubmittedConfiguration<TConfig> _submitted = new(registration, configService);

    public abstract string ConnectorId { get; }

    public async Task<ConnectorCredentialVerificationResult> VerifyAsync(
        JsonDocument? configuration,
        Dictionary<string, string> secrets,
        IReadOnlyCollection<string> storedSecrets,
        CancellationToken ct = default)
    {
        var submission = await _submitted.BindAsync(
            configuration, secrets, storedSecrets, ConnectorConfigurationReader<TConfig>.Differ, ct);

        return submission switch
        {
            { Config: { } config } => await VerifyConfiguredAsync(config, ct),
            { State: BoundSubmissionState.DiffersFromStored } => throw new InvalidVerificationRequestException(
                "Stored secrets can only be verified against the stored configuration."),
            { State: BoundSubmissionState.StoredUnreadable } =>
                ConnectorCredentialVerificationResult.Failed(ConnectorSyncReason.UnreadableSettings),
            _ => ConnectorCredentialVerificationResult.Failed(ConnectorSyncReason.NotSetUp),
        };
    }

    /// <summary>
    ///     Attempts a live authentication with a fully bound configuration. Implementations must
    ///     not persist, cache, or log the configuration's credential values.
    /// </summary>
    protected abstract Task<ConnectorCredentialVerificationResult> VerifyConfiguredAsync(
        TConfig config, CancellationToken ct);
}
