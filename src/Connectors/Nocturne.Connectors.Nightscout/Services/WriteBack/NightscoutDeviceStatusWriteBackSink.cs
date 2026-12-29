using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Events;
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
/// Each accepted send is recorded, one refused as already stored too, and a delete removes the copies with the
/// <c>identifier</c> of one.
/// </remarks>
public class NightscoutDeviceStatusWriteBackSink(
    HttpClient httpClient,
    IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
    NightscoutCircuitBreaker circuitBreaker,
    ITenantAccessor tenant,
    IWriteBackSentIds<DeviceStatus> sentIds,
    ILogger<NightscoutDeviceStatusWriteBackSink> logger)
    : NightscoutWriteBackSink<DeviceStatus>(httpClient, configLoader, circuitBreaker, tenant, logger), IUpstreamDeletion<DeviceStatus>
{
    protected override JsonSerializerOptions SerializerOptions => UpstreamIdentityJson.Options;

    protected override string Endpoint => "/api/v1/devicestatus";

    /// <remarks>The copy an edit made of a status that came from upstream is all that is left of it there, so only a proven one goes.</remarks>
    protected override async Task<IReadOnlyCollection<SentDocument>> OwnDocumentsOfAsync(DeviceStatus sent, CancellationToken ct) =>
        sent.Id is { Length: > 0 } id ? OwnDocuments(await sentIds.GetSentIdsAsync([id], ct)) : [];

    protected override bool IsAlreadyStored(string refusal)
        => refusal.Contains("E11000", StringComparison.Ordinal);

    protected override async Task<bool> SendUpdatedAsync(
        NightscoutConnectorConfiguration config, DeviceStatus item, CancellationToken ct)
    {
        if (item.Id is not { Length: > 0 } id)
            return await SendAsync(config, HttpMethod.Post, new[] { item }, SerializerOptions, ct);

        if (await FindEveryCopyAsync(config, id, ct) is not { } held)
            return false;

        if (!await SendAsync(
                config, HttpMethod.Post, new[] { UpstreamIdentityJson.Payload(item, id: null, IdentifierOf(item)) }, null, ct))
            return false;

        foreach (var old in held)
            await RemoveAsync(config, old, ct);
        return true;
    }

    /// <summary>
    /// The id a copy is found by later. A status named by the uuid of its row takes the ObjectId of that uuid as its id
    /// once an edit adds a snapshot, so its copy goes under that from the start.
    /// </summary>
    private static string? IdentifierOf(DeviceStatus item) =>
        item.AnchorId is { } row && item.Id == row.ToString() ? MongoObjectId.FromGuid(row) : item.Id;

    /// <inheritdoc/>
    protected override bool IsSentUnder(UpstreamCopy copy, string id) =>
        base.IsSentUnder(copy, id) || (Guid.TryParse(id, out var row) && base.IsSentUnder(copy, MongoObjectId.FromGuid(row)));

    /// <remarks>
    /// A create goes under the ObjectId its id comes to, which up to 15.0.6 is stored as a string, and only a lookup of
    /// that <c>_id</c> tells the two forms apart.
    /// </remarks>
    protected override async Task<IReadOnlyList<UpstreamCopy>?> FindEveryCopyAsync(
        NightscoutConnectorConfiguration config, string id, CancellationToken ct)
    {
        var held = new List<UpstreamCopy>();
        foreach (var name in new[] { MongoObjectId.Coerce(id)!, id }.Distinct(StringComparer.Ordinal))
        {
            if (await FindHeldAsync(config, name, _ => false, ct) is not { } copies)
                return null;
            held.AddRange(copies);
        }

        return [.. held.DistinctBy(copy => copy.Id)];
    }

    protected override Task AfterWrittenAsync(
        NightscoutConnectorConfiguration config, IReadOnlyList<DeviceStatus> items, CancellationToken ct) =>
        sentIds.RecordSentAsync([.. items
            .Where(item => !string.IsNullOrEmpty(item.Id))
            .Select(item => new SentDocument(item.Id!, IsNocturnes: true))], CancellationToken.None);

    public Task<TResult> DeletingAsync<TResult>(
        IReadOnlyCollection<string> ids, Func<Task<TResult>> delete, Func<TResult, bool> deleted, CancellationToken ct = default,
        Action<IReadOnlyCollection<string>>? committed = null) =>
        DeletingAsync(sentIds, ids, delete, deleted, ct, committed);
}
