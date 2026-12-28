using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.FreeStyle.Configurations;
using Nocturne.Connectors.FreeStyle.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;

namespace Nocturne.Connectors.FreeStyle.Services;

/// <summary>
///     Lists whom a LibreLinkUp account follows, by the id the configuration names one with. LibreLinkUp
///     shows that id nowhere in its app.
/// </summary>
public class LibrePeopleReader(
    CredentialVerificationTokenProvider<LibreLinkAuthTokenProvider> tokenProvider,
    IHttpClientFactory clients,
    IConnectorServerResolver<LibreLinkUpConnectorConfiguration> serverResolver,
    IConnectorRegistration<LibreLinkUpConnectorConfiguration> registration,
    [FromKeyedServices(ConnectorServiceKeys.Configuration)] IConnectorConfigurationService configService,
    ILogger<LibrePeopleReader> logger)
    : ConnectorPeopleReader<LibreLinkUpConnectorConfiguration, LibreLinkAuthTokenProvider>(
        tokenProvider, clients, registration, configService, logger)
{
    protected override async Task<IReadOnlyList<ConnectorPerson>> ReadPeopleAsync(
        HttpClient client, LibreLinkUpConnectorConfiguration config, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, serverResolver.BuildUrl(config, LibreLinkUpConstants.ApiPaths.Connections));
        foreach (var (name, value) in LibreRequestHeaders.For(token, Logger))
            request.Headers.TryAddWithoutValidation(name, value);

        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"HTTP {(int)response.StatusCode} {response.StatusCode}", null, response.StatusCode);

        var followed = JsonSerializer.Deserialize<LibreConnectionsResponse>(
            await response.Content.ReadAsStringAsync(ct), JsonDefaults.CaseInsensitive)?.Data
            ?? throw new InvalidDataException("The LibreLinkUp connections answer holds no list");

        return
        [
            .. ConnectorFaults.NonNullRecords(followed, Logger, DataSources.LibreConnector, "LibreLinkUp connection")
                .Select(c =>
                {
                    var name = ConnectorPerson.FullName(c.FirstName, c.LastName);
                    return new ConnectorPerson
                    {
                        Id = c.PatientId ?? string.Empty,
                        Name = name,
                        OtherNames = name is null ? [] : [name],
                    };
                }),
        ];
    }
}
