using System.Reflection;
using System.Text.Json.Nodes;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Services;

/// <summary>
/// The credentials in the changes of an audit row written before the audit log recorded a
/// <see cref="HoldsUploadedFieldsAttribute"/> column without them. The column's value is there as a text of JSON: the one
/// before and the one after of an update, or the one of a snapshot.
/// </summary>
internal static class AuditedCredentials
{
    private static readonly string[] Columns =
    [
        .. typeof(HoldsUploadedFieldsAttribute).Assembly.GetTypes()
            .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(property => property.IsDefined(typeof(HoldsUploadedFieldsAttribute)))
            .Select(property => property.Name)
            .Distinct(StringComparer.Ordinal),
    ];

    /// <summary><paramref name="changes"/> without them, or null when it holds none. Those that are texts are added to <paramref name="found"/>.</summary>
    public static string? Take(string changes, ISet<string>? found)
    {
        if (JsonNode.Parse(changes) is not JsonObject row)
            return null;

        var taken = false;
        foreach (var column in Columns)
        {
            taken |= TakeFrom(row, column);
            if (row[column] is JsonObject update)
                taken |= TakeFrom(update, "old") | TakeFrom(update, "new");
        }

        return taken ? row.ToJsonString() : null;

        bool TakeFrom(JsonObject holder, string key)
        {
            if (holder[key] is not JsonValue value || !value.TryGetValue<string>(out var json)
                || HoldsUploadedFieldsAttribute.Take(json, HoldsUploadedFieldsAttribute.Paths, found) is not { } without)
                return false;
            holder[key] = without;
            return true;
        }
    }
}
