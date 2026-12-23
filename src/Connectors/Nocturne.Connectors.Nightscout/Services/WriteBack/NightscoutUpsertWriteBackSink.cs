using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// A write-back sink of a collection whose PUT saves a document under its <c>_id</c>, stored before or not.
/// </summary>
/// <remarks>
/// A created record with an ObjectId goes as a PUT, since Nightscout may already hold it: a food is announced
/// as created whether it is new or an uploader's re-send of a stored one, such as one the connector pulled,
/// and a profile new here may be one Nightscout holds. A POST of an <c>_id</c> already held is refused from
/// 15.0.7, and up to 15.0.6 stores a second document under a string of it, which no later PUT reaches.
/// </remarks>
public abstract class NightscoutUpsertWriteBackSink<T>(
    HttpClient httpClient,
    IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
    NightscoutCircuitBreaker circuitBreaker,
    ITenantAccessor tenant,
    Func<T, string?> idOf,
    ILogger logger)
    : NightscoutWriteBackSink<T>(httpClient, configLoader, circuitBreaker, tenant, logger)
{
    public override Task OnCreatedAsync(IReadOnlyList<T> items, CancellationToken ct = default) =>
        OnCreatedAsync(items, item => MongoObjectId.IsObjectId(idOf(item)), ct);

    public override Task OnCreatedAsync(T item, CancellationToken ct = default) => OnCreatedAsync([item], ct);
}
