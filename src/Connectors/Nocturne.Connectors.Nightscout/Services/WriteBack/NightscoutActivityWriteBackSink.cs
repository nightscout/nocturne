using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// Writes activity data back to the upstream Nightscout instance.
/// </summary>
/// <remarks>
/// An edit is PUT under the <c>_id</c> of the copy upstream holds, which Nightscout replaces whole. An
/// edit of an activity upstream holds no copy of is created there. Up to 15.0.6 an activity POSTed with
/// an <c>_id</c> is stored under it as a string, which neither its PUT nor its DELETE can reach: a PUT
/// saves under the ObjectId of that hex, a second document. An edit or a delete of such a copy is not sent.
/// </remarks>
public class NightscoutActivityWriteBackSink(
    HttpClient httpClient,
    IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
    NightscoutCircuitBreaker circuitBreaker,
    ITenantAccessor tenant,
    IDecomposedActivityKeys keys,
    ILogger<NightscoutActivityWriteBackSink> logger)
    : NightscoutKeyedWriteBackSink<Activity>(httpClient, configLoader, circuitBreaker, tenant, keys, logger)
{
    protected override JsonSerializerOptions SerializerOptions => UpstreamIdentityJson.Options;

    protected override string Endpoint => "/api/v1/activity";

    /// <remarks>By the <c>identifier</c> alone, so an original upstream held without one stays.</remarks>
    protected override Task<IReadOnlyCollection<SentDocument>> OwnDocumentsOfAsync(Activity sent, CancellationToken ct) =>
        Task.FromResult(OwnDocuments(UpstreamIdentityJson.ActivityKey(sent) is { Length: > 0 } id ? [id] : []));

    protected override bool CanRemove(UpstreamCopy copy) => !copy.IsStringId;

    protected override IEnumerable<WriteBackSentRecord> SentRecords(Activity item)
    {
        string[] documents = [AsPulled(item)];
        yield return new WriteBackSentRecord(item.Id, null, documents);
        if (Guid.TryParse(item.Id, out var rowId))
            yield return new WriteBackSentRecord(null, rowId, documents);
    }

    /// <inheritdoc cref="NightscoutTreatmentWriteBackSink.AsPulled" />
    internal static string AsPulled(Activity document) =>
        WriteBackFingerprint.Of(JsonSerializer.Deserialize<Activity>(
            JsonSerializer.Serialize(document, UpstreamIdentityJson.Options), UpstreamIdentityJson.ReadOptions)!);

    protected override async Task<bool> SendEditAsync(
        NightscoutConnectorConfiguration config, Activity item, CancellationToken ct)
    {
        if (UpstreamIdentityJson.ActivityKey(item) is not { Length: > 0 } key)
            return await SendAsync(config, HttpMethod.Post, new[] { item }, SerializerOptions, ct);

        if (await FindHeldAsync(config, key, _ => true, ct) is not { } held)
            return false;
        if (held.FirstOrDefault() is not { } copy)
            return await SendAsync(config, HttpMethod.Post, new[] { item }, SerializerOptions, ct);

        if (copy.IsStringId)
        {
            logger.LogWarning(
                "Nightscout holds activity {ActivityId} under an id its {Endpoint} update cannot reach, so the edit was not sent",
                copy.Id, Endpoint);
            return false;
        }

        await ReplacesAsync(item, WriteBackFingerprint.Of(copy.Read<Activity>()), ct);
        return await SendAsync(
            config, HttpMethod.Put, UpstreamIdentityJson.Payload(item, copy.Id, copy.Identifier), null, ct);
    }
}
