using System.Text.Json;

namespace Nocturne.Widget.Contracts.Live;

/// <summary>An alarm the server raised or cleared.</summary>
/// <param name="Title">The title the server sent, or null.</param>
/// <param name="Message">The message the server sent, or null.</param>
/// <param name="Urgent">Whether it needs attention at once.</param>
/// <param name="Cleared">Whether it ends the alarm instead of raising it.</param>
public sealed record LiveAlarm(string? Title, string? Message, bool Urgent, bool Cleared)
{
    internal static LiveAlarm From(JsonElement payload, AlarmEventKind kind)
    {
        var level = HubJson.Find(payload, "level") is { ValueKind: JsonValueKind.Number } number
            && number.TryGetInt32(out var parsed)
                ? parsed
                : 0;
        return new LiveAlarm(
            HubJson.Text(payload, "title"), HubJson.Text(payload, "message"), kind.IsUrgent(level), kind.Cleared);
    }
}

/// <summary>Reads hub payloads without regard to the casing of their property names.</summary>
internal static class HubJson
{
    public static bool Succeeded(JsonElement answer) =>
        Find(answer, "success") is { ValueKind: JsonValueKind.True };

    public static string? Text(JsonElement payload, string name) =>
        Find(payload, name) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    public static JsonElement? Find(JsonElement payload, string name)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var property in payload.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        }

        return null;
    }
}
