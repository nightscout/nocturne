using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Serializers;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// Writes profile data back to the upstream Nightscout instance.
/// Skips profile records that originated from the Nightscout connector to prevent sync loops.
/// </summary>
public class NightscoutProfileWriteBackSink(
    HttpClient httpClient,
    IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
    NightscoutCircuitBreaker circuitBreaker,
    ITenantAccessor tenant,
    ILogger<NightscoutProfileWriteBackSink> logger)
    : NightscoutWriteBackSink<Profile>(httpClient, configLoader, circuitBreaker, tenant, logger)
{
    internal static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { LoopTargetRangeArrayConverter.ServeAsArrays } },
    };

    protected override JsonSerializerOptions SerializerOptions => Options;

    protected override string Endpoint => "/api/v1/profile";

    protected override bool ShouldSkip(Profile item)
        => item.DataSource == DataSources.NightscoutConnector;
}
