using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Core.Contracts.Auth;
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
    /// <paramref name="stored"/> when <paramref name="sent"/> is it in the older words, so that an app that saves a
    /// rule as it read it does not take <c>delivered</c> out of it.
    /// </summary>
    public static string? Restore(string? stored, string? olderStored, string? sent) =>
        Conditions.ConditionTreeEquality.Same(olderStored, sent) ? stored : sent;

    private static string Older(string json, Func<JsonNode?, bool> rewrite)
    {
        if (!json.Contains(Delivered, StringComparison.Ordinal))
            return json;
        try
        {
            var root = JsonNode.Parse(json);
            return rewrite(root) ? root!.ToJsonString() : json;
        }
        catch (JsonException)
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
