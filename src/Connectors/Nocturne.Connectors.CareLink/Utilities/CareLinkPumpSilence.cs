using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.CareLink.Utilities;

/// <summary>
/// Whether the readings of a payload can be dated once the pump has been silent for longer than
/// <see cref="CareLinkConstants.StaleDataThresholdMinutes"/>.
/// </summary>
/// <remarks>
/// <see cref="CareLinkPumpOffset.Resolve"/> relies on the server advancing the pump time through a silence.
/// No capture proves that it does. Were the pump time to stand still, the silence would end up in the offset
/// and move every reading later by it, so an old reading would look new. The payload shows which of the two
/// happened: by a clock that ran on, the newest reading is at least as old as the last upload, and by one
/// that stood still it is only as old as it was at that upload.
/// </remarks>
public static class CareLinkPumpSilence
{
    /// <summary>
    /// How much younger than the last upload the newest reading may look by a clock that ran on. An
    /// assumption: it leaves room for a pump clock that is some minutes fast.
    /// </summary>
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(10);

    /// <summary>
    /// When the pump last uploaded, for a pump that has been silent for longer than the threshold; null for
    /// one that has not, and when the payload does not say.
    /// </summary>
    public static DateTime? SilentSince(CareLinkData data)
    {
        if (!CareLinkPumpOffset.HasServerTime(data.CurrentServerTime) || data.LastMedicalDeviceDataUpdateServerTime <= 0)
            return null;

        return SilenceOf(data).TotalMinutes > CareLinkConstants.StaleDataThresholdMinutes
            ? data.LastMedicalDeviceDataUpdateServerTime.ToUtcDateTime()
            : null;
    }

    /// <summary>
    /// Whether the pump time of a silent pump stood still, or does not read, so that no reading of the
    /// payload can be dated.
    /// </summary>
    /// <param name="data">The payload of a silent pump (<see cref="SilentSince"/>).</param>
    /// <param name="newestReading">The newest reading's time, read with <paramref name="pumpOffsetMs"/>.</param>
    /// <param name="pumpOffsetMs">The offset the sync reads pump times with.</param>
    public static bool ClockStoodStill(CareLinkData data, DateTime newestReading, double pumpOffsetMs) =>
        CareLinkTimestampParser.ParseSgTimestamp(data.MedicalDeviceTime, pumpOffsetMs) is not { } pumpTime
        || pumpTime - newestReading < SilenceOf(data) - ClockTolerance;

    private static TimeSpan SilenceOf(CareLinkData data) =>
        TimeSpan.FromMilliseconds(data.CurrentServerTime - data.LastMedicalDeviceDataUpdateServerTime);
}
