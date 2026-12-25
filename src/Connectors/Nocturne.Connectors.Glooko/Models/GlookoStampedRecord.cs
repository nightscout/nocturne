using System.Text.Json.Serialization;
using Nocturne.Core.Models.Serializers;

namespace Nocturne.Connectors.Glooko.Models;

/// <summary>
///     The times Glooko itself puts on a record. They are real UTC, where the time of the event is local time
///     stamped as UTC, or not known to be (<see cref="Mappers.GlookoClockCheck"/>).
/// </summary>
public interface IGlookoStamped
{
    string? SyncTimestamp { get; }
    string? UpdatedAt { get; }
    string? CreatedAt { get; }
}

/// <summary><see cref="IGlookoStamped"/> in a feed with camelCase names.</summary>
/// <remarks>Only a check reads these, so one that is no string costs no record.</remarks>
public abstract class GlookoStampedRecord : IGlookoStamped
{
    [JsonPropertyName("syncTimestamp"), JsonConverter(typeof(StringOrMissingConverter))]
    public string? SyncTimestamp { get; set; }

    [JsonPropertyName("updatedAt"), JsonConverter(typeof(StringOrMissingConverter))]
    public string? UpdatedAt { get; set; }

    [JsonPropertyName("createdAt"), JsonConverter(typeof(StringOrMissingConverter))]
    public string? CreatedAt { get; set; }
}
