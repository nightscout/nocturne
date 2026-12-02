using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Configuration;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Legacy.Socket;

/// <summary>
/// One collection a classic socket writes, through the domain service its v1 REST endpoints use.
/// Documents are read and served as those endpoints read and serve them.
/// </summary>
public interface ILegacySocketCollection
{
    /// <summary>The collection's name in upstream's <c>supportedCollections</c>.</summary>
    string Name { get; }

    /// <summary>The stored document <paramref name="id"/> names, as v1 reads serve it, or null when none is.</summary>
    Task<JsonObject?> FindAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Stores a <c>dbAdd</c> document that already carries upstream's defaults. Returns the stored
    /// document a re-send matches, or the one stored, or nothing when nothing could be stored.
    /// </summary>
    Task<IReadOnlyList<JsonObject>> AddAsync(JsonObject document, CancellationToken cancellationToken);

    /// <summary>Replaces the stored document <paramref name="id"/> names with <paramref name="document"/>.</summary>
    Task ReplaceAsync(string id, JsonObject document, CancellationToken cancellationToken);

    /// <summary>Deletes the document <paramref name="id"/> names as a user delete, as the v1 DELETE does.</summary>
    Task RemoveAsync(string id, CancellationToken cancellationToken);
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

    protected abstract Task UpdateAsync(string id, T record, CancellationToken cancellationToken);

    protected abstract Task DeleteAsync(string id, CancellationToken cancellationToken);

    protected abstract void SetId(T record, string id);

    /// <summary>
    /// What the collection answers a new document with when it re-sends a stored one, or null when it
    /// does not. An empty answer stores nothing.
    /// </summary>
    protected virtual Task<IReadOnlyList<JsonObject>?> DeduplicateAsync(
        T record, JsonObject document, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<JsonObject>?>(null);

    /// <summary>A document read as the collection's v1 endpoints read it, prepared as they prepare it.</summary>
    protected virtual T Read(JsonObject document) =>
        NightscoutJsonBody.ReadObject<T>(JsonSerializer.SerializeToElement(document))
            ?? throw new JsonException($"A {Name} document read as null.");

    public async Task<JsonObject?> FindAsync(string id, CancellationToken cancellationToken) =>
        await GetAsync(id, cancellationToken) is { } stored ? NightscoutJsonBody.ToObject(stored) : null;

    public async Task<IReadOnlyList<JsonObject>> AddAsync(JsonObject document, CancellationToken cancellationToken)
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

        return [.. (await CreateAsync(record, cancellationToken)).Select(NightscoutJsonBody.ToObject)];
    }

    public async Task ReplaceAsync(string id, JsonObject document, CancellationToken cancellationToken)
    {
        var record = Read(document);
        SetId(record, id);
        await UpdateAsync(id, record, cancellationToken);
    }

    public Task RemoveAsync(string id, CancellationToken cancellationToken) => DeleteAsync(id, cancellationToken);

    /// <summary>What a bulk create stored, or nothing when it stored none of it.</summary>
    protected static IReadOnlyList<TRecord> Stored<TRecord>(BulkWrite<TRecord> write) =>
        write.SkippedDeleted > 0 || write.Rejected.Count > 0 ? [] : write;
}
