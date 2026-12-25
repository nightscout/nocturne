using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nocturne.Core.Models.Connectors;

/// <summary>The names of the data types a connector's token has no right to read.</summary>
public static class ConnectorTypesNotPermitted
{
    /// <summary>The key a connector keeps the list under in its vendor state, for the connection list to read.</summary>
    public const string VendorStateKey = "typesNotPermitted";

    /// <summary>The list stored under <see cref="VendorStateKey"/>, or an empty one when none can be read.</summary>
    public static List<string> FromStored(JsonNode? stored)
    {
        try { return stored?.Deserialize<List<string>>() ?? []; }
        catch (JsonException) { return []; }
    }
}
