using Nocturne.Connectors.Core.Extensions;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// When a CGM connector whose syncs succeed has stored no reading for too long. Its source answers
/// with no data rather than an error (Dexcom Share with sharing turned off sends an empty list), so
/// without this rule such a connector reads healthy for as long as it stays empty.
/// </summary>
/// <remarks>
/// <para>
/// A CGM connector is one that declares
/// <see cref="ConnectorRegistrationAttribute.SensorReadingIntervalSeconds"/>; a source with no fixed
/// cadence can be quiet for days and is never stalled.
/// </para>
/// <para>
/// The threshold is <see cref="MaxThreshold"/>, or half the source's
/// <see cref="ConnectorRegistrationAttribute.HistoryReach"/> when that is shorter, so the stall shows
/// while the source still holds every reading it missed: Dexcom Share serves the last 24 hours, and
/// a stall shown after 12 leaves 12 to turn sharing back on and lose nothing. Twelve hours also
/// clears a sensor warm-up (up to 2 hours), a sensor change, and a phone left off overnight.
/// </para>
/// <para>
/// The clock starts at the newest stored reading, or at the connector's last configuration change
/// when that is later, so a connector set up, turned back on or given new credentials has the full
/// threshold to bring its first reading.
/// </para>
/// </remarks>
internal static class ConnectorDataStall
{
    /// <summary>The longest a CGM connector may store no reading before it is stalled.</summary>
    public static readonly TimeSpan MaxThreshold = TimeSpan.FromHours(12);

    /// <summary>
    /// How long the connector may store no reading at <paramref name="now"/>, or null for a connector
    /// that is not a CGM.
    /// </summary>
    public static TimeSpan? ThresholdFor(ConnectorRegistrationAttribute? registration, DateTime now)
    {
        if (registration is not { SensorReadingIntervalSeconds: > 0 })
            return null;

        return registration.HistoryReach.StartFrom(now) is { } oldest
            ? TimeBounds.Shorter(MaxThreshold, (now - oldest) / 2)
            : MaxThreshold;
    }

    /// <summary>
    /// Whether the connector has stored no reading since the later of
    /// <paramref name="newestReading"/> and <paramref name="configuredAt"/> for at least its
    /// <see cref="ThresholdFor">threshold</see>.
    /// </summary>
    /// <param name="newestReading">The newest reading stored under the connector's data source, or null when none is.</param>
    /// <param name="configuredAt">When the connector's configuration was last saved.</param>
    public static bool IsStalled(
        ConnectorRegistrationAttribute? registration,
        DateTime? newestReading,
        DateTimeOffset configuredAt,
        DateTime now)
    {
        if (ThresholdFor(registration, now) is not { } threshold)
            return false;

        var since = TimeBounds.Later(configuredAt.UtcDateTime, newestReading?.AsUtc());
        return now - since >= threshold;
    }
}
