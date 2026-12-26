using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Connectors;

/// <summary>The pump's last upload to the source a connector reads, as the first sync that saw it found it.</summary>
/// <param name="UploadedAtMills">When the pump uploaded.</param>
/// <param name="SeenAtMills">The source's own time at that sync, when it gave one.</param>
/// <param name="PumpTime">The pump's clock at that sync, as the source wrote it.</param>
public sealed record ConnectorLastUpload(
    [property: JsonPropertyName("uploadedAt")] long UploadedAtMills,
    [property: JsonPropertyName("seenAt")] long? SeenAtMills = null,
    [property: JsonPropertyName("pumpTime")] string? PumpTime = null)
{
    /// <summary>The key a connector keeps it under in its vendor state, for the connection list to read.</summary>
    public const string VendorStateKey = "lastPumpUpload";

    /// <summary>When the pump uploaded, or null for a time that no date holds.</summary>
    [JsonIgnore]
    public DateTimeOffset? UploadedAt =>
        UploadedAtMills > 0 && UploadedAtMills <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateTimeOffset.FromUnixTimeMilliseconds(UploadedAtMills)
            : null;

    /// <summary>The upload stored under <see cref="VendorStateKey"/>, or null when none is stored or it cannot be read.</summary>
    public static ConnectorLastUpload? FromStored(JsonNode? stored)
    {
        try { return stored?.Deserialize<ConnectorLastUpload>(); }
        catch (JsonException) { return null; }
    }
}
