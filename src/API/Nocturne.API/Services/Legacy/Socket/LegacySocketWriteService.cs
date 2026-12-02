using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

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
                collection, message.GetProperty("data"), permissions.Read, cancellationToken),
            LegacySocketEvent.DbUpdate => await UpdateAsync(
                collection, id!, stored => LegacySocketUpdate.Set(stored, Object(message.GetProperty("data"))),
                cancellationToken),
            LegacySocketEvent.DbUpdateUnset => await UpdateAsync(
                collection, id!, stored => Unset(stored, message.GetProperty("data")), cancellationToken),
            _ => await RemoveAsync(collection, id!, cancellationToken),
        };
    }

    /// <summary>
    /// Stores each document in turn, with upstream's defaults, and answers the stored documents. A
    /// document that cannot be stored adds nothing to the answer.
    /// </summary>
    private async Task<JsonNode> AddAsync(
        ILegacySocketCollection collection, JsonElement data, bool read, CancellationToken cancellationToken)
    {
        var answer = new JsonArray();
        foreach (var element in LegacySocketConditions.Documents(data))
        {
            var document = Object(element);
            ApplyDefaults(collection.Name, document);
            try
            {
                foreach (var stored in await collection.AddAsync(document, cancellationToken))
                    answer.Add(stored.Written ? Echo(stored.Document, document)
                        : read ? stored.Document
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
    /// Changes the stored document <paramref name="id"/> names and saves it whole, or deletes it as the
    /// user when the change marks it <c>isValid: false</c>, which is how AAPS deletes. Answers success
    /// when nothing is stored under the id, as upstream's update by a filter that matches nothing does.
    /// </summary>
    private async Task<JsonNode> UpdateAsync(
        ILegacySocketCollection collection, string id, Func<JsonObject, bool> change, CancellationToken cancellationToken)
    {
        if (await collection.FindAsync(id, cancellationToken) is not { } stored)
            return Result("success");

        stored.Remove(ComputedTime);
        if (!change(stored))
            return Result(UnableToUpdate);

        try
        {
            if (stored["isValid"]?.GetValueKind() == JsonValueKind.False)
                await collection.RemoveAsync(id, cancellationToken);
            else if (!await collection.ReplaceAsync(id, stored, cancellationToken))
                return Result(UnableToUpdate);
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Classic socket update of {Collection} {Id} could not be read", collection.Name, id);
            return Result(UnableToUpdate);
        }

        return Result("success");
    }

    private static async Task<JsonNode> RemoveAsync(
        ILegacySocketCollection collection, string id, CancellationToken cancellationToken)
    {
        await collection.RemoveAsync(id, cancellationToken);
        return Result("success");
    }

    private static bool Unset(JsonObject stored, JsonElement fields)
    {
        LegacySocketUpdate.Unset(stored, fields.EnumerateObject().Select(field => field.Name));
        return true;
    }

    /// <summary>Upstream's <c>prepareDbAddDocument</c>: a treatment's event type, and every document's time.</summary>
    private void ApplyDefaults(string collection, JsonObject document)
    {
        if (collection == LegacySocketConditions.Treatments && !document.ContainsKey("eventType"))
            document["eventType"] = "<none>";
        if (!document.ContainsKey("created_at"))
            document["created_at"] = timeProvider.GetUtcNow().UtcDateTime
                .ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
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
