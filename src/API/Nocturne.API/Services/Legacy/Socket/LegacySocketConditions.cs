using System.Globalization;
using System.Text.Json;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Services.Legacy.Socket;

/// <summary>The write events a classic Nightscout socket sends.</summary>
public enum LegacySocketEvent
{
    DbAdd,
    DbUpdate,
    DbUpdateUnset,
    DbRemove,
}

/// <summary>
/// What a classic socket's credential may do, as its <c>authorize</c> ack reports it: Nightscout's
/// <c>api:*:read</c>, <c>api:*:create,update,delete</c> and <c>api:treatments:create,update,delete</c>.
/// </summary>
public sealed record LegacySocketPermissions(bool Read, bool Write, bool WriteTreatment)
{
    /// <summary>
    /// The scopes a collection checks a write against beyond <see cref="Write"/>
    /// (<see cref="ILegacySocketCollection.Permits"/>, <see cref="ILegacySocketDocument.Permits"/>): the
    /// granted scopes, or none for an unauthenticated caller. Read only after
    /// <see cref="LegacySocketConditions.Refusal"/> has passed.
    /// </summary>
    public IReadOnlySet<string> WriteScopes { get; init; } = new HashSet<string>();

    /// <summary>
    /// An unauthenticated caller writes nothing whatever scopes it was published, as
    /// <see cref="Attributes.RequireScopeAttribute"/> refuses it every write requirement.
    /// </summary>
    public static LegacySocketPermissions Of(IReadOnlySet<string> grantedScopes, bool authenticated) => new(
        ScopeTranslator.GrantsReadEverything(grantedScopes),
        authenticated && ScopeTranslator.GrantsWriteEverything(grantedScopes),
        authenticated && ScopeTranslator.GrantsWriteTreatments(grantedScopes))
    {
        WriteScopes = authenticated ? grantedScopes : new HashSet<string>(),
    };
}

/// <summary>
/// Nightscout v15.0.9's <c>checkConditions</c> (<c>lib/server/websocket.js</c>): the checks a classic
/// socket's write passes before anything is read or stored, in its order, with its result strings.
/// </summary>
public static class LegacySocketConditions
{
    public const string Treatments = "treatments";

    public const string Profile = "profile";

    /// <summary>The collections a classic socket may write, as upstream's <c>supportedCollections</c> names them.</summary>
    public static readonly IReadOnlySet<string> Collections = new HashSet<string>(StringComparer.Ordinal)
    {
        Treatments, "entries", "devicestatus", Profile, "food", "activity",
    };

    private static readonly IReadOnlyDictionary<string, string[]> DedupFields = new Dictionary<string, string[]>
    {
        [Treatments] = ["NSCLIENT_ID", "created_at", "eventType", "insulin", "carbs", "percent", "absolute", "duration"],
        ["devicestatus"] = ["NSCLIENT_ID", "created_at"],
        ["profile"] = ["NSCLIENT_ID", "startDate"],
    };

    /// <summary>
    /// The result a write is refused with, or null when it passes. <paramref name="authorized"/> says
    /// whether the socket has authorized at all: upstream holds no authorization for one that has not.
    /// </summary>
    public static string? Refusal(
        LegacySocketEvent socketEvent, JsonElement message, bool authorized, LegacySocketPermissions permissions)
    {
        if (message.ValueKind != JsonValueKind.Object)
            return "Invalid request";

        if (!message.TryGetProperty("collection", out var collection)
            || collection.ValueKind != JsonValueKind.String
            || !Collections.Contains(collection.GetString()!))
            return "Wrong collection";

        if (!authorized)
            return "Not authorized";

        var name = collection.GetString()!;
        if (!(name == Treatments ? permissions.WriteTreatment : permissions.Write))
            return "Not permitted";

        var hasData = message.TryGetProperty("data", out var data);
        switch (socketEvent)
        {
            case LegacySocketEvent.DbAdd when !hasData || !Documents(data).All(document =>
                document.ValueKind == JsonValueKind.Object && HasSafeDedupFields(name, document)):
                return "Invalid data";
            case LegacySocketEvent.DbUpdate or LegacySocketEvent.DbUpdateUnset when !HasSafeIdentifier(message):
                return "Missing or invalid _id";
            case LegacySocketEvent.DbUpdate or LegacySocketEvent.DbUpdateUnset when !hasData || data.ValueKind != JsonValueKind.Object:
                return "Invalid data";
            case LegacySocketEvent.DbRemove when !HasSafeIdentifier(message):
                return "Missing or invalid _id";
            default:
                return null;
        }
    }

    /// <summary>The documents of a <c>dbAdd</c>: each element of an array, or the one value.</summary>
    public static IEnumerable<JsonElement> Documents(JsonElement data) =>
        data.ValueKind == JsonValueKind.Array ? data.EnumerateArray() : [data];

    /// <summary>The <c>_id</c> a message names, as text, when it is one upstream accepts.</summary>
    public static string? IdOf(JsonElement message) =>
        message.TryGetProperty("_id", out var id) ? IdText(id) : null;

    private static bool HasSafeIdentifier(JsonElement message) => IdOf(message) is not null;

    private static string? IdText(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.String => id.GetString(),
        JsonValueKind.Number => id.GetRawText(),
        _ => null,
    };

    /// <summary>
    /// Whether each field the collection's dedup queries by is absent, null or a scalar, so a client
    /// cannot send a query operator in its place, and a treatment's <c>created_at</c> is a date.
    /// </summary>
    private static bool HasSafeDedupFields(string collection, JsonElement document)
    {
        if (document.TryGetProperty("_id", out var id)
            && id.ValueKind != JsonValueKind.Null
            && IdText(id) is null)
            return false;

        var scalars = DedupFields.GetValueOrDefault(collection, []).All(field =>
            !document.TryGetProperty(field, out var value)
            || value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array));

        return scalars && (collection != Treatments
            || !document.TryGetProperty("created_at", out var createdAt)
            || IsJavaScriptDate(createdAt));
    }

    /// <summary>Whether <c>new Date(value)</c> is a valid date for a scalar JSON value, as upstream tests it.</summary>
    private static bool IsJavaScriptDate(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => DateTimeOffset.TryParse(
            value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _),
        JsonValueKind.Number => value.TryGetDouble(out var mills) && Math.Abs(mills) <= MaxJavaScriptMills,
        _ => true,
    };

    private const double MaxJavaScriptMills = 8.64e15;
}
