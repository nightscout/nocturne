using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.GlookoXt.Services;

/// <summary>
///     Verifies the stored token by opening a session with it. The sign-in itself cannot be tried: each attempt
///     emails the patient a code.
/// </summary>
public class GlookoXtCredentialVerifier(
    CredentialVerificationTokenProvider<GlookoXtAuthTokenProvider> tokenProvider,
    IGlookoXtDataClient dataClient,
    IConnectorRegistration<GlookoXtConnectorConfiguration> registration,
    [FromKeyedServices(ConnectorServiceKeys.Configuration)] IConnectorConfigurationService configService)
    : ConnectorCredentialVerifier<GlookoXtConnectorConfiguration>(registration, configService)
{
    public override string ConnectorId => "glookoxt";

    protected override async Task<ConnectorCredentialVerificationResult> VerifyConfiguredAsync(
        GlookoXtConnectorConfiguration config, CancellationToken ct)
    {
        var stored = await tokenProvider.Provider.VerifyCredentialsAsync(config, ct);
        if (!stored.Success)
            return stored;

        try
        {
            await using var session = await dataClient.ConnectAsync(GlookoXtConstants.ServerUrl, config.AccessToken!.Trim(), ct);
            return ConnectorCredentialVerificationResult.Verified();
        }
        catch (GlookoXtSessionException ex)
        {
            return ConnectorCredentialVerificationResult.Failed(ex.Reason);
        }
        catch (Exception ex) when (ConnectorFaults.IsFinalRefusal(ex))
        {
            return ConnectorCredentialVerificationResult.Failed(ConnectorSyncReason.RequestRefused);
        }
    }
}
