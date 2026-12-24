using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.MyLife.Services;

public class MyLifeAuthTokenProvider(
    HttpClient httpClient,
    IConnectorTokenCache tokenCache,
    IConnectorServerResolver<MyLifeConnectorConfiguration> serverResolver,
    ITenantAccessor tenantAccessor,
    MyLifeSoapClient soapClient,
    IMyLifeSessionCache sessionCache,
    ILogger<MyLifeAuthTokenProvider> logger,
    IRetryDelayStrategy retryDelayStrategy,
    TimeProvider timeProvider)
    : AuthTokenProviderBase<MyLifeConnectorConfiguration>(
        httpClient, tokenCache, serverResolver, tenantAccessor, logger, retryDelayStrategy)
{
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly IMyLifeSessionCache _sessionCache = sessionCache;
    private readonly MyLifeSoapClient _soapClient = soapClient;

    protected override int TokenLifetimeBufferMinutes => 60;

    protected override async Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
        MyLifeConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var maxRetries = LoginAttempts(config);

        var authToken = await ExecuteWithRetryAsync<string>(
            async attempt =>
            {
                _logger.LogInformation(
                    "Authenticating with MyLife (attempt {Attempt}/{MaxRetries})", attempt + 1, maxRetries);

                return await SignInAsync(config, cancellationToken);
            },
            maxRetries,
            "MyLife authentication",
            cancellationToken);

        if (string.IsNullOrEmpty(authToken))
            return (null, DateTime.MinValue, null);

        return (authToken, _timeProvider.GetUtcNow().UtcDateTime.AddHours(24), null);
    }

    /// <summary>
    ///     Performs one MyLife sign-in attempt and caches the resulting session, returning the auth
    ///     token or null plus whether the failure is worth another attempt.
    /// </summary>
    /// <remarks>
    ///     Only a failed status or a transport failure can buy another attempt. Every non-2xx leaves
    ///     <see cref="MyLifeSoapClient"/> as an <see cref="HttpRequestException"/> carrying the status,
    ///     which <see cref="AuthTokenProviderBase{TConfig}.ExecuteWithRetryAsync{T}"/> classifies; a
    ///     transport failure carries no status and is retried there.
    ///     <para>
    ///     Everything else here is a 2xx that did not carry what the next step needs — an unknown
    ///     username, a login MyLife declined, an account with no matching patient. Asking again
    ///     produces the same answer, so none of them retries.
    ///     </para>
    ///     <para>
    ///     No recorded answer to a wrong password is known, and no open-source client of MyLife was
    ///     found. That MyLife declines a login with a <see cref="MyLifeLoginResult"/> with no
    ///     <see cref="MyLifeLoginResult.AuthToken"/> is an assumption; a login that fails the request
    ///     with a 401 or 403 is final as well. A refusal sent as a SOAP fault with a 500 would be sent
    ///     again.
    ///     </para>
    ///     <para>
    ///     Every step logs which one failed, because a null token surfaces downstream only as the
    ///     generic "MyLife authentication failed". Messages are intentionally free of credentials/PII.
    ///     </para>
    /// </remarks>
    private async Task<(string? Token, bool ShouldRetry)> SignInAsync(
        MyLifeConnectorConfiguration config, CancellationToken cancellationToken)
    {
        try
        {
            var location = await _soapClient.GetUserLocationAsync(
                config.Username,
                cancellationToken
            );
            if (location == null)
            {
                _logger.LogWarning("MyLife auth failed at user-location lookup (GetUser20 returned no result)");
                return (null, false);
            }

            var serviceUrl = config.ServiceUrl;
            if (string.IsNullOrWhiteSpace(serviceUrl))
                serviceUrl = location.Country20?.ServiceUrl ?? location.Country20?.RestServiceUrl ?? string.Empty;

            if (string.IsNullOrWhiteSpace(serviceUrl))
            {
                _logger.LogWarning("MyLife auth failed: no service URL resolved from user location");
                return (null, false);
            }

            var login = await _soapClient.LoginAsync(
                serviceUrl,
                config.AppPlatform,
                config.AppVersion,
                config.Username,
                config.Password,
                cancellationToken
            );
            if (login == null)
            {
                _logger.LogWarning(
                    "MyLife auth failed at login: no response (appVersion {AppVersion}, appPlatform {AppPlatform})",
                    config.AppVersion, config.AppPlatform);
                return (null, false);
            }

            if (string.IsNullOrWhiteSpace(login.AuthToken))
            {
                _logger.LogWarning(
                    "MyLife auth failed: login returned no auth token (check credentials; appVersion {AppVersion})",
                    config.AppVersion);
                RecordLoginAnswer(credentialsRefused: true);
                return (null, false);
            }

            // Nothing can be read for a row with no ID, so it counts for nobody.
            var patients = (await _soapClient.SyncPatientListAsync(
                    serviceUrl,
                    login.AuthToken,
                    cancellationToken))
                .Where(p => !string.IsNullOrWhiteSpace(p.OnlinePatientId))
                .ToList();
            if (patients.Count == 0)
            {
                _logger.LogWarning("MyLife auth failed: the patient list names nobody");
                return (null, false);
            }

            var patient = ResolvePatient(patients, config.PatientId);
            if (patient == null)
            {
                _logger.LogWarning(
                    "MyLife auth failed: the patient ID setting does not name one of the {Count} patient(s)",
                    patients.Count);
                RecordLoginAnswer(ConnectorSyncReason.MyLifePatientUnknown);
                return (null, false);
            }

            var restServiceUrl = location.Country20?.RestServiceUrl ?? string.Empty;

            _sessionCache.Set(_tenantAccessor.TenantId, new MyLifeSession(
                serviceUrl,
                restServiceUrl,
                login.AuthToken,
                login.UserId ?? string.Empty,
                patient.OnlinePatientId ?? string.Empty
            ));

            return (login.AuthToken, false);
        }
        catch (UnusableConnectorAddressException ex)
        {
            // A member-supplied ServiceUrl the SOAP client refuses to send to; no request was made
            // and the next attempt would build the same URL.
            _logger.LogError(ex, "MyLife auth failed: service URL is unusable");
            return (null, false);
        }
    }

    /// <summary>
    ///     The one person the setting names, or the only one there is when it is empty. Null when that is nobody or
    ///     more than one: mylife can send the list in any order, so the first would not always be the same person.
    /// </summary>
    private static MyLifePatient? ResolvePatient(
        IReadOnlyList<MyLifePatient> patients,
        string configuredPatientId)
    {
        var configured = configuredPatientId.Trim();
        var rows = patients;
        if (configured.Length > 0)
            rows = patients.Where(p => p.OnlinePatientId == configured).ToList() is { Count: > 0 } byId
                ? byId
                : [.. patients.Where(p => string.Equals(p.Email, configured, StringComparison.OrdinalIgnoreCase))];

        var people = rows.DistinctBy(p => p.OnlinePatientId).ToList();
        return people.Count == 1 ? people[0] : null;
    }
}
