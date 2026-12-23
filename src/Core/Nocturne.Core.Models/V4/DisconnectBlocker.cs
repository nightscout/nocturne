using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Why the Nightscout connection cannot yet be disconnected safely.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<DisconnectBlocker>))]
public enum DisconnectBlocker
{
    /// <summary>The tenant's Nightscout connector does not run: it is off, was never set up, or its settings cannot be read.</summary>
    ConnectorNotConfigured,

    /// <summary>The connector has not yet synced historical data.</summary>
    MigrationNotStarted,

    /// <summary>The write-back circuit breaker is open.</summary>
    WriteBackUnhealthy,

    /// <summary>The tenant has write-back turned off.</summary>
    WriteBackNotEnabled,

    /// <summary>
    /// Write-back sends nothing because the source refused its credential. The reason is
    /// <see cref="WriteBackHealthInfo.Pause"/>.
    /// </summary>
    WriteBackPaused,

    /// <summary>The compatibility band is below <see cref="CompatibilityBand.Excellent"/>. The score is <see cref="CompatibilityInfo.CompatibilityScore"/>.</summary>
    CompatibilityBelowThreshold,
}
