using System.Text.Json.Nodes;

namespace Nocturne.Core.Models.Connectors;

/// <summary>When the pump last uploaded to the source a connector reads.</summary>
public static class ConnectorLastUpload
{
    /// <summary>
    /// The key a connector keeps that time under in its vendor state, in Unix milliseconds, for the
    /// connection list to read.
    /// </summary>
    public const string VendorStateKey = "lastPumpUpload";

    /// <summary>The time stored under <see cref="VendorStateKey"/>, or null when none is stored or it cannot be read.</summary>
    public static DateTimeOffset? FromStored(JsonNode? stored)
    {
        if (stored is not JsonValue value || !value.TryGetValue<long>(out var mills) || mills <= 0
            || mills > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            return null;

        return DateTimeOffset.FromUnixTimeMilliseconds(mills);
    }
}
