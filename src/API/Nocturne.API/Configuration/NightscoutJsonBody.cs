using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Serializers;

namespace Nocturne.API.Configuration;

/// <summary>
/// Reads a legacy request body held as a <see cref="JsonElement"/> with the options
/// <see cref="NightscoutJsonInputFormatter"/> binds typed bodies with, so a POST and a PUT accept
/// the same document. A malformed document throws <see cref="JsonException"/>.
/// </summary>
/// <remarks>
/// Static because it holds no state beyond the options, which the formatter must share.
/// </remarks>
public static class NightscoutJsonBody
{
    internal static JsonOptions Shared { get; } = Create();

    internal static JsonSerializerOptions Options => Shared.JsonSerializerOptions;

    internal static JsonOptions Create()
    {
        var options = new JsonOptions();
        options.JsonSerializerOptions.TypeInfoResolver =
            (options.JsonSerializerOptions.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver())
            .WithAddedModifier(IgnoredBasePropertyModifier.RemoveIgnoredBaseProperties)
            .WithAddedModifier(FoodAmounts.OmitUnstated);
        return options;
    }

    public static T? ReadObject<T>(JsonElement body) => body.Deserialize<T>(Options);

    /// <summary>
    /// True for <c>[]</c>, which Nightscout answers 200 with an empty list. An array of nulls also reads as no
    /// documents, and is a malformed upload.
    /// </summary>
    public static bool IsEmptyUpload(JsonElement body) =>
        body.ValueKind == JsonValueKind.Array && body.GetArrayLength() == 0;

    /// <summary>
    /// <see cref="ReadObject{T}(JsonElement)"/> keyed on the document's <c>identifier</c> when it has a non-blank
    /// string one, as Nightscout identifies a document by <c>identifier</c> before <c>_id</c>.
    /// </summary>
    /// <param name="body">The document.</param>
    /// <param name="identify">Sets the identifier as the record's id.</param>
    public static T? ReadObject<T>(JsonElement body, Action<T, string> identify) =>
        Identified(body, ReadObject<T>(body), identify);

    /// <summary><paramref name="record"/>, read from <paramref name="body"/>, keyed on the <c>identifier</c> the body has.</summary>
    internal static T? Identified<T>(JsonElement body, T? record, Action<T, string> identify)
    {
        if (record is not null && IdentifierOf(body) is { } identifier)
            identify(record, identifier);

        return record;
    }

    /// <summary>The document's <c>identifier</c>, or null when it has no non-blank string one.</summary>
    internal static string? IdentifierOf(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object
        && body.TryGetProperty("identifier", out var identifier)
        && identifier.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(identifier.GetString())
            ? identifier.GetString()
            : null;

    private static readonly JsonSerializerOptions ResponseOptions = NightscoutJsonOptions.Create();

    /// <summary><paramref name="value"/> as a v1 response serves it (<see cref="NightscoutJsonFilter"/>).</summary>
    public static JsonObject ToServed<T>(T value) => ToObject(value, ResponseOptions);

    /// <summary>
    /// <paramref name="value"/> as a body that <see cref="ReadObject{T}(JsonElement)"/> reads back to the same record,
    /// with the fields a v1 response leaves out. Its keys match by case, as a stored document's field
    /// names do in Nightscout and a record's extension data does, so a key that differs from a stored
    /// one only in case is another field.
    /// </summary>
    public static JsonObject ToBody<T>(T value) => ToObject(value, Options);

    /// <summary>
    /// Parsed rather than serialized to a node, which would take the options' case-insensitive key
    /// matching (<see cref="ToBody{T}"/>).
    /// </summary>
    private static JsonObject ToObject<T>(T value, JsonSerializerOptions options) =>
        JsonNode.Parse(JsonSerializer.SerializeToUtf8Bytes(value, options)) as JsonObject
            ?? throw new JsonException($"A {typeof(T).Name} did not serialize to an object.");

    /// <summary>The documents in an object or an array body, or null for any other body. Null elements are skipped.</summary>
    public static List<T>? ReadObjects<T>(JsonElement body) where T : class =>
        ReadObjects(body, element => element.Deserialize<T>(Options));

    /// <summary><see cref="ReadObjects{T}(JsonElement)"/> with each document read by <paramref name="read"/>.</summary>
    public static List<T>? ReadObjects<T>(JsonElement body, Func<JsonElement, T?> read) where T : class => body.ValueKind switch
    {
        JsonValueKind.Array => body.EnumerateArray().Select(read).OfType<T>().ToList(),
        JsonValueKind.Object => read(body) is { } single ? [single] : [],
        _ => null,
    };
}
