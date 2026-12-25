using System.Text.Json.Nodes;

namespace Nocturne.API.Services.Alerts.Conditions;

/// <summary>The <c>alert_state</c> leaves of a condition tree that keep the rule quiet while they are true.</summary>
internal static class AlertStateLeaves
{
    /// <summary>
    /// The payloads of the leaves of a rule body that the rule waits on: those under an odd number of <c>not</c>s.
    /// </summary>
    public static IEnumerable<JsonObject> WaitedOn(string? type, JsonNode? payload) => Quieting(type, payload, quiets: false);

    /// <inheritdoc cref="WaitedOn(string?, JsonNode?)"/>
    public static IEnumerable<JsonObject> WaitedOn(JsonNode? node) => Quieting(node, quiets: false);

    /// <summary>
    /// The payloads of the leaves of an auto-resolve tree or a snooze condition that help it to be true, which
    /// closes or holds back the alert: those under an even number of <c>not</c>s.
    /// </summary>
    public static IEnumerable<JsonObject> ClosedBy(JsonNode? node) => Quieting(node, quiets: true);

    public static string? AlertOf(JsonObject payload) => TextOf(payload["alert_id"])?.ToLowerInvariant();

    public static string? StateOf(JsonObject payload) => TextOf(payload["state"]);

    private static IEnumerable<JsonObject> Quieting(JsonNode? node, bool quiets) =>
        node is JsonObject obj && TextOf(obj["type"]) is { } type ? Quieting(type, obj[type], quiets) : [];

    private static IEnumerable<JsonObject> Quieting(string? type, JsonNode? payload, bool quiets) =>
        payload is not JsonObject obj
            ? []
            : type switch
            {
                "composite" => obj["conditions"] is JsonArray children ? children.SelectMany(c => Quieting(c, quiets)) : [],
                "not" => Quieting(obj["child"], !quiets),
                "sustained" => Quieting(obj["child"], quiets),
                "alert_state" when quiets => [obj],
                _ => [],
            };

    private static string? TextOf(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
