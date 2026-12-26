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
    /// <summary>
    /// The objects of such a column that hold the fields of the document itself: of a treatment
    /// (<see cref="UploadedRest"/>), of an activity's span, of a profile, and of a device status, whose are the column.
    /// </summary>
    public static readonly IReadOnlyList<IReadOnlyList<string>> Paths =
        [[UploadedRest.Key, UploadedRest.FieldsKey], ["additionalProperties"], ["extensionData"], []];

    /// <summary><paramref name="json"/>, a value of the column, without the credentials.</summary>
    internal static string? WithoutCredentials(string? json)
    {
        if (json is null || !UploadedCredentials.Names.Any(name => json.Contains($"\"{name}\"", StringComparison.Ordinal)))
            return json;

        JsonNode? document;
        try
        {
            document = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return json;
        }

        var removed = false;
        foreach (var path in Paths)
        {
            var fields = path.Aggregate(document, (node, key) => (node as JsonObject)?[key]) as JsonObject;
            foreach (var name in UploadedCredentials.Names)
                removed |= fields?.Remove(name) == true;
        }

        return removed ? document!.ToJsonString() : json;
    }
}
