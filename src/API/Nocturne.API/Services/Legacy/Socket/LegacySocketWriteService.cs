using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Legacy.Socket;

/// <summary>
/// A classic Nightscout socket's writes (<c>dbAdd</c>, <c>dbUpdate</c>, <c>dbUpdateUnset</c>,
/// <c>dbRemove</c>), answered as Nightscout v15.0.9's <c>lib/server/websocket.js</c> answers them. The
/// bridge forwards each message with the socket's own credential, so every write is the credential's
/// and goes through the domain services its v1 REST writes use.
/// </summary>
public sealed class LegacySocketWriteService(
    IEnumerable<ILegacySocketCollection> collections,
    IDocumentProcessingService processing,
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
            LegacySocketEvent.DbUpdate => await SetAsync(
                collection, id!, Purified(message.GetProperty("data")), permissions, cancellationToken),
            LegacySocketEvent.DbUpdateUnset => await UnsetAsync(
                collection, id!, message.GetProperty("data"), permissions, cancellationToken),
            _ => await RemoveAsync(collection, id!, permissions, cancellationToken),
        };
    }

    /// <summary>
    /// Stores each document in turn, with upstream's defaults, and answers the stored documents. A
    /// document that cannot be stored adds nothing to the answer, and neither does one the credential may
    /// not store. A message with no other document is refused, as the v1 POST refuses such a batch.
    /// </summary>
    private async Task<JsonNode> AddAsync(
        ILegacySocketCollection collection,
        JsonElement data,
        LegacySocketPermissions permissions,
        CancellationToken cancellationToken)
    {
        var documents = new List<JsonObject>();
        var refused = false;
        foreach (var document in LegacySocketConditions.Documents(data).Select(Purified))
        {
            ApplyDefaults(collection.Name, document);
            if (await PermitsAsync(collection.Name, () => collection.PermitsAddAsync(document, permissions.WriteScopes, cancellationToken)))
                documents.Add(document);
            else
                refused = true;
        }

        if (refused && documents.Count == 0)
            return Result(NotPermitted);

        var answer = new JsonArray();
        foreach (var document in documents)
        {
            try
            {
                foreach (var stored in await collection.AddAsync(document, cancellationToken))
                    answer.Add(stored.Written ? Echo(stored.Document, document)
                        : permissions.Read ? WithoutCredentials(stored.Document)
                        : Echo(stored.Document, document, ["_id"]));
            }
            catch (JsonException ex)
            {
                logger.LogDebug(ex, "Classic socket dbAdd to {Collection} could not be read", collection.Name);
            }
            // Stryker disable once Block : the block only logs
            catch (Exception ex) when (ex is HistoryClampRefusalException or InputRefusedException)
            {
                // Stryker disable once Statement,String : a log line no behaviour depends on
                logger.LogDebug(ex, "Classic socket dbAdd to {Collection} was refused", collection.Name);
            }
        }

        return answer;
    }

    /// <summary>
    /// A <c>dbUpdate</c>, with each key resolved to the wire name the collection reads it as: of two
    /// keys that differ only in case, the last one's value is the field's.
    /// </summary>
    private Task<JsonNode> SetAsync(
        ILegacySocketCollection collection,
        string id,
        JsonObject data,
        LegacySocketPermissions permissions,
        CancellationToken cancellationToken)
    {
        if (!data.All(field => LegacySocketUpdate.IsPath(field.Key)))
            return Task.FromResult<JsonNode>(Result(UnableToUpdate));

        var named = new HashSet<string>(StringComparer.Ordinal);
        var fields = new JsonObject(data
            .Select(field => (Path: Resolve(collection, field.Key), field.Value))
            .Reverse()
            .Where(field => named.Add(field.Path))
            .Reverse()
            .Select(field => KeyValuePair.Create(field.Path, field.Value?.DeepClone())));
        return UpdateAsync(
            collection, id, fields.Select(field => field.Key).ToList(),
            stored => LegacySocketUpdate.Set(stored, fields), permissions, cancellationToken);
    }

    /// <summary>A <c>dbUpdateUnset</c>, with each path resolved as <see cref="SetAsync"/> resolves a key.</summary>
    private Task<JsonNode> UnsetAsync(
        ILegacySocketCollection collection,
        string id,
        JsonElement data,
        LegacySocketPermissions permissions,
        CancellationToken cancellationToken)
    {
        if (!data.EnumerateObject().All(field => LegacySocketUpdate.IsPath(field.Name)))
            return Task.FromResult<JsonNode>(Result(UnableToUpdate));

        var paths = data.EnumerateObject().Select(field => Resolve(collection, field.Name)).Distinct(StringComparer.Ordinal)
            .Where(name => !LegacySocketUpdate.ServerFields.Contains(name)).ToList();
        return UpdateAsync(
            collection, id, paths, stored => LegacySocketUpdate.Unset(stored, paths), permissions, cancellationToken);
    }

    /// <summary>The path with the top-level field it starts at resolved by the collection.</summary>
    private static string Resolve(ILegacySocketCollection collection, string path)
    {
        var dot = path.IndexOf('.');
        return dot < 0 ? collection.WireName(path) : collection.WireName(path[..dot]) + path[dot..];
    }

    /// <summary>
    /// Changes the fields <paramref name="paths"/> name on the stored document <paramref name="id"/> names,
    /// or deletes it as the user when the change marks it <c>isValid: false</c>, which is how AAPS
    /// deletes. <paramref name="change"/> is checked against the document as v1 serves it; the record
    /// read for the checks then changes in the named fields alone. Answers success when nothing is stored
    /// under the id, as upstream's update by a filter that matches nothing does.
    /// </summary>
    private Task<JsonNode> UpdateAsync(
        ILegacySocketCollection collection,
        string id,
        IReadOnlyList<string> paths,
        Func<JsonObject, bool> change,
        LegacySocketPermissions permissions,
        CancellationToken cancellationToken) => RowsAsRead.WritingOverAsync<JsonNode>(async () =>
    {
        if (await collection.FindAsync(id, cancellationToken) is not { } found)
            return Result("success");

        var stored = WithoutCredentials(found.Body);
        stored.Remove(ComputedTime);
        if (!change(stored))
            return Result(UnableToUpdate);

        var removes = stored["isValid"]?.GetValueKind() == JsonValueKind.False;
        if (!await PermitsAsync(collection.Name, () => Task.FromResult(found.Permits(removes ? null : stored, permissions.WriteScopes))))
            return Result(NotPermitted);

        try
        {
            if (removes)
                await found.RemoveAsync(cancellationToken);
            else
            {
                var (set, unset) = LegacySocketUpdate.NamedBy(stored, paths);
                if (!await found.ChangeAsync(set, unset, cancellationToken))
                    return Result(UnableToUpdate);
            }
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Classic socket update of {Collection} {Id} could not be read", collection.Name, id);
            return Result(UnableToUpdate);
        }
        catch (Exception ex) when (ex is InputRefusedException or ArgumentException and not ArgumentNullException)
        {
            logger.LogDebug(ex, "Classic socket update of {Collection} {Id} was refused by the domain", collection.Name, id);
            return Result(UnableToUpdate);
        }

        return Result("success");
    });

    private async Task<JsonNode> RemoveAsync(
        ILegacySocketCollection collection,
        string id,
        LegacySocketPermissions permissions,
        CancellationToken cancellationToken)
    {
        if (!await PermitsAsync(collection.Name, () => Task.FromResult(collection.Permits(null, permissions.WriteScopes))))
            return Result(NotPermitted);

        if (await collection.FindAsync(id, cancellationToken) is { } found
            && !await PermitsAsync(collection.Name, () => Task.FromResult(found.Permits(null, permissions.WriteScopes))))
            return Result(NotPermitted);

        await collection.RemoveAsync(id, cancellationToken);
        return Result("success");
    }

    /// <summary>
    /// The collection's <paramref name="check"/> (<see cref="ILegacySocketCollection.Permits"/>). A document
    /// it cannot read is let through, since the write reads it the same way and stores nothing.
    /// </summary>
    private async Task<bool> PermitsAsync(string collection, Func<Task<bool>> check)
    {
        try
        {
            if (await check())
                return true;
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Classic socket write to {Collection} could not be read", collection);
            return true;
        }

        logger.LogDebug("Classic socket write to {Collection} refused beyond its write scope", collection);
        return false;
    }

    /// <summary>
    /// Upstream's <c>prepareDbAddDocument</c>: a treatment's event type, and every document's time, which a profile
    /// gets from its collection, marked as the server's (<see cref="Profile.FillCreatedAt"/>).
    /// </summary>
    private void ApplyDefaults(string collection, JsonObject document)
    {
        if (collection == LegacySocketConditions.Treatments && !document.ContainsKey("eventType"))
            document["eventType"] = "<none>";
        // The time of the add would hide a date the write refuses.
        if (collection != LegacySocketConditions.Profile && !document.ContainsKey("created_at")
            && (document["date"] is not { } date || RepresentableInstant.OutOfRange(JsonSerializer.SerializeToElement(date)) is null))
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
        if (!echo.ContainsKey("created_at") && stored.TryGetPropertyValue("created_at", out var filled))
            echo["created_at"] = filled?.DeepClone();
        return echo;
    }

    /// <summary><paramref name="document"/> without its <see cref="UploadedCredentials"/>, which no answer holds and no update starts from.</summary>
    private static JsonObject WithoutCredentials(JsonObject document)
    {
        foreach (var name in UploadedCredentials.Names)
            document.Remove(name);
        return document;
    }

    /// <summary>
    /// The document with its text sanitized, as upstream does before it reads or stores any of it: what is
    /// acked is then what is stored.
    /// </summary>
    private JsonObject Purified(JsonElement element)
    {
        var document = JsonObject.Create(element)
            ?? throw new JsonException("A classic socket document was not an object.");
        processing.PurifyDocument(document);
        return document;
    }

    private static JsonObject Result(string result) => new() { ["result"] = result };
}
