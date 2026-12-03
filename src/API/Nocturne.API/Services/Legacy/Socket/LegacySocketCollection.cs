using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Configuration;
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

    /// <summary>
    /// The stored document <paramref name="id"/> names, whole, so a change to it saved by
    /// <see cref="ReplaceAsync"/> keeps every field it does not name; or null when none is.
    /// </summary>
    Task<JsonObject?> FindAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Stores a <c>dbAdd</c> document that already carries upstream's defaults. Returns the stored
    /// document a re-send matches, or the one stored, as v1 reads serve it, or nothing when nothing
    /// could be stored.
    /// </summary>
    Task<IReadOnlyList<LegacySocketStored>> AddAsync(JsonObject document, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the stored document <paramref name="id"/> names with <paramref name="document"/>. False
    /// when the domain refused the document.
    /// </summary>
    Task<bool> ReplaceAsync(string id, JsonObject document, CancellationToken cancellationToken);

    /// <summary>Deletes the document <paramref name="id"/> names as a user delete, as the v1 DELETE does.</summary>
    Task RemoveAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Whether <paramref name="writeScopes"/> allow the write the collection's v1 endpoints check
    /// beyond the collection's own write scope: storing <paramref name="document"/> under
    /// <paramref name="id"/> (null for a new document), or, when <paramref name="document"/> is null,
    /// deleting what <paramref name="id"/> names.
    /// </summary>
    Task<bool> PermitsAsync(
        string? id, JsonObject? document, IReadOnlySet<string> writeScopes, CancellationToken cancellationToken);
}

/// <summary>
/// A collection stored as <typeparamref name="T"/>. A new document with no <c>_id</c> gets a fresh
/// ObjectId, as upstream's insert gives it, and one whose <c>_id</c> is already stored is not
/// stored, as upstream's insert fails on the duplicate key.
/// </summary>
public abstract class LegacySocketCollection<T> : ILegacySocketCollection where T : class
{
    public abstract string Name { get; }

    protected abstract Task<T?> GetAsync(string id, CancellationToken cancellationToken);

    /// <summary>The records stored for <paramref name="record"/>, or none when the domain refused it.</summary>
    protected abstract Task<IReadOnlyList<T>> CreateAsync(T record, CancellationToken cancellationToken);

    /// <summary>Saves <paramref name="record"/> over the stored one, or false when the domain refused it.</summary>
    protected abstract Task<bool> UpdateAsync(string id, T record, CancellationToken cancellationToken);

    protected abstract Task DeleteAsync(string id, CancellationToken cancellationToken);

    protected abstract void SetId(T record, string id);

    /// <summary>
    /// What the collection answers a new document with when it re-sends a stored one, or null when it
    /// does not. An empty answer stores nothing.
    /// </summary>
    protected virtual Task<IReadOnlyList<LegacySocketStored>?> DeduplicateAsync(
        T record, JsonObject document, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<LegacySocketStored>?>(null);

    /// <summary>A document read as the collection's v1 endpoints read it, prepared as they prepare it.</summary>
    protected virtual T Read(JsonObject document) =>
        NightscoutJsonBody.ReadObject<T>(JsonSerializer.SerializeToElement(document))
            ?? throw new JsonException($"A {Name} document read as null.");

    public async Task<JsonObject?> FindAsync(string id, CancellationToken cancellationToken) =>
        await GetAsync(id, cancellationToken) is { } stored ? NightscoutJsonBody.ToBody(stored) : null;

    public async Task<IReadOnlyList<LegacySocketStored>> AddAsync(JsonObject document, CancellationToken cancellationToken)
    {
        var record = Read(document);
        if (await DeduplicateAsync(record, document, cancellationToken) is { } duplicate)
            return duplicate;

        if (document["_id"] is JsonValue sentId && sentId.ToString() is { Length: > 0 } id)
        {
            if (await GetAsync(id, cancellationToken) is not null)
                return [];
            SetId(record, id);
        }
        else
        {
            SetId(record, MongoObjectId.NewObjectId());
        }

        return [.. (await CreateAsync(record, cancellationToken)).Select(Written)];
    }

    public async Task<bool> ReplaceAsync(string id, JsonObject document, CancellationToken cancellationToken)
    {
        var record = Read(document);
        SetId(record, id);
        return await UpdateAsync(id, record, cancellationToken);
    }

    public Task RemoveAsync(string id, CancellationToken cancellationToken) => DeleteAsync(id, cancellationToken);

    /// <summary>True: the collection's v1 endpoints check nothing beyond its write scope.</summary>
    public virtual Task<bool> PermitsAsync(
        string? id, JsonObject? document, IReadOnlySet<string> writeScopes, CancellationToken cancellationToken) =>
        Task.FromResult(true);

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
}
