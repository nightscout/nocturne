using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>
/// What any web page may read about a server that answers: that it is Nocturne, and which release.
/// </summary>
public sealed record StatusProbeResponse
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    /// <summary>Nocturne's own release version.</summary>
    [JsonPropertyName("version")]
    public required string Version { get; init; }
}
