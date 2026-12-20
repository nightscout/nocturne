using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// Writes food data back to the upstream Nightscout instance.
/// </summary>
public class NightscoutFoodWriteBackSink(
    HttpClient httpClient,
    IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
    NightscoutCircuitBreaker circuitBreaker,
    ITenantAccessor tenant,
    ILogger<NightscoutFoodWriteBackSink> logger)
    : NightscoutUpsertWriteBackSink<Food>(httpClient, configLoader, circuitBreaker, tenant, food => food.Id, logger)
{
    protected override string Endpoint => "/api/v1/food";
}
