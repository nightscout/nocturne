using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Eversense.Configurations;
using Nocturne.Core.Contracts.Connectors;

namespace Nocturne.Connectors.Eversense.Services;

/// <summary>Lists whom an Eversense NOW account follows, by the email address the configuration names one with.</summary>
public class EversensePeopleReader(
    CredentialVerificationTokenProvider<EversenseAuthTokenProvider> tokenProvider,
    IHttpClientFactory clients,
    IConnectorRegistration<EversenseConnectorConfiguration> registration,
    [FromKeyedServices(ConnectorServiceKeys.Configuration)] IConnectorConfigurationService configService,
    ILogger<EversensePeopleReader> logger)
    : ConnectorPeopleReader<EversenseConnectorConfiguration, EversenseAuthTokenProvider>(
        tokenProvider, clients, registration, configService, logger)
{
    protected override async Task<IReadOnlyList<ConnectorPerson>> ReadPeopleAsync(
        HttpClient client, EversenseConnectorConfiguration config, string token, CancellationToken ct) =>
        [
            .. (await EversensePatientList.FetchAsync(client, config, token, Logger, ct))
                .Select(p => new ConnectorPerson
                {
                    Id = p.UserName ?? string.Empty,
                    Name = ConnectorPerson.FullName(p.FirstName, p.LastName),
                    OtherNames = p.UserId > 0 ? [p.UserId.ToString(CultureInfo.InvariantCulture)] : [],
                }),
        ];
}
