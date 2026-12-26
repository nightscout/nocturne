using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Core.Models;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// Marks a JSON column that keeps the unknown fields of an uploaded document. A record stored before
/// <see cref="UploadedCredentials"/> were removed from uploads can hold them there, so the audit log records the
/// column without them.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class HoldsUploadedFieldsAttribute : Attribute
{
    /// <summary>As deep as an upload may be nested.</summary>
    private const int MaxDepth = 1024;

    private static readonly JsonSerializerOptions Output = new(JsonSerializerOptions.Default) { MaxDepth = MaxDepth };

    /// <summary>
    /// The objects of such a column that hold the fields of the document itself: of a treatment
    /// (<see cref="UploadedRest"/>), of an activity's span, of a profile, and of a device status, whose are the column.
    /// </summary>
    public static readonly IReadOnlyList<IReadOnlyList<string>> Paths =
        [[UploadedRest.Key, UploadedRest.FieldsKey], ["additionalProperties"], ["extensionData"], []];

    /// <summary><paramref name="json"/>, a value of the column, without the credentials.</summary>
    internal static string? WithoutCredentials(string? json)
    {
        return json is null ? null : Take(json, Paths, found: null) ?? json;
    }

    /// <summary>
    /// <paramref name="json"/> without the credentials of the objects at <paramref name="paths"/>, or null when it holds
    /// none. Those that are texts are added to <paramref name="found"/>.
    /// </summary>
    internal static string? Take(string json, IReadOnlyList<IReadOnlyList<string>> paths, ISet<string>? found)
    {
        if (!UploadedCredentials.Names.Any(name => json.Contains($"\"{name}\"", StringComparison.Ordinal)))
            return null;

        JsonNode? document;
        try
        {
            document = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = MaxDepth });
        }
        catch (JsonException)
        {
            return null;
        }

        var removed = false;
        foreach (var path in paths)
        {
            var fields = path.Aggregate(document, (node, key) => (node as JsonObject)?[key]) as JsonObject;
            foreach (var name in UploadedCredentials.Names.Where(name => fields?.ContainsKey(name) == true))
            {
                if (fields![name] is JsonValue value && value.TryGetValue<string>(out var text))
                    found?.Add(text);
                removed |= fields.Remove(name);
            }
        }

        return removed ? document!.ToJsonString(Output) : null;
    }
}
