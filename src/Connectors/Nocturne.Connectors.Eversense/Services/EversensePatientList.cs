using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Eversense.Configurations;
using Nocturne.Connectors.Eversense.Models;
using Nocturne.Core.Constants;

namespace Nocturne.Connectors.Eversense.Services;

/// <summary>The list of the people an Eversense NOW account follows, each with their latest reading.</summary>
internal static class EversensePatientList
{
    /// <exception cref="HttpRequestException">The care API answered with a failed status.</exception>
    public static async Task<IReadOnlyList<EversensePatientDatum>> FetchAsync(
        HttpClient client, EversenseConnectorConfiguration config, string token, ILogger logger, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{EversenseConstants.DataBaseUrl(config.Server)}{EversenseConstants.Endpoints.GetFollowingPatientList}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, ct);

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"HTTP {(int)response.StatusCode} {response.StatusCode}", null, response.StatusCode);

        var patients = JsonSerializer.Deserialize<List<EversensePatientDatum>>(
            await response.Content.ReadAsStringAsync(ct), JsonDefaults.CaseInsensitive);
        return ConnectorFaults.NonNullRecords(
            patients, logger, DataSources.EversenseConnector, "Eversense patient");
    }
}
