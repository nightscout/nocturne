using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// A write-back sink of a collection whose PUT saves a document under its <c>_id</c>, stored before or not. Every
/// record goes under <see cref="UpstreamObjectId.Of"/> its id.
/// </summary>
/// <remarks>
/// A created record goes as a PUT too, since Nightscout may already hold it: a food is announced
/// as created whether it is new or an uploader's re-send of a stored one, such as one the connector pulled,
/// and a profile new here may be one Nightscout holds. A POST of an <c>_id</c> already held is refused from
/// 15.0.7, and up to 15.0.6 stores a second document under a string of it, which no later PUT reaches.
/// <para>
/// So an accepted PUT does not say who made the document it wrote. A record whose id is no ObjectId goes with an
/// <c>identifier</c> only Nocturne writes. One whose id is an ObjectId may be the original a migration imported, and is
/// Nocturne's only when the send is of a create that stored it here for the first time (<see cref="IsNewHere"/>).
/// </para>
/// </remarks>
public abstract class NightscoutUpsertWriteBackSink<T>(
    HttpClient httpClient,
    IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
    NightscoutCircuitBreaker circuitBreaker,
    ITenantAccessor tenant,
    IWriteBackSentIds<T> sentIds,
    Func<T, string?> idOf,
    ILogger logger)
    : NightscoutWriteBackSink<T>(httpClient, configLoader, circuitBreaker, tenant, logger), IUpstreamDeletion<T>
    where T : class
{
    private readonly HashSet<T> _created = new(ReferenceEqualityComparer.Instance);

    public override Task OnCreatedAsync(IReadOnlyList<T> items, CancellationToken ct = default)
    {
        _created.UnionWith(items);
        return OnCreatedAsync(items, item => !string.IsNullOrEmpty(idOf(item)), ct);
    }

    public override Task OnCreatedAsync(T item, CancellationToken ct = default) => OnCreatedAsync([item], ct);

    protected override Task<bool> SendUpdatedAsync(NightscoutConnectorConfiguration config, T item, CancellationToken ct)
    {
        var id = idOf(item);
        if (UpstreamObjectId.Of(id) is not { Length: > 0 } upstreamId || upstreamId == id)
            return base.SendUpdatedAsync(config, item, ct);

        var document = JsonSerializer.SerializeToNode(item, SerializerOptions ?? JsonSerializerOptions.Web)!.AsObject();
        document["_id"] = upstreamId;
        document["identifier"] = id;
        return SendAsync<JsonObject>(config, HttpMethod.Put, document, SerializerOptions, ct);
    }

    /// <summary>Whether <paramref name="item"/> was announced by the create that stored it here for the first time.</summary>
    protected virtual bool IsNewHere(T item) => _created.Contains(item);

    protected override Task AfterWrittenAsync(
        NightscoutConnectorConfiguration config, IReadOnlyList<T> items, CancellationToken ct) =>
        sentIds.RecordSentAsync([.. items
            .Where(item => !string.IsNullOrEmpty(idOf(item)))
            .Select(item => new SentDocument(idOf(item)!, !MongoObjectId.IsObjectIdAnyCase(idOf(item)) || IsNewHere(item)))], CancellationToken.None);

    public Task<TResult> DeletingAsync<TResult>(
        IReadOnlyCollection<string> ids, Func<Task<TResult>> delete, Func<TResult, bool> deleted, CancellationToken ct = default,
        Action<IReadOnlyCollection<string>>? committed = null) =>
        DeletingAsync(sentIds, ids, delete, deleted, ct, committed);

    /// <remarks>An ObjectId may name the original of another writer, so its document needs the proof its rows keep.</remarks>
    protected override async Task<IReadOnlyCollection<SentDocument>> OwnDocumentsOfAsync(T sent, CancellationToken ct) =>
        idOf(sent) is not { Length: > 0 } id ? []
        : OwnDocuments(MongoObjectId.IsObjectIdAnyCase(id) ? await sentIds.GetSentIdsAsync([id], ct) : [id]);

    protected override async Task<bool> RemoveSentAsync(NightscoutConnectorConfiguration config, SentDocument document, CancellationToken ct) =>
        await ExchangeAsync(config, HttpMethod.Delete, $"{Endpoint}/{UpstreamObjectId.Of(document.Id)}", ct) is not null;
}
