using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.CareLink.Utilities;

/// <summary>
/// Whether a pump has been silent for longer than <see cref="CareLinkConstants.StaleDataThresholdMinutes"/>,
/// and whether its readings can then be dated.
/// </summary>
/// <remarks>
/// <see cref="CareLinkPumpOffset.Resolve"/> relies on the server advancing the pump time through a silence.
/// No capture proves that it does. Were the pump time to stand still, the silence would end up in the offset
/// and move every reading later by it, so an old reading would look new.
/// </remarks>
public static class CareLinkPumpSilence
{
    /// <summary>
    /// How much younger than the last upload the newest reading may look by a clock that ran on. An
    /// assumption: it leaves room for a pump clock that is some minutes fast.
    /// </summary>
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(10);

    /// <summary>The least time between two syncs that shows whether the pump time moves.</summary>
    private static readonly TimeSpan LeastElapsed = TimeSpan.FromMinutes(2);

    /// <summary>
    /// When the pump last uploaded, for a pump that has been silent for longer than the threshold; null for
    /// one that has not, and when the payload does not say.
    /// </summary>
    /// <param name="data">The payload.</param>
    /// <param name="now">What the silence is measured to when the payload has no server time.</param>
    public static DateTime? SilentSince(CareLinkData data, DateTimeOffset now)
    {
        if (new ConnectorLastUpload(data.LastMedicalDeviceDataUpdateServerTime).UploadedAt is not { } uploadedAt)
            return null;

        var until = CareLinkPumpOffset.HasServerTime(data.CurrentServerTime)
            ? data.CurrentServerTime
            : now.ToUnixTimeMilliseconds();
        return until - uploadedAt.ToUnixTimeMilliseconds() > CareLinkConstants.StaleDataThresholdMinutes * 60_000L
            ? uploadedAt.UtcDateTime
            : null;
    }

    /// <summary>
    /// Whether the pump time of a silent pump stood still, so that the offset measured from it dates no
    /// reading of the payload. False when the offset was not measured from it.
    /// </summary>
    /// <remarks>
    /// Two syncs of one upload tell it, but for a while after the pump's local time is set back during the
    /// silence, when a clock that runs looks still. Before the second sync, the payload alone has to: by a clock that
    /// ran on, the newest reading is at least as old as the last upload, and by one that stood still it is only
    /// as old as it was at that upload. That misses a clock that stood still when the newest reading was
    /// already about as old at the upload as the silence is long.
    /// </remarks>
    /// <param name="data">The payload of a silent pump (<see cref="SilentSince"/>).</param>
    /// <param name="newestReading">The newest reading's time, read with <paramref name="pumpOffsetMs"/>.</param>
    /// <param name="pumpOffsetMs">The offset the sync reads pump times with.</param>
    /// <param name="firstSeen">What an earlier sync kept of the same upload, or null.</param>
    public static bool ClockStoodStill(
        CareLinkData data, DateTime newestReading, double pumpOffsetMs, ConnectorLastUpload? firstSeen)
    {
        if (!CareLinkPumpOffset.HasServerTime(data.CurrentServerTime)
            || !UploaderTimestamp.TryParse(data.MedicalDeviceTime, out var pumpTime))
            return false;

        if (firstSeen is { SeenAtMills: { } seenAt } && UploaderTimestamp.TryParse(firstSeen.PumpTime, out var pumpTimeThen))
        {
            var elapsed = TimeSpan.FromMilliseconds(data.CurrentServerTime - seenAt);
            if (elapsed >= LeastElapsed)
                return pumpTime - pumpTimeThen < elapsed / 2;
        }

        var readingAge = pumpTime.UtcDateTime - TimeSpan.FromMilliseconds(pumpOffsetMs) - newestReading;
        var silence = TimeSpan.FromMilliseconds(data.CurrentServerTime - data.LastMedicalDeviceDataUpdateServerTime);
        return readingAge < silence - ClockTolerance;
    }
}
