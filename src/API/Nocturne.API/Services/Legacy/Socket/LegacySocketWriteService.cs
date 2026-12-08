using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Legacy.Socket;

/// <summary>
/// A classic Nightscout socket's writes (<c>dbAdd</c>, <c>dbUpdate</c>, <c>dbUpdateUnset</c>,
/// <c>dbRemove</c>), answered as Nightscout v15.0.9's <c>lib/server/websocket.js</c> answers them. The
/// bridge forwards each message with the socket's own credential, so every write is the credential's
/// and goes through the domain services its v1 REST writes use.
/// </summary>
public sealed class LegacySocketWriteService(
    IEnumerable<ILegacySocketCollection> collections,
    TimeProvider timeProvider,
    ILogger<LegacySocketWriteService> logger)
{
    private const string UnableToUpdate = "Unable to process update";

    private const string NotPermitted = "Not permitted";

    /// <summary>
    /// Upstream computes <c>mills</c> on load and never stores it. A served one would outrank the
    /// <c>created_at</c> or <c>date</c> an update changes, so an update starts without it.
    /// </summary>
    private const string ComputedTime = "mills";

    private readonly IReadOnlyDictionary<string, ILegacySocketCollection> _collections =
        collections.ToDictionary(collection => collection.Name, StringComparer.Ordinal);

    /// <summary>The ack the socket's message is answered with.</summary>
    public async Task<JsonNode> HandleAsync(
        LegacySocketEvent socketEvent,
        JsonElement message,
        bool authorized,
        LegacySocketPermissions permissions,
        CancellationToken cancellationToken)
    {
        if (LegacySocketConditions.Refusal(socketEvent, message, authorized, permissions) is { } refusal)
        {
            logger.LogDebug("Classic socket {Event} refused: {Result}", socketEvent, refusal);
            return Result(refusal);
        }

        var collection = _collections[message.GetProperty("collection").GetString()!];
        var id = LegacySocketConditions.IdOf(message);
        return socketEvent switch
        {
            LegacySocketEvent.DbAdd => await AddAsync(
                collection, message.GetProperty("data"), permissions, cancellationToken),
            LegacySocketEvent.DbUpdate => await UpdateAsync(
                collection, id!, Object(message.GetProperty("data")).Select(field => field.Key).ToList(),
                stored => LegacySocketUpdate.Set(stored, Object(message.GetProperty("data"))),
                permissions, cancellationToken),
            LegacySocketEvent.DbUpdateUnset => await UpdateAsync(
                collection, id!, message.GetProperty("data").EnumerateObject().Select(field => field.Name)
                    .Where(name => !LegacySocketUpdate.ServerFields.Contains(name)).ToList(),
                stored => Unset(stored, message.GetProperty("data")), permissions, cancellationToken),
            _ => await RemoveAsync(collection, id!, permissions, cancellationToken),
        };
    }

    /// <summary>
    /// Stores each document in turn, with upstream's defaults, and answers the stored documents. A
    /// document that cannot be stored adds nothing to the answer. A document the credential may not
    /// store refuses the whole message before any is stored, as the v1 POST refuses the whole batch.
    /// </summary>
    private async Task<JsonNode> AddAsync(
        ILegacySocketCollection collection,
        JsonElement data,
        LegacySocketPermissions permissions,
        CancellationToken cancellationToken)
    {
        var documents = LegacySocketConditions.Documents(data).Select(Object).ToList();
        foreach (var document in documents)
        {
            ApplyDefaults(collection.Name, document);
            if (!await PermitsAsync(collection, null, document, permissions, cancellationToken))
                return Result(NotPermitted);
        }

        var answer = new JsonArray();
        foreach (var document in documents)
        {
            try
            {
                foreach (var stored in await collection.AddAsync(document, cancellationToken))
                    answer.Add(stored.Written ? Echo(stored.Document, document)
                        : permissions.Read ? stored.Document
                        : Echo(stored.Document, document, ["_id"]));
            }
            catch (JsonException ex)
            {
                logger.LogDebug(ex, "Classic socket dbAdd to {Collection} could not be read", collection.Name);
            }
        }

        return answer;
    }

    /// <summary>
    /// Changes the fields <paramref name="paths"/> name on the stored document <paramref name="id"/> names,
    /// or deletes it as the user when the change marks it <c>isValid: false</c>, which is how AAPS
    /// deletes. <paramref name="change"/> is checked against the document as v1 serves it; the stored
    /// record then changes in the named fields alone. Answers success when nothing is stored under the
    /// id, as upstream's update by a filter that matches nothing does.
    /// </summary>
    private async Task<JsonNode> UpdateAsync(
        ILegacySocketCollection collection,
        string id,
        IReadOnlyList<string> paths,
        Func<JsonObject, bool> change,
        LegacySocketPermissions permissions,
        CancellationToken cancellationToken)
    {
        if (await collection.FindAsync(id, cancellationToken) is not { } stored)
            return Result("success");

        stored.Remove(ComputedTime);
        if (!change(stored))
            return Result(UnableToUpdate);

        var removes = stored.Any(field =>
            field.Key.Equals("isValid", StringComparison.OrdinalIgnoreCase) && field.Value?.GetValueKind() == JsonValueKind.False);
        if (!await PermitsAsync(collection, id, removes ? null : stored, permissions, cancellationToken))
            return Result(NotPermitted);

        try
        {
            if (removes)
                await collection.RemoveAsync(id, cancellationToken);
            else
            {
                var (set, unset) = LegacySocketUpdate.NamedBy(stored, paths);
                if (!await collection.ChangeAsync(id, set, unset, cancellationToken))
                    return Result(UnableToUpdate);
            }
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Classic socket update of {Collection} {Id} could not be read", collection.Name, id);
            return Result(UnableToUpdate);
        }
        catch (ArgumentException ex) when (ex is not ArgumentNullException)
        {
            logger.LogDebug(ex, "Classic socket update of {Collection} {Id} was refused by the domain", collection.Name, id);
            return Result(UnableToUpdate);
        }

        return Result("success");
    }

    private async Task<JsonNode> RemoveAsync(
        ILegacySocketCollection collection,
        string id,
        LegacySocketPermissions permissions,
        CancellationToken cancellationToken)
    {
        if (!await PermitsAsync(collection, id, null, permissions, cancellationToken))
            return Result(NotPermitted);

        await collection.RemoveAsync(id, cancellationToken);
        return Result("success");
    }

    /// <summary>
    /// <see cref="ILegacySocketCollection.PermitsAsync"/>. A document it cannot read is let through, since
    /// the write reads it the same way and stores nothing.
    /// </summary>
    private async Task<bool> PermitsAsync(
        ILegacySocketCollection collection,
        string? id,
        JsonObject? document,
        LegacySocketPermissions permissions,
        CancellationToken cancellationToken)
    {
        try
        {
            if (await collection.PermitsAsync(id, document, permissions.WriteScopes, cancellationToken))
                return true;
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Classic socket write to {Collection} could not be read", collection.Name);
            return true;
        }

        logger.LogDebug("Classic socket write to {Collection} refused beyond its write scope", collection.Name);
        return false;
    }

    private static bool Unset(JsonObject stored, JsonElement fields) =>
        LegacySocketUpdate.Unset(stored, fields.EnumerateObject().Select(field => field.Name));

    /// <summary>Upstream's <c>prepareDbAddDocument</c>: a treatment's event type, and every document's time.</summary>
    private void ApplyDefaults(string collection, JsonObject document)
    {
        if (collection == LegacySocketConditions.Treatments && !document.ContainsKey("eventType"))
            document["eventType"] = "<none>";
        if (!document.ContainsKey("created_at"))
            document["created_at"] = IsoTimestamp.Format(timeProvider.GetUtcNow().UtcDateTime);
    }

    /// <summary>The fields upstream's insert adds to the document it was sent.</summary>
    private static readonly string[] InsertedFields = ["_id", "srvCreated", "srvModified"];

    /// <summary>
    /// The document the client sent with <paramref name="fields"/> of the stored one. Upstream answers
    /// an insert with what it inserted, and a match to a caller that may not read with the sent fields
    /// and the stored <c>_id</c> alone (<c>visibleWriteResult</c>), so a re-send tells it nothing new.
    /// </summary>
    private static JsonObject Echo(JsonObject stored, JsonObject submitted, string[]? fields = null)
    {
        var echo = (JsonObject)submitted.DeepClone();
        foreach (var field in fields ?? InsertedFields)
        {
            if (stored.TryGetPropertyValue(field, out var value))
                echo[field] = value?.DeepClone();
        }
        return echo;
    }

    private static JsonObject Object(JsonElement element) =>
        JsonObject.Create(element) ?? throw new JsonException("A classic socket document was not an object.");

    private static JsonObject Result(string result) => new() { ["result"] = result };
}
