using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// Writes entry data back to the upstream Nightscout instance.
/// Skips entries that originated from the Nightscout connector, and the write of one it pulled onto another
/// uploader's record, to prevent sync loops.
/// </summary>
public class NightscoutEntryWriteBackSink(
    HttpClient httpClient,
    IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
    NightscoutCircuitBreaker circuitBreaker,
    ITenantAccessor tenant,
    ILogger<NightscoutEntryWriteBackSink> logger)
    : NightscoutWriteBackSink<Entry>(httpClient, configLoader, circuitBreaker, tenant, logger)
{
    protected override JsonSerializerOptions SerializerOptions => UpstreamIdentityJson.Options;

    protected override string Endpoint => "/api/v1/entries";

    protected override bool ShouldSkip(Entry item)
        => item.PulledFromNightscout || DataSources.IsNightscoutConnector(item.DataSource);
}
