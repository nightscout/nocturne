using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Configuration;
using Nocturne.API.Helpers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Legacy.Socket;

/// <summary>
/// A document a <c>dbAdd</c> stored or matched. <paramref name="Written"/> when the add stored the
/// document it sent, which upstream answers with that document; false when it matched a stored one.
/// </summary>
public sealed record LegacySocketStored(JsonObject Document, bool Written);

/// <summary>
/// One collection a classic socket writes, through the domain service its v1 REST endpoints use.
/// Documents are read and served as those endpoints read and serve them.
/// </summary>
public interface ILegacySocketCollection
{
    /// <summary>The collection's name in upstream's <c>supportedCollections</c>.</summary>
    string Name { get; }

    /// <summary>The stored document <paramref name="id"/> names, read once for a change to it; or null when none is.</summary>
    Task<ILegacySocketDocument?> FindAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Stores a <c>dbAdd</c> document that already carries upstream's defaults. Returns the stored
    /// document a re-send matches, or the one stored, as v1 reads serve it, or nothing when nothing
    /// could be stored.
    /// </summary>
    Task<IReadOnlyList<LegacySocketStored>> AddAsync(JsonObject document, CancellationToken cancellationToken);

    /// <summary>
    /// The wire name the collection's document reads <paramref name="key"/> as, which an update's keys
    /// are resolved to before anything reads them. A key the document does not know stays as sent.
    /// </summary>
    string WireName(string key);

    /// <summary>Deletes the document <paramref name="id"/> names as a user delete, as the v1 DELETE does.</summary>
    Task RemoveAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Whether <paramref name="writeScopes"/> allow the write the collection's v1 endpoints check
    /// beyond the collection's own write scope: storing the new <paramref name="document"/>, or, when it
    /// is null, deleting a stored one.
    /// </summary>
    bool Permits(JsonObject? document, IReadOnlySet<string> writeScopes);

    /// <summary><see cref="Permits"/> for a <c>dbAdd</c>, whose ids may name a stored document.</summary>
    Task<bool> PermitsAddAsync(JsonObject document, IReadOnlySet<string> writeScopes, CancellationToken cancellationToken) =>
        Task.FromResult(Permits(document, writeScopes));
}

/// <summary>
/// A stored document <see cref="ILegacySocketCollection.FindAsync"/> read. Its checks and its change act on
/// that read, so a change is judged against the record it writes over.
/// </summary>
public interface ILegacySocketDocument
{
    /// <summary>The document as v1 reads serve it, the caller's to change.</summary>
    JsonObject Body { get; }

    /// <summary>
    /// <see cref="ILegacySocketCollection.Permits"/> for storing <paramref name="document"/> over this one,
    /// or, when it is null, deleting this one.
    /// </summary>
    bool Permits(JsonObject? document, IReadOnlySet<string> writeScopes);

    /// <summary>
    /// Sets the top-level fields <paramref name="set"/> holds and removes those <paramref name="unset"/>
    /// names, all by wire name as <see cref="ILegacySocketCollection.WireName"/> resolves them. Every other
    /// field stays as read, including state its wire form does not carry. False when the domain refused
    /// the document.
    /// </summary>
    Task<bool> ChangeAsync(JsonObject set, IReadOnlyCollection<string> unset, CancellationToken cancellationToken);

    /// <summary>Deletes this document, which a change marked <c>isValid: false</c>, as a user delete.</summary>
    Task RemoveAsync(CancellationToken cancellationToken);
}

/// <summary>
/// A collection stored as <typeparamref name="T"/>. A new document with no <c>_id</c> gets a fresh
/// ObjectId, as upstream's insert gives it, and one whose <c>_id</c> is already stored is not
/// stored, as upstream's insert fails on the duplicate key.
/// </summary>
public abstract class LegacySocketCollection<T> : ILegacySocketCollection where T : class
{
    public abstract string Name { get; }

    /// <summary>
    /// The records <paramref name="id"/> names: none, or the one a change applies to followed by any other
    /// the collection's checks judge with it.
    /// </summary>
    protected abstract Task<IReadOnlyList<T>> GetAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="GetAsync"/> for the <paramref name="id"/> <paramref name="record"/> was sent under in a <c>dbAdd</c>,
    /// which mostly names nothing yet.
    /// </summary>
    protected virtual Task<IReadOnlyList<T>> GetUploadedAsync(T record, string id, CancellationToken cancellationToken) =>
        GetAsync(id, cancellationToken);

    /// <summary>The id the document a client holds as <paramref name="id"/> is reached by now.</summary>
    protected virtual Task<string> CurrentIdAsync(string id, CancellationToken cancellationToken) => Task.FromResult(id);

    /// <summary>The records stored for <paramref name="record"/>, or none when the domain refused it.</summary>
    protected abstract Task<IReadOnlyList<T>> CreateAsync(T record, CancellationToken cancellationToken);

    /// <summary>Saves <paramref name="record"/> over the stored one, or false when the domain refused it.</summary>
    protected abstract Task<bool> UpdateAsync(string id, T record, CancellationToken cancellationToken);

    protected abstract Task DeleteAsync(string id, CancellationToken cancellationToken);

    /// <summary>Deletes the document a change marked <c>isValid: false</c>, which its app took back.</summary>
    protected virtual Task TakeBackAsync(string id, CancellationToken cancellationToken) => DeleteAsync(id, cancellationToken);

    protected abstract void SetId(T record, string id);

    /// <summary>
    /// The time of <paramref name="record"/>, by which a record stored under the id of a document sent without one
    /// (<see cref="IdOfContent"/>) is known for that document; null when the collection gives every such document a
    /// fresh id.
    /// </summary>
    protected virtual long? TimeOf(T record) => null;

    /// <summary>Whether a person deleted the document stored under <paramref name="id"/>.</summary>
    protected virtual Task<bool> IsDeletedAsync(string id, CancellationToken cancellationToken) => Task.FromResult(false);

    /// <summary>
    /// An id made of all that <paramref name="document"/> holds. Two sends of one document that overlap both match nothing
    /// stored, so only an id they share keeps them one; documents that differ in anything share none.
    /// </summary>
    protected string IdOfContent(JsonObject document) => MongoObjectId.Derive($"{Name}\n{document.ToJsonString()}");

    /// <summary>
    /// What the collection answers a new document with when it re-sends a stored one, or null when it
    /// does not. An empty answer stores nothing.
    /// </summary>
    protected virtual Task<IReadOnlyList<LegacySocketStored>?> DeduplicateAsync(
        T record, JsonObject document, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<LegacySocketStored>?>(null);

    /// <summary>The <c>_id</c> <paramref name="document"/> was sent with, as text, or null when it has none.</summary>
    protected static string? SentId(JsonObject document) =>
        document["_id"] is JsonValue sentId && sentId.ToString() is { Length: > 0 } id ? id : null;

    /// <summary>A document read as the collection's v1 endpoints read it, prepared as they prepare it.</summary>
    protected T Read(JsonObject document)
    {
        var sent = JsonSerializer.SerializeToElement(WithTextForNumbers(document));
        var record = NightscoutJsonBody.ReadObject<T>(sent)
            ?? throw new JsonException($"A {Name} document read as null.");
        KeepSent(record, sent);
        return Prepare(record);
    }

    /// <summary>
    /// <paramref name="document"/> with a number sent as its id or as its time in the text form the record holds, the
    /// time as Unix milliseconds, as <see cref="NightscoutUploadBody"/> reads one. Every other value is read strictly: a
    /// dose left out unseen would be acked as stored.
    /// </summary>
    private static JsonObject WithTextForNumbers(JsonObject document)
    {
        var read = (JsonObject)document.DeepClone();
        if (read["_id"]?.GetValueKind() == JsonValueKind.Number)
            read["_id"] = SentId(document);
        foreach (var field in new[] { "created_at", "startDate" })
        {
            if (read[field]?.GetValueKind() == JsonValueKind.Number
                && read[field]!.Deserialize<double>() is >= 0 and < MaxMills and var mills)
                read[field] = IsoTimestamp.FromUnixMilliseconds((long)mills);
        }
        return read;
    }

    /// <summary>The end of the year 9999, the last that an ISO time of four digits names.</summary>
    private const double MaxMills = 253402300800000;

    /// <summary>Keeps what <paramref name="sent"/> holds and <paramref name="record"/> cannot. Nothing by default.</summary>
    protected virtual void KeepSent(T record, JsonElement sent)
    {
    }

    /// <summary>
    /// Tells of <paramref name="sent"/>, which could not be read: a new document, or, with an <paramref name="id"/>, the
    /// fields a change sets on the stored one it names. Nothing by default.
    /// </summary>
    protected virtual Task OnUnreadAsync(string? id, JsonElement sent) => Task.CompletedTask;

    /// <summary>The preparation the collection's v1 endpoints give a record they write.</summary>
    protected virtual T Prepare(T record) => record;

    /// <summary>The fields that give a document its time, a change to which moves it.</summary>
    private static readonly IReadOnlySet<string> TimeFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "created_at", "mills", "date", "dateString", "utcOffset", "eventTime", "timestamp",
    };

    /// <summary>
    /// Makes the change <paramref name="merge"/> applies to <paramref name="record"/>, which sets the fields
    /// <paramref name="named"/> names and removes those <paramref name="unset"/> names, then does what the
    /// collection's v1 write does to them. A change to a time field releases the stored time first
    /// (<see cref="Retime"/>), so the change moves the record.
    /// </summary>
    protected virtual void Merge(
        T record, IReadOnlyCollection<string> named, IReadOnlyCollection<string> unset, Action merge)
    {
        var retimed = named.Concat(unset).Any(TimeFields.Contains);
        if (retimed)
            Retime(record);
        merge();
        PrepareChange(record, named, retimed);
    }

    /// <summary>
    /// What the collection's v1 write does to the fields <paramref name="named"/> names of
    /// <paramref name="record"/> after the change, and only to them: <paramref name="retimed"/> when the
    /// change named a time field. Nothing by default.
    /// </summary>
    protected virtual void PrepareChange(T record, IReadOnlyCollection<string> named, bool retimed)
    {
    }

    /// <summary>The patch <paramref name="set"/> applies as, which a collection may narrow to what its record reads.</summary>
    protected virtual JsonElement PatchOf(JsonObject set) => JsonSerializer.SerializeToElement(set);

    /// <summary>
    /// Settles the time of <paramref name="record"/> on the fields that give it, which a change to
    /// them then moves, as upstream's <c>mills</c> is computed on load and never stored.
    /// </summary>
    protected virtual void Retime(T record)
    {
    }

    public string WireName(string key) => JsonMergePatch.WireName<T>(key, NightscoutJsonBody.Options);

    public async Task<ILegacySocketDocument?> FindAsync(string id, CancellationToken cancellationToken)
    {
        id = await CurrentIdAsync(id, cancellationToken);
        return await GetAsync(id, cancellationToken) is [var record, ..] and var stored
            ? new Document(this, id, record, stored)
            : null;
    }

    public async Task<IReadOnlyList<LegacySocketStored>> AddAsync(JsonObject document, CancellationToken cancellationToken)
    {
        T record;
        try
        {
            record = Read(document);
        }
        catch (JsonException)
        {
            await OnUnreadAsync(id: null, JsonSerializer.SerializeToElement(document));
            throw;
        }

        if (await DeduplicateAsync(record, document, cancellationToken) is { } duplicate)
            return duplicate;

        if (SentId(document) is { } id)
        {
            SetId(record, id);
            if ((await GetUploadedAsync(record, await CurrentIdAsync(id, cancellationToken), cancellationToken)).Count > 0)
                return [];
        }
        else
        {
            var own = IdOfContent(document);
            SetId(record, own);
            if (TimeOf(record) is not { } at)
            {
                SetId(record, MongoObjectId.NewObjectId());
            }
            else if (await GetUploadedAsync(record, own, cancellationToken) is [var held, ..])
            {
                // Stored since the match by the other send of this document, unless it was moved since: then it is another event.
                if (TimeOf(held) == at)
                    return [Matched(held)];
                SetId(record, MongoObjectId.NewObjectId());
            }
            else if (await IsDeletedAsync(own, cancellationToken))
            {
                SetId(record, MongoObjectId.NewObjectId());
            }
        }

        return [.. (await CreateAsync(record, cancellationToken)).Select(Written)];
    }

    private async Task<bool> ChangeAsync(
        string id, T record, JsonObject set, IReadOnlyCollection<string> unset, CancellationToken cancellationToken)
    {
        try
        {
            Merge(record, [.. set.Select(field => field.Key)], unset, () => JsonMergePatch.ApplyInPlace(
                record, PatchOf(WithTextForNumbers(set)), KeepSent, unset, options: NightscoutJsonBody.Options));
        }
        catch (JsonException)
        {
            await OnUnreadAsync(id, JsonSerializer.SerializeToElement(set));
            throw;
        }

        SetId(record, id);
        return await UpdateAsync(id, record, cancellationToken);
    }

    public async Task RemoveAsync(string id, CancellationToken cancellationToken) =>
        await DeleteAsync(await CurrentIdAsync(id, cancellationToken), cancellationToken);

    public bool Permits(JsonObject? document, IReadOnlySet<string> writeScopes) => Permits([], document, writeScopes);

    public virtual Task<bool> PermitsAddAsync(
        JsonObject document, IReadOnlySet<string> writeScopes, CancellationToken cancellationToken) =>
        Task.FromResult(Permits(document, writeScopes));

    /// <summary>
    /// <see cref="ILegacySocketCollection.Permits"/> for storing <paramref name="document"/> over
    /// <paramref name="stored"/>, the records an id named (none for a new document), or, when
    /// <paramref name="document"/> is null, deleting them. True: the collection's v1 endpoints check
    /// nothing beyond its write scope.
    /// </summary>
    protected virtual bool Permits(IReadOnlyList<T> stored, JsonObject? document, IReadOnlySet<string> writeScopes) =>
        true;

    /// <summary>The records <paramref name="stored"/> holds: none, or the one.</summary>
    protected static IReadOnlyList<T> NoneOrOne(T? stored) => stored is null ? [] : [stored];

    /// <summary>An update the domain does not refuse.</summary>
    protected static async Task<bool> Accepted(Task update)
    {
        await update;
        return true;
    }

    protected static LegacySocketStored Matched(T stored) => new(NightscoutJsonBody.ToServed(stored), false);

    protected static LegacySocketStored Written(T stored) => new(NightscoutJsonBody.ToServed(stored), true);

    /// <summary>What a bulk create stored, or nothing when it stored none of it.</summary>
    protected static IReadOnlyList<TRecord> Stored<TRecord>(BulkWrite<TRecord> write) =>
        write.SkippedDeleted > 0 || write.Rejected.Count > 0 ? [] : write;

    private sealed class Document(LegacySocketCollection<T> collection, string id, T record, IReadOnlyList<T> stored)
        : ILegacySocketDocument
    {
        public JsonObject Body { get; } = NightscoutJsonBody.ToBody(record);

        public bool Permits(JsonObject? document, IReadOnlySet<string> writeScopes) =>
            collection.Permits(stored, document, writeScopes);

        public Task<bool> ChangeAsync(
            JsonObject set, IReadOnlyCollection<string> unset, CancellationToken cancellationToken) =>
            collection.ChangeAsync(id, record, set, unset, cancellationToken);

        public Task RemoveAsync(CancellationToken cancellationToken) => collection.TakeBackAsync(id, cancellationToken);
    }
}
