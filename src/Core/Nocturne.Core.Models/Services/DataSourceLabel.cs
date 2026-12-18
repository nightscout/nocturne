using System.Text.Json.Serialization;
using Nocturne.Core.Constants;

namespace Nocturne.Core.Models.Services;

/// <summary>
/// How one data source id is named: by <see cref="BrandName"/> when it has one, else by
/// <see cref="Kind"/>, which the client words. Exactly one of the two is set.
/// </summary>
public class DataSourceLabel
{
    /// <summary>The data source id as stored on records, in lower case.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>The brand name of the connector or app that writes the source, or null when it has none.</summary>
    [JsonPropertyName("brandName")]
    public string? BrandName { get; set; }

    /// <summary>What the source is, or null when it has a <see cref="BrandName"/>.</summary>
    [JsonPropertyName("kind")]
    public DataSourceKind? Kind { get; set; }
}
