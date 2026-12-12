using Microsoft.Extensions.DependencyInjection;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Xt;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Glooko.Services;

/// <summary>
///     Verifies Glooko credentials by attempting the same sign-in the sync flow uses, via
///     <see cref="GlookoAuthTokenProvider"/>'s cache-bypassing verification path. Nothing is
///     persisted and the tenant's live session is untouched. On Glooko XT there is no password to
///     test — the emailed code makes the sign-in interactive — so the stored token is checked for
///     presence, expiry and acceptance by the server for a real session.
/// </summary>
public class GlookoCredentialVerifier(
    CredentialVerificationTokenProvider<GlookoAuthTokenProvider> tokenProvider,
    IConnectorRegistration<GlookoConnectorConfiguration> registration,
    [FromKeyedServices(ConnectorServiceKeys.Configuration)] IConnectorConfigurationService configService,
    IGlookoXtDataClient? xtDataClient = null,
    TimeProvider? timeProvider = null)
    : ConnectorCredentialVerifier<GlookoConnectorConfiguration>(registration, configService)
{
    public override string ConnectorId => "glooko";

    private DateTime Now => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    protected override async Task<ConnectorCredentialVerificationResult> VerifyConfiguredAsync(
        GlookoConnectorConfiguration config, CancellationToken ct)
    {
        if (config.IsXt)
            return await VerifyXtAsync(config, ct);

        return await tokenProvider.Provider.VerifyCredentialsAsync(config, ct);
    }

    private async Task<ConnectorCredentialVerificationResult> VerifyXtAsync(GlookoConnectorConfiguration config, CancellationToken ct)
    {
        var token = config.AccessToken?.Trim();
        if (string.IsNullOrEmpty(token))
            return ConnectorCredentialVerificationResult.Failed(
                "Glooko XT is not connected yet. Use \"Connect Glooko XT\" to sign in with the emailed code.");

        if (GlookoXtJwt.TryGetExpiry(token) is { } expiry && expiry <= Now)
            return ConnectorCredentialVerificationResult.Failed(
                "The Glooko XT sign-in has expired. Sign in again with a new emailed code.");

        if (xtDataClient is null)
            return ConnectorCredentialVerificationResult.Failed("Glooko XT support is not installed on this server.");

        try
        {
            await using var session = await xtDataClient.ConnectAsync(GlookoXtConstants.ServerUrl, token, ct);
            var now = Now;
            await session.GetCollectedDataAsync(now.AddMinutes(-5), now, ct);
            return ConnectorCredentialVerificationResult.Verified();
        }
        catch (GlookoXtAuthenticationException ex)
        {
            return ConnectorCredentialVerificationResult.Failed(ex.Message);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct) && !ConnectorFaults.IsFinalRefusal(ex))
        {
            return ConnectorCredentialVerificationResult.Failed($"Glooko XT could not be reached: {ex.Message}");
        }
    }
}
