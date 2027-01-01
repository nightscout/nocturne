using System.Text.Json;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>A document the upstream holds, as a v1 read serves it.</summary>
public sealed class UpstreamCopy
{
    private readonly JsonElement _document;

    private UpstreamCopy(JsonElement document, string id)
    {
        _document = document;
        Id = id;
    }

    /// <summary>This copy, marked as one stored under a string <c>_id</c>.</summary>
    public UpstreamCopy AsStringId() => new(_document, Id) { IsStringId = true };

    /// <summary>The <c>_id</c> the read serves it by, the same for an ObjectId and for a string of its hex.</summary>
    public string Id { get; }

    /// <summary>
    /// Whether the document is known to be stored under a string <c>_id</c>, which up to 15.0.6 no endpoint
    /// that casts an <c>_id</c> to an ObjectId finds.
    /// </summary>
    public bool IsStringId { get; init; }

    internal JsonElement Json => _document;

    public string? Identifier => Text("identifier");

    public string? CreatedAt => Text("created_at");

    public string? Type => Text("type");

    /// <summary>The time an entry is upserted by, with its <see cref="Type"/>.</summary>
    public string? SysTime => Text("sysTime");

    public long? Date => Number("date") is { } date ? (long)date : null;

    public int? UtcOffset => Number("utcOffset") is { } offset ? (int)offset : null;

    /// <summary>The document as the connector's pull reads it.</summary>
    public T Read<T>()
    {
        var read = _document.Deserialize<T>(UpstreamIdentityJson.ReadOptions)!;
        if (read is Treatment treatment)
            treatment.UnreadDoses = UnreadDoseFields.Of(_document, treatment);
        return read;
    }

    /// <returns>The documents of a read's <paramref name="body"/>, or null when it is not an array of documents with a string <c>_id</c>.</returns>
    public static IReadOnlyList<UpstreamCopy>? Parse(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            var copies = new List<UpstreamCopy>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object
                    || !element.TryGetProperty("_id", out var id) || id.ValueKind != JsonValueKind.String)
                    return null;

                copies.Add(new UpstreamCopy(element.Clone(), id.GetString()!));
            }

            return copies;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string? Text(string name) =>
        _document.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private double? Number(string name) =>
        _document.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
}
