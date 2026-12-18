using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// Writes device status data back to the upstream Nightscout instance.
/// </summary>
/// <remarks>
/// A status goes upstream under a stable 24-hex <c>_id</c>, and Nightscout inserts statuses with an
/// ordered <c>insertMany</c> (<c>insertOne</c> up to 15.0.6), so a status sent again, such as an
/// uploader's re-upload of it, is refused with MongoDB's duplicate-key error <c>E11000</c> and stops
/// the statuses after it. That refusal means the status is already there, so the batch is sent again
/// one status at a time and a status refused that way on its own counts as written. It has no update of a
/// status, so an edit is inserted without the <c>_id</c> the held copy occupies, and that copy is deleted
/// after it. A failure between the two leaves both, and the next edit deletes both.
/// </remarks>
public class NightscoutDeviceStatusWriteBackSink(
    HttpClient httpClient,
    IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
    NightscoutCircuitBreaker circuitBreaker,
    ITenantAccessor tenant,
    ILogger<NightscoutDeviceStatusWriteBackSink> logger)
    : NightscoutWriteBackSink<DeviceStatus>(httpClient, configLoader, circuitBreaker, tenant, logger)
{
    protected override JsonSerializerOptions SerializerOptions => UpstreamIdentityJson.Options;

    protected override string Endpoint => "/api/v1/devicestatus";

    protected override bool IsAlreadyStored(string refusal)
        => refusal.Contains("E11000", StringComparison.Ordinal);

    protected override async Task<bool> SendUpdatedAsync(
        NightscoutConnectorConfiguration config, DeviceStatus item, CancellationToken ct)
    {
        if (item.Id is not { Length: > 0 } id)
            return await SendAsync(config, HttpMethod.Post, new[] { item }, SerializerOptions, ct);

        var held = new List<UpstreamCopy>();
        foreach (var name in new[] { MongoObjectId.Coerce(id)!, id }.Distinct(StringComparer.Ordinal))
        {
            if (await FindHeldAsync(config, name, _ => false, ct) is not { } copies)
                // Stryker disable once Boolean : the base runs only AfterWrittenAsync on true, which writes nothing for a device status
                return false;
            held.AddRange(copies);
        }

        if (!await SendAsync(
                config, HttpMethod.Post, new[] { UpstreamIdentityJson.Payload(item, id: null, id) }, null, ct))
            // Stryker disable once Boolean : the base runs only AfterWrittenAsync on true, which writes nothing for a device status
            return false;

        foreach (var old in held.DistinctBy(copy => copy.Id))
            await RemoveAsync(config, old, ct);
        // Stryker disable once Boolean : the base runs only AfterWrittenAsync on true, which writes nothing for a device status
        return true;
    }
}
