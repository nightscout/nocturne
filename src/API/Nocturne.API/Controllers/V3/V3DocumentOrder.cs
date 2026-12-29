using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Core.Models;

namespace Nocturne.API.Controllers.V3;

/// <summary>Orders documents by a field of their wire form that a V3 request names.</summary>
internal static class V3DocumentOrder
{
    private static readonly HashSet<string> TextTimeFields = ["created_at", "startDate"];

    /// <summary>
    /// The value a document is ordered by under <paramref name="field"/>. Kinds are ordered as MongoDB orders them: a
    /// missing field, numbers, text, anything else, booleans. <c>created_at</c> and <c>startDate</c> are read as the
    /// instant they name.
    /// </summary>
    public static Key KeyOf(JsonObject document, string? field) => Read(document, field) switch
    {
        null => default,
        var value => value.GetValueKind() switch
        {
            JsonValueKind.Number => new(1, value.AsValue().TryGetValue(out double number) ? number : value.Deserialize<double>()),
            JsonValueKind.String when TextTimeFields.Contains(field!) && UploaderTimestamp.TryParse(value.GetValue<string>(), out var time) =>
                new(1, time.ToUnixTimeMilliseconds()),
            JsonValueKind.String => new(2, Text: value.GetValue<string>()),
            JsonValueKind.False => new(4, 0),
            JsonValueKind.True => new(4, 1),
            _ => new(3),
        },
    };

    private static JsonNode? Read(JsonNode? node, string? path)
    {
        foreach (var name in path?.Split('.') ?? [])
            node = (node as JsonObject)?[name];
        return path is null ? null : node;
    }

    internal readonly record struct Key(int Kind, double Number = 0, string? Text = null) : IComparable<Key>
    {
        public int CompareTo(Key other) =>
            Kind != other.Kind ? Kind.CompareTo(other.Kind)
            : Number != other.Number ? Number.CompareTo(other.Number)
            : string.CompareOrdinal(Text, other.Text);
    }
}
