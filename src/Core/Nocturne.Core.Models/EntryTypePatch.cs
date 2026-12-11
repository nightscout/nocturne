using System.Text.Json;

namespace Nocturne.Core.Models;

/// <summary>
/// The rule both partial updates of an entry share: a patch whose <c>type</c> is neither a string nor
/// null names no type, so the stored one stays. A null <c>type</c> still clears it to the default.
/// </summary>
public static class EntryTypePatch
{
    public static bool KeepsStoredType(JsonElement patch) =>
        patch.ValueKind == JsonValueKind.Object
        && patch.TryGetProperty("type", out var type)
        && type.ValueKind is not (JsonValueKind.String or JsonValueKind.Null);
}
