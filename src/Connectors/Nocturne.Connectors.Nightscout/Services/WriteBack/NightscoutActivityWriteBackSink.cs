using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// Writes activity data back to the upstream Nightscout instance.
/// Skips activities that originated from the Nightscout connector, and the write of one it pulled onto another
/// uploader's record, to prevent sync loops.
/// </summary>
public class NightscoutActivityWriteBackSink(
    HttpClient httpClient,
    IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
    NightscoutCircuitBreaker circuitBreaker,
    ITenantAccessor tenant,
    ILogger<NightscoutActivityWriteBackSink> logger)
    : NightscoutWriteBackSink<Activity>(httpClient, configLoader, circuitBreaker, tenant, logger)
{
    protected override string Endpoint => "/api/v1/activity";

    protected override string? DataSourceOf(Activity item) => item.DataSource;
}
