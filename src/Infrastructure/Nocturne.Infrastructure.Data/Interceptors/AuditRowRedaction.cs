using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Interceptors;

/// <summary>
/// Applies <see cref="AuditRedactedAttribute"/> to the changes of a stored mutation audit row, which may
/// have been recorded before the property was marked.
/// </summary>
internal static class AuditRowRedaction
{
    private const string Redacted = "[redacted]";

    private static readonly Lazy<Dictionary<string, HashSet<string>>> RedactedByEntityName = new(() =>
        typeof(AuditRowRedaction).Assembly
            .GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IAuditable).IsAssignableFrom(t))
            .Select(t => (
                Name: MutationAuditInterceptor.EntityName(t),
                Properties: t.GetProperties()
                    .Select(p => p.Name)
                    .Where(p => MutationAuditInterceptor.IsAuditRedacted(t, p))
                    .ToHashSet(StringComparer.Ordinal)))
            .Where(t => t.Properties.Count > 0)
            .ToDictionary(t => t.Name, t => t.Properties, StringComparer.Ordinal));

    /// <summary>
    /// <paramref name="changesJson"/> with the marked properties of <paramref name="entityName"/> redacted:
    /// both sides of an update's <c>old</c> and <c>new</c>, and the whole value of a snapshot. Changes that
    /// cannot be read are withheld.
    /// </summary>
    public static string? Apply(string entityName, string? changesJson)
    {
        if (string.IsNullOrEmpty(changesJson) || !RedactedByEntityName.Value.TryGetValue(entityName, out var redacted))
            return changesJson;

        try
        {
            if (JsonNode.Parse(changesJson) is not JsonObject changes)
                return changesJson;

            var held = redacted.Where(changes.ContainsKey).ToList();
            if (held.Count == 0)
                return changesJson;

            foreach (var property in held)
                changes[property] = changes[property] is JsonObject { Count: 2 } diff && diff.ContainsKey("old") && diff.ContainsKey("new")
                    ? new JsonObject { ["old"] = Redacted, ["new"] = Redacted }
                    : Redacted;

            return changes.ToJsonString();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }
}
