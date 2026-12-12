using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Configuration;

/// <summary>
/// Why a connector sends no write-back. Reading from the source is not affected.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ConnectorWriteBackPause>))]
public enum ConnectorWriteBackPause
{
    /// <summary>The source refused a write and no API secret is set.</summary>
    NeedsApiSecret,

    /// <summary>The source refused a write and refused the API secret that is set.</summary>
    ApiSecretRefused,
}
