using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Outbound;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// Abstract base class for Nightscout write-back event sinks.
/// POSTs, PUTs, or DELETEs data back to the upstream Nightscout instance
/// to maintain bidirectional sync during the migration period. Sends nothing that a
/// <see cref="NightscoutPull"/> writes, and everything else, a record the connector pulled and the user
/// changed included.
/// </summary>
public abstract class NightscoutWriteBackSink<T> : IDataEventSink<T>
    where T : class
{
    private readonly HttpClient _httpClient;
    private readonly IConnectorConfigurationLoader<NightscoutConnectorConfiguration> _configLoader;
    private readonly NightscoutCircuitBreaker _circuitBreaker;
    private readonly ITenantAccessor _tenant;
    private readonly ILogger _logger;

    // Cached per sink instance. Sinks are transient (resolved from a scope per request),
    // so this avoids repeated DB reads within a single request that writes multiple entities.
    private NightscoutConnectorConfiguration? _cachedConfig;

    private readonly ConditionalWeakTable<T, object> _accepted = [];

    protected NightscoutWriteBackSink(
        HttpClient httpClient,
        IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
        NightscoutCircuitBreaker circuitBreaker,
        ITenantAccessor tenant,
        ILogger logger)
    {
        _httpClient = httpClient;
        _configLoader = configLoader;
        _circuitBreaker = circuitBreaker;
        _tenant = tenant;
        _logger = logger;
    }

    /// <summary>
    /// The Nightscout API v1 endpoint path (e.g. "/api/v1/entries").
    /// </summary>
    protected abstract string Endpoint { get; }

    /// <summary>
    /// Options the payload is serialized with; null keeps <see cref="JsonContent"/>'s web defaults.
    /// </summary>
    protected virtual JsonSerializerOptions? SerializerOptions => null;

    /// <summary>
    /// Whether the body a write was refused with says the upstream already stores what it was sent.
    /// A batch refused that way is sent again one record at a time, and a lone record refused that
    /// way counts as written.
    /// </summary>
    protected virtual bool IsAlreadyStored(string refusal) => false;

    public virtual Task OnCreatedAsync(IReadOnlyList<T> items, CancellationToken ct = default) => CreateAsync(items, ct);

    private async Task CreateAsync(IReadOnlyList<T> items, CancellationToken ct)
    {
        if (NightscoutPull.IsUnderWay || items.Count == 0 || await ResolveIfReadyAsync(ct) is not { } config)
            return;

        // WriteBackBatchSize is bound straight from the tenant's configuration row and
        // its declared minimum of 1 only reaches the UI schema, so a zero or negative
        // value can arrive here. Either would leave the loop index standing still and
        // POST at the tenant's Nightscout without end.
        var batchSize = Math.Max(1, config.WriteBackBatchSize);

        for (var i = 0; i < items.Count; i += batchSize)
        {
            var batch = items.Skip(i).Take(batchSize).ToList();
            if (await SendCreatedAsync(config, batch, ct) is { Count: > 0 } accepted)
                await AcceptedAsync(config, accepted, ct);
        }
    }

    public virtual async Task OnCreatedAsync(T item, CancellationToken ct = default)
    {
        if (NightscoutPull.IsUnderWay || await ResolveIfReadyAsync(ct) is not { } config)
            return;

        if (await SendCreatedAsync(config, [item], ct) is { Count: > 0 } accepted)
            await AcceptedAsync(config, accepted, ct);
    }

    /// <summary>Sends each created item <paramref name="asUpdate"/> picks as an update, and the rest as creates.</summary>
    protected async Task OnCreatedAsync(IReadOnlyList<T> items, Func<T, bool> asUpdate, CancellationToken ct)
    {
        await CreateAsync([.. items.Where(item => !asUpdate(item))], ct);
        foreach (var item in items.Where(asUpdate))
            await OnUpdatedAsync(item, ct);
    }

    public virtual async Task OnUpdatedAsync(T item, CancellationToken ct = default)
    {
        if (NightscoutPull.IsUnderWay || await ResolveIfReadyAsync(ct) is not { } config)
            return;

        item = await AsHeldUpstreamAsync(item, ct);
        if (await SendUpdatedAsync(config, item, ct))
            await AcceptedAsync(config, [item], ct);
    }

    private Task AcceptedAsync(NightscoutConnectorConfiguration config, IReadOnlyList<T> items, CancellationToken ct)
    {
        foreach (var item in items)
            _accepted.AddOrUpdate(item, item);
        return AfterWrittenAsync(config, items, ct);
    }

    /// <summary>An updated record as the document upstream holds for it: the record itself, unless a sink knows otherwise.</summary>
    protected virtual Task<T> AsHeldUpstreamAsync(T item, CancellationToken ct) => Task.FromResult(item);

    /// <summary>Sends an updated record upstream: a PUT of it, unless a sink writes it otherwise.</summary>
    /// <returns>Whether upstream accepted the write.</returns>
    protected virtual Task<bool> SendUpdatedAsync(NightscoutConnectorConfiguration config, T item, CancellationToken ct)
        => SendAsync(config, HttpMethod.Put, item, SerializerOptions, ct);

    /// <summary>
    /// The documents a create of <paramref name="batch"/> sends, once what an earlier write left
    /// upstream is tidied where it would refuse them; the batch itself unless a sink sends it otherwise.
    /// </summary>
    protected virtual Task<IReadOnlyList<T>> PrepareAsync(
        NightscoutConnectorConfiguration config, IReadOnlyList<T> batch, CancellationToken ct)
        => Task.FromResult(batch);

    /// <summary>
    /// Removes what an earlier write left upstream that refused a create of <paramref name="batch"/>
    /// with <paramref name="refusal"/>, which is then sent once more.
    /// </summary>
    /// <returns>Whether anything was removed.</returns>
    protected virtual Task<bool> ClearRefusalAsync(
        NightscoutConnectorConfiguration config, IReadOnlyList<T> batch, string refusal, CancellationToken ct)
        => Task.FromResult(false);

    /// <summary>
    /// Runs once upstream has accepted <paramref name="items"/>, to tidy what an earlier write left there.
    /// It gets every item upstream accepted or already stores, also when others of the same batch failed.
    /// </summary>
    protected virtual Task AfterWrittenAsync(
        NightscoutConnectorConfiguration config, IReadOnlyList<T> items, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>
    /// The bound that lets a lookup of an <c>identifier</c> see a record of any age. Nightscout's
    /// <c>lib/server/query.js</c> (<c>enforceDateFilter</c>) narrows every find to the last four days unless
    /// it names <c>_id</c>, the collection's date field or <c>dateString</c>; <c>noDateFilter</c> is not
    /// reachable from the query string. The bound is not taken around the record's own time because an edit
    /// may have moved it, and the copy upstream still carries the old one. Nightscout writes
    /// <c>created_at</c> as an ISO-8601 string, which compares as a string at or above this one.
    /// </summary>
    protected virtual string AnyTimeQuery => $"find[created_at][$gte]={Uri.EscapeDataString("1970-01-01T00:00:00.000Z")}";

    /// <summary>At most this many copies are read back; more than one is already a duplicate.</summary>
    private const int LookupCount = 10;

    protected string IdentifierQuery(string path, IReadOnlyList<string> forms) =>
        $"{path}?{In("identifier", forms)}{AnyTimeQuery}&count={LookupCount}";

    /// <summary>Asks for a document by its <c>_id</c> as an ObjectId, the only form up to 15.0.6 it then matches.</summary>
    protected string IdQuery(string objectId) => $"{Endpoint}.json?find[_id]={Uri.EscapeDataString(objectId)}&count=1";

    /// <summary>Asks for a document by its <c>_id</c> as a string: a list is not cast to ObjectIds up to 15.0.6.</summary>
    protected string StringIdQuery(string id) => $"{Endpoint}.json?{In("_id", LegacyIdCase.UpstreamForms(id))}count=1";

    private static string In(string field, IReadOnlyList<string> values)
    {
        var query = new StringBuilder();
        for (var i = 0; i < values.Count; i++)
            query.Append($"find[{field}][$in][{i}]={Uri.EscapeDataString(values[i])}&");
        return query.ToString();
    }

    /// <returns>
    /// The copies <paramref name="pathAndQuery"/> reads, or null when the upstream could not say:
    /// the read failed (counted against the breaker by <see cref="ExchangeAsync"/>) or its body is not an
    /// array of documents with a string <c>_id</c> (counted here).
    /// </returns>
    protected async Task<IReadOnlyList<UpstreamCopy>?> FindAsync(
        NightscoutConnectorConfiguration config, string pathAndQuery, CancellationToken ct)
    {
        if (await ExchangeAsync(config, HttpMethod.Get, pathAndQuery, ct) is not { } body)
            return null;

        if (UpstreamCopy.Parse(body) is { } copies)
            return copies;

        RecordFailure(null, HttpMethod.Get);
        return null;
    }

    /// <summary>
    /// The copies upstream holds of the record <paramref name="id"/> names, by their <c>_id</c> or their
    /// <c>identifier</c>, until one is <paramref name="settled"/>: an edit that moved its record may have
    /// left more than one.
    /// </summary>
    /// <returns>Null when the upstream could not say. Nothing may then be sent: it could store a second copy.</returns>
    protected async Task<IReadOnlyList<UpstreamCopy>?> FindHeldAsync(
        NightscoutConnectorConfiguration config, string id, Func<UpstreamCopy, bool> settled, CancellationToken ct)
    {
        var byIdentifier = IdentifierQuery($"{Endpoint}.json", LegacyIdCase.UpstreamForms(id));
        string[] lookups = MongoObjectId.IsObjectId(id)
            ? [IdQuery(id), byIdentifier, StringIdQuery(id)]
            : [byIdentifier, StringIdQuery(id)];

        var held = new List<UpstreamCopy>();
        foreach (var lookup in lookups)
        {
            if (await FindAsync(config, lookup, ct) is not { } found)
                return null;

            // A read serves an ObjectId and its hex string alike, so only the query that found it tells them apart.
            var castsId = lookup == lookups[0] && MongoObjectId.IsObjectId(id);
            held.AddRange(found
                .Where(copy => held.All(h => h.Id != copy.Id))
                .Select(copy => castsId || (MongoObjectId.IsObjectId(copy.Id) && copy.Id != id) ? copy : copy.AsStringId()));
            if (held.Any(settled))
                break;
        }

        return held;
    }

    /// <summary>
    /// Deletes the document <paramref name="copy"/> was read from, by its own <c>_id</c> in the form it is
    /// stored in, which names no other document up to 15.0.6. From 15.0.7 either form names both.
    /// </summary>
    /// <returns>Whether upstream answered the delete.</returns>
    protected async Task<bool> RemoveAsync(NightscoutConnectorConfiguration config, UpstreamCopy copy, CancellationToken ct) =>
        await ExchangeAsync(
            config, HttpMethod.Delete,
            copy.IsStringId ? $"{Endpoint}/?{In("_id", [copy.Id]).TrimEnd('&')}" : $"{Endpoint}/{copy.Id}", ct) is not null;

    /// <summary>
    /// Every copy upstream holds of the record <paramref name="id"/> names (<see cref="FindHeldAsync"/>), or null when it
    /// could not say.
    /// </summary>
    protected virtual Task<IReadOnlyList<UpstreamCopy>?> FindEveryCopyAsync(
        NightscoutConnectorConfiguration config, string id, CancellationToken ct) => FindHeldAsync(config, id, _ => false, ct);

    /// <summary>Whether the <c>identifier</c> of <paramref name="copy"/> is what write-back sends the record <paramref name="id"/> names under.</summary>
    protected virtual bool IsSentUnder(UpstreamCopy copy, string id) => LegacyIdCase.NamesUpstream(copy.Identifier, id);

    /// <summary>Whether a delete the collection offers reaches <paramref name="copy"/>.</summary>
    protected virtual bool CanRemove(UpstreamCopy copy) => true;

    /// <summary>
    /// Removes <paramref name="document"/>: the copies that hold its id as their <c>identifier</c>, or every copy of the
    /// record when an edit wrote onto the original upstream held (<see cref="SentDocument.IsNocturnes"/> is false). A food
    /// or a profile is deleted by its <c>_id</c> instead. For a record an app uploaded, a copy held by its <c>_id</c> alone
    /// is that app's own.
    /// </summary>
    /// <returns>Whether upstream holds none of them now, as far as it answered.</returns>
    protected virtual async Task<bool> RemoveSentAsync(NightscoutConnectorConfiguration config, SentDocument document, CancellationToken ct)
    {
        if (await FindEveryCopyAsync(config, document.Id, ct) is not { } held)
            return false;

        var removed = true;
        foreach (var copy in held.Where(copy => !document.IsNocturnes || IsSentUnder(copy, document.Id)))
        {
            if (CanRemove(copy))
            {
                removed &= await RemoveAsync(config, copy, ct);
                continue;
            }

            removed = false;
            _logger.LogWarning(
                    "Nightscout holds {CopyId} under an id its {Endpoint} delete cannot reach, so it stays there", copy.Id, Endpoint);
        }

        return removed;
    }

    /// <summary>The records a delete is to take.</summary>
    /// <param name="Ids">The ids a send can name them by, beside those the delete is given.</param>
    /// <param name="ReadSentAsync">Reads what they were sent as, once they are deleted.</param>
    protected sealed record ToDelete(IEnumerable<string> Ids, Func<Task<IEnumerable<SentDocument>>> ReadSentAsync);

    /// <summary>
    /// <see cref="IUpstreamDeletion{T}.DeletingAsync{TResult}"/>, with <paramref name="find"/> reading the records before the
    /// delete.
    /// </summary>
    protected async Task<TResult> DeletingAsync<TResult>(
        Func<Task<ToDelete>> find, IReadOnlyCollection<string> ids, Func<Task<TResult>> delete, Func<TResult, bool> deleted,
        CancellationToken ct, Action<IReadOnlyCollection<string>>? committed)
    {
        ToDelete? records = null;
        await LoggingUnsentDeleteAsync(async () =>
        {
            if (!NightscoutPull.IsUnderWay && await ResolveIfReadyAsync(ct) is not null)
                records = await find();
        }, ct);

        var result = await delete();
        if (!deleted(result))
            return result;

        committed?.Invoke([.. ids.Union(records?.Ids ?? [])]);
        if (records is null)
            return result;

        // The delete stands by now, so its caller giving up must not keep it from being answered and announced.
        IReadOnlyCollection<SentDocument> sent = [];
        await LoggingUnsentDeleteAsync(async () => sent = [.. await records.ReadSentAsync()], CancellationToken.None);
        await RemoveAsync(sent, CancellationToken.None);
        return result;
    }

    /// <summary>The same for a collection whose rows keep the id they were sent under.</summary>
    protected Task<TResult> DeletingAsync<TResult>(
        IWriteBackSentIds<T> sentIds, IReadOnlyCollection<string> ids, Func<Task<TResult>> delete, Func<TResult, bool> deleted,
        CancellationToken ct, Action<IReadOnlyCollection<string>>? committed) =>
        DeletingAsync(
            () => Task.FromResult(new ToDelete([], async () => OwnDocuments(await sentIds.GetSentIdsAsync(ids, CancellationToken.None)))),
            ids, delete, deleted, ct, committed);

    /// <inheritdoc cref="IUpstreamDeletion{T}.RemoveAsync"/>
    public Task RemoveAsync(IReadOnlyCollection<string> sentIds, CancellationToken ct = default) =>
        RemoveAsync(OwnDocuments(sentIds), ct);

    /// <summary>The documents under <paramref name="sentIds"/>, each proven to be one write-back stored.</summary>
    protected static IReadOnlyCollection<SentDocument> OwnDocuments(IEnumerable<string> sentIds) =>
        [.. sentIds.Select(id => new SentDocument(id, IsNocturnes: true))];

    /// <inheritdoc cref="IUpstreamDeletion{T}.RemoveAcceptedAsync"/>
    public async Task RemoveAcceptedAsync(T sent, bool deletedUpstream, CancellationToken ct = default)
    {
        if (!_accepted.TryGetValue(sent, out _))
            return;

        IReadOnlyCollection<SentDocument> documents = [];
        await LoggingUnsentDeleteAsync(async () => documents = await DocumentsOfAsync(sent, ct), ct);
        await RemoveAsync([.. documents.Where(document => deletedUpstream || document.IsNocturnes)], ct);
    }

    /// <summary>
    /// The documents upstream may hold of <paramref name="sent"/>, which was deleted, that write-back stored or wrote
    /// onto; none unless a sink names them.
    /// </summary>
    protected virtual Task<IReadOnlyCollection<SentDocument>> DocumentsOfAsync(T sent, CancellationToken ct) =>
        Task.FromResult<IReadOnlyCollection<SentDocument>>([]);

    private Task RemoveAsync(IReadOnlyCollection<SentDocument> documents, CancellationToken ct) =>
        LoggingUnsentDeleteAsync(async () =>
        {
            foreach (var document in documents)
            {
                if (await ResolveIfReadyAsync(ct) is not { } config)
                    return;
                await RemoveSentAsync(config, document, ct);
            }
        }, ct);

    private async Task LoggingUnsentDeleteAsync(Func<Task> act, CancellationToken ct)
    {
        try
        {
            await act();
        }
        catch (Exception ex) when (ex is UnusableConnectorAddressException || ConnectorFaults.IsStoreFailure(ex, ct))
        {
            LogNotSent(ex, HttpMethod.Delete);
        }
    }

    /// <returns>The response body, or null when the request failed (counted against the breaker) or write-back is paused.</returns>
    protected async Task<string?> ExchangeAsync(
        NightscoutConnectorConfiguration config, HttpMethod method, string pathAndQuery, CancellationToken ct)
    {
        if (IsPausedFor(config))
            return null;

        try
        {
            using var request = NewRequest(config, method, pathAndQuery);

            using var response = await SendUpstreamAsync(config, request, ct);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(ct);
            ResumeIfSecretChanged(config);

            // A read answered says nothing of whether writes land, so only a write resets the breaker.
            if (method != HttpMethod.Get)
                _circuitBreaker.RecordSuccess(_tenant.TenantId);
            return body;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && !ConnectorFaults.IsFinalRefusal(ex))
        {
            PauseForRefusedCredential(config, method);
        }
        catch (Exception ex) when (IsFailedSend(ex, ct))
        {
            RecordFailure(ex, method);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest && !ConnectorFaults.IsFinalRefusal(ex))
        {
            LogRefusedDocument(method);
        }
        catch (HttpRequestException ex) when (ConnectorFaults.IsFinalRefusal(ex))
        {
            LogNotSent(ex, method);
        }

        return null;
    }

    private void ResumeIfSecretChanged(NightscoutConnectorConfiguration config) =>
        _circuitBreaker.ResumeUnlessPausedFor(_tenant.TenantId, NightscoutCircuitBreaker.Fingerprint(config.ApiSecret));

    private bool IsPausedFor(NightscoutConnectorConfiguration config) =>
        _circuitBreaker.IsPaused(_tenant.TenantId, NightscoutCircuitBreaker.Fingerprint(config.ApiSecret));

    /// <summary>
    /// Stops write-back for the tenant while it holds the secret the upstream refused: sending the next
    /// write with the same one would be refused as well. The refusal is not a failure of the upstream,
    /// so the circuit breaker does not count it.
    /// </summary>
    private void PauseForRefusedCredential(NightscoutConnectorConfiguration config, HttpMethod method)
    {
        var reason = NightscoutConnectorService.ApiSecretHeaderValue(config.ApiSecret) is null
            ? ConnectorWriteBackPause.NeedsApiSecret
            : ConnectorWriteBackPause.ApiSecretRefused;
        _circuitBreaker.Pause(_tenant.TenantId, reason, NightscoutCircuitBreaker.Fingerprint(config.ApiSecret));
        _logger.LogWarning(
            "Nightscout refused {Method} {Endpoint} with 401; write-back is paused ({Reason})",
            method, Endpoint, reason);
    }

    /// <summary>Counts a failed exchange with the upstream against the circuit breaker, and logs it.</summary>
    protected void RecordFailure(Exception? ex, HttpMethod method)
    {
        _circuitBreaker.RecordFailure(_tenant.TenantId);
        _logger.LogWarning(ex, "Nightscout write-back failed for {Method} {Endpoint}", method, Endpoint);
    }

    /// <summary>Logs a write that was never sent: the configuration did not load, or its URL is unusable.</summary>
    protected void LogNotSent(Exception ex, HttpMethod method) =>
        _logger.LogWarning(ex, "Nightscout write-back could not send {Method} {Endpoint}", method, Endpoint);

    /// <summary>
    /// Sends nothing: the event cannot tell a user's delete from a bulk one, nor a record write-back
    /// sent from one it never did. A copy is removed through
    /// <see cref="Nocturne.Core.Contracts.Events.ITreatmentUpstreamDeletion"/> or
    /// <see cref="Nocturne.Core.Contracts.Events.IUpstreamDeletion{T}"/>.
    /// </summary>
    public Task OnDeletedAsync(T? item, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// The one gate of every request write-back makes upstream. A connector that does not sync
    /// (<see cref="IConnectorConfigurationLoader{TConfig}"/> loads it with <c>Enabled</c> false) sends nothing
    /// either: the rest of its configuration may then be the instance's, which leads to a Nightscout that is not
    /// the tenant's. Nothing that happens meanwhile is queued: a change goes upstream when its record is next edited,
    /// and a delete never does.
    /// </summary>
    /// <returns>The tenant's configuration, or null when the connector or write-back is off, write-back is paused or its circuit breaker is open.</returns>
    protected async Task<NightscoutConnectorConfiguration?> ResolveIfReadyAsync(CancellationToken ct)
    {
        var config = _cachedConfig ??= await _configLoader.LoadForTenantAsync(ct);

        if (!config.Enabled || !config.WriteBackEnabled)
            return null;

        if (IsPausedFor(config))
        {
            _logger.LogDebug("Nightscout write-back is paused, skipping {Endpoint}", Endpoint);
            return null;
        }

        if (_circuitBreaker.IsWriteBackOpen(_tenant.TenantId))
        {
            _logger.LogDebug(
                "Nightscout write-back circuit breaker is open, skipping {Endpoint}",
                Endpoint);
            return null;
        }

        return config;
    }

    private async Task<HttpResponseMessage> SendUpstreamAsync(
        NightscoutConnectorConfiguration config, HttpRequestMessage request, CancellationToken ct)
    {
        using var reach = PrivateAddressPermit.Enter(config.ApprovedOrigins);
        return await _httpClient.SendAsync(request, ct);
    }

    private static HttpRequestMessage NewRequest(
        NightscoutConnectorConfiguration config, HttpMethod method, string pathAndQuery)
    {
        var request = new HttpRequestMessage(method, NightscoutAddress.Resolve(config.Url).For(pathAndQuery));
        if (NightscoutConnectorService.ApiSecretHeaderValue(config.ApiSecret) is { } secret)
            request.Headers.Add("api-secret", secret);
        return request;
    }

    /// <returns>The items of <paramref name="batch"/> upstream accepted or already stores.</returns>
    private async Task<IReadOnlyList<T>> SendCreatedAsync(
        NightscoutConnectorConfiguration config, List<T> batch, CancellationToken ct, bool cleared = false)
    {
        if (await TrySendAsync(config, HttpMethod.Post, await PrepareAsync(config, batch, ct), SerializerOptions, ct) is not { } outcome)
            return [];
        if (outcome.Refusal is not { } refusal)
            return batch;

        if (!IsAlreadyStored(refusal))
            return await ClearAndResendAsync<IReadOnlyList<T>>(
                config, batch, outcome, cleared, () => SendCreatedAsync(config, batch, ct, cleared: true), [], ct);

        if (batch.Count == 1)
        {
            _circuitBreaker.RecordSuccess(_tenant.TenantId);
            return batch;
        }

        var written = new List<T>(batch.Count);
        foreach (var item in batch)
            written.AddRange(await SendCreatedAsync(config, [item], ct));
        return written;
    }

    /// <summary>
    /// POSTs <paramref name="payload"/>, a create of <paramref name="batch"/>. A refusal
    /// <see cref="ClearRefusalAsync"/> clears sends it once more.
    /// </summary>
    /// <returns>Whether upstream accepted it.</returns>
    protected async Task<bool> SendCreateAsync<TPayload>(
        NightscoutConnectorConfiguration config,
        TPayload payload,
        IReadOnlyList<T> batch,
        JsonSerializerOptions? options,
        CancellationToken ct)
    {
        if (await TrySendAsync(config, HttpMethod.Post, payload, options, ct) is not { } outcome)
            return false;
        if (outcome.Refusal is null)
            return true;

        return await ClearAndResendAsync(
            config, batch, outcome, cleared: false, () => SendAsync(config, HttpMethod.Post, payload, options, ct), false, ct);
    }

    /// <returns>What <paramref name="resend"/> came to, or <paramref name="refused"/> when nothing was cleared.</returns>
    private async Task<TResult> ClearAndResendAsync<TResult>(
        NightscoutConnectorConfiguration config,
        IReadOnlyList<T> batch,
        SendOutcome outcome,
        bool cleared,
        Func<Task<TResult>> resend,
        TResult refused,
        CancellationToken ct)
    {
        if (!cleared && await ClearRefusalAsync(config, batch, outcome.Refusal!, ct))
            return await resend();

        RecordRefusal(outcome, HttpMethod.Post);
        return refused;
    }

    /// <summary>Sends <paramref name="payload"/> to <see cref="Endpoint"/>, recording the outcome on the circuit breaker.</summary>
    /// <returns>Whether upstream accepted it.</returns>
    protected async Task<bool> SendAsync<TPayload>(
        NightscoutConnectorConfiguration config,
        HttpMethod method,
        TPayload payload,
        JsonSerializerOptions? options,
        CancellationToken ct)
    {
        if (await TrySendAsync(config, method, payload, options, ct) is not { } outcome)
            return false;
        if (outcome.Refusal is null)
            return true;

        RecordRefusal(outcome, method);
        return false;
    }

    /// <summary>What an upstream write came to; a transport failure is recorded where it happens.</summary>
    /// <param name="Refusal">The body a non-success response carried, or null when it was accepted.</param>
    /// <param name="Status">What the write was answered with.</param>
    private readonly record struct SendOutcome(string? Refusal, HttpStatusCode Status);

    /// <summary>
    /// Logs a write upstream refused, and counts it against the circuit breaker unless it is a 400: that is an
    /// answer about the document sent, which would be the same for it on any day and says nothing of the next one.
    /// </summary>
    private void RecordRefusal(SendOutcome outcome, HttpMethod method)
    {
        if (outcome.Status == HttpStatusCode.BadRequest)
            LogRefusedDocument(method);
        else
            RecordFailure(null, method);
    }

    private void LogRefusedDocument(HttpMethod method) =>
        _logger.LogWarning("Nightscout refused the document of {Method} {Endpoint} with 400", method, Endpoint);

    /// <summary>
    /// A send the upstream did not answer. An unusable configured address is a fault of the
    /// configuration, not of the upstream, so it does not count against the circuit breaker.
    /// </summary>
    private static bool IsFailedSend(Exception ex, CancellationToken ct) =>
        (ex is HttpRequestException { StatusCode: not HttpStatusCode.BadRequest } or IOException && !ConnectorFaults.IsFinalRefusal(ex))
        || CallerCancellation.IsTimeout(ex, ct);

    /// <returns>The outcome of a write the upstream answered, or null when the request failed.</returns>
    private async Task<SendOutcome?> TrySendAsync<TPayload>(
        NightscoutConnectorConfiguration config,
        HttpMethod method,
        TPayload payload,
        JsonSerializerOptions? options,
        CancellationToken ct)
    {
        if (IsPausedFor(config))
            return null;

        try
        {
            using var request = NewRequest(config, method, Endpoint);
            request.Content = JsonContent.Create(payload, options: options);

            using var response = await SendUpstreamAsync(config, request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                PauseForRefusedCredential(config, method);
                return null;
            }

            if (!response.IsSuccessStatusCode)
                return new SendOutcome(await response.Content.ReadAsStringAsync(ct), response.StatusCode);

            ResumeIfSecretChanged(config);
            _circuitBreaker.RecordSuccess(_tenant.TenantId);
            return new SendOutcome(null, response.StatusCode);
        }
        catch (Exception ex) when (IsFailedSend(ex, ct))
        {
            RecordFailure(ex, method);
            return null;
        }
    }
}
