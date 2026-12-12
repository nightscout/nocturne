using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// Writes food data back to the upstream Nightscout instance.
/// Skips food records that originated from the Nightscout connector to prevent sync loops.
/// </summary>
public class NightscoutFoodWriteBackSink(
    HttpClient httpClient,
    IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
    NightscoutCircuitBreaker circuitBreaker,
    ITenantAccessor tenant,
    ILogger<NightscoutFoodWriteBackSink> logger)
    : NightscoutWriteBackSink<Food>(httpClient, configLoader, circuitBreaker, tenant, logger)
{
    protected override string Endpoint => "/api/v1/food";

    protected override bool ShouldSkip(Food item)
        => item.DataSource == DataSources.NightscoutConnector;
}
