using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Extensions;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// The rule trees for an app that evaluates them itself and may not know the <c>alert_state</c> word
/// <c>delivered</c>: an engine from before it skips the whole rule, so the app gets <c>firing</c> instead, on
/// which the rule waits as it did before the word existed.
/// </summary>
/// <remarks>
/// Prelude is told apart by the software id its OAuth client registered. It says that it knows the word with
/// <see cref="Header"/> on each request.
/// </remarks>
internal static class AlertStateWords
{
    public const string Header = "Nocturne-Alert-States";

    private const string Delivered = "delivered";
    private const string Firing = "firing";
    private const string AlertState = "alert_state";

    /// <summary>Whether the caller of <paramref name="http"/> gets <c>firing</c> for <c>delivered</c>.</summary>
    public static async Task<bool> NeedOlderAsync(HttpContext? http, CancellationToken ct)
    {
        if (http?.GetAuthContext()?.ClientId is not { } clientId
            || http.Request.Headers.GetCommaSeparatedValues(Header).Contains(Delivered, StringComparer.OrdinalIgnoreCase))
            return false;
        var client = await http.RequestServices.GetRequiredService<IOAuthClientRepository>().FindByClientIdAsync(clientId, ct);
        return client?.SoftwareId == KnownOAuthClients.PreludeSoftwareId;
    }

    /// <summary>A rule body of <paramref name="type"/> in the older words.</summary>
    public static string OlderBody(AlertConditionType type, string body) =>
        Older(body, node => Rewrite(node) | (type == AlertConditionType.AlertState && RewriteState(node)));

    /// <summary>A document that holds full condition nodes, such as an auto-resolve tree, in the older words.</summary>
    public static string? OlderNodes(string? document) => document is null ? null : Older(document, Rewrite);

    /// <summary>
    /// The trees an app that reads the older words sent for a rule, with <c>delivered</c> put back. A tree sent as it
    /// was read is the stored one. In an edited tree, a leaf that keeps the rule quiet while it is true
    /// (<see cref="AlertStateLeaves"/>) asks for <c>delivered</c> again when the stored tree did so of that alert.
    /// </summary>
    /// <remarks>
    /// The auto-resolve tree also counts the alerts the restored body waits on: closing while one of those is only
    /// <c>firing</c> would close the alert as it opens.
    /// </remarks>
    public static (string Body, string? AutoResolve, string? ClientConfiguration) Restore(
        AlertRuleSnapshot stored, AlertConditionType type, string body, string? autoResolve, string? clientConfiguration)
    {
        IEnumerable<JsonObject> WaitedOn(AlertConditionType kind, JsonNode? tree) =>
            AlertStateLeaves.WaitedOn(AlertConditionTypeNames.ToWireString(kind), tree);

        var restored = stored.ConditionType == type
                       && ConditionTreeEquality.Same(OlderBody(type, stored.ConditionParams), body)
            ? stored.ConditionParams
            : PutBack(
                body, tree => WaitedOn(type, tree),
                DeliveredAlerts(stored.ConditionParams, tree => WaitedOn(stored.ConditionType, tree)))!;
        return (
            restored,
            RestoreNodes(
                stored.AutoResolveParams, autoResolve, AlertStateLeaves.ClosedBy,
                DeliveredAlerts(restored, tree => WaitedOn(type, tree))),
            RestoreNodes(stored.ClientConfiguration, clientConfiguration, SnoozeLeaves, []));
    }

    private static string? RestoreNodes(
        string? stored, string? sent, Func<JsonNode?, IEnumerable<JsonObject>> leaves, HashSet<string?> alsoDelivered) =>
        ConditionTreeEquality.Same(OlderNodes(stored), sent)
            ? stored
            : PutBack(sent, leaves, [.. DeliveredAlerts(stored, leaves), .. alsoDelivered]);

    private static IEnumerable<JsonObject> SnoozeLeaves(JsonNode? configuration) =>
        configuration is JsonObject root && root["snooze"] is JsonObject snooze && snooze["conditions"] is JsonArray conditions
            ? conditions.SelectMany(AlertStateLeaves.ClosedBy)
            : [];

    private static HashSet<string?> DeliveredAlerts(string? json, Func<JsonNode?, IEnumerable<JsonObject>> leaves)
    {
        if (json?.Contains(Delivered, StringComparison.Ordinal) != true)
            return [];
        try
        {
            return [.. leaves(JsonNode.Parse(json))
                .Where(p => AlertStateLeaves.StateOf(p) == Delivered)
                .Select(AlertStateLeaves.AlertOf)];
        }
        catch (Exception ex) when (Unreadable(ex))
        {
            return [];
        }
    }

    private static string? PutBack(string? sent, Func<JsonNode?, IEnumerable<JsonObject>> leavesOf, HashSet<string?> alerts)
    {
        if (sent is null || alerts.Count == 0)
            return sent;
        try
        {
            var tree = JsonNode.Parse(sent);
            var leaves = leavesOf(tree)
                .Where(p => AlertStateLeaves.StateOf(p) == Firing && alerts.Contains(AlertStateLeaves.AlertOf(p)))
                .ToList();
            foreach (var leaf in leaves)
                leaf["state"] = Delivered;
            return leaves.Count == 0 ? sent : tree!.ToJsonString();
        }
        catch (Exception ex) when (Unreadable(ex))
        {
            return sent;
        }
    }

    /// <summary>Not JSON, or a name given twice in one object, which the node model refuses when it is read.</summary>
    private static bool Unreadable(Exception ex) => ex is JsonException or ArgumentException;

    private static string Older(string json, Func<JsonNode?, bool> rewrite)
    {
        if (!json.Contains(Delivered, StringComparison.Ordinal))
            return json;
        try
        {
            var root = JsonNode.Parse(json);
            return rewrite(root) ? root!.ToJsonString() : json;
        }
        catch (Exception ex) when (Unreadable(ex))
        {
            return json;
        }
    }

    private static bool Rewrite(JsonNode? node)
    {
        var changed = false;
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, child) in obj.ToList())
                {
                    if (name == AlertState)
                        changed |= RewriteState(child);
                    changed |= Rewrite(child);
                }
                break;
            case JsonArray items:
                foreach (var item in items)
                    changed |= Rewrite(item);
                break;
        }
        return changed;
    }

    private static bool RewriteState(JsonNode? payload)
    {
        if (payload is not JsonObject obj || obj["state"] is not JsonValue state
            || !state.TryGetValue<string>(out var word) || word != Delivered)
            return false;
        obj["state"] = Firing;
        return true;
    }
}
