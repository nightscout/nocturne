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

    /// <summary>
    /// How the app that is this source signs a record it uploads with no data source: the words the
    /// record's app or device starts with, in lower case. Empty for an app with no known signature, and null for a
    /// source that is not an app, such as a connector or an import.
    /// </summary>
    [JsonPropertyName("appSignatures")]
    public IReadOnlyList<string>? AppSignatures { get; set; }
}
