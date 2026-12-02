using Nocturne.Core.Models.Basal;

namespace Nocturne.Core.Contracts.Profiles.Resolvers;

/// <summary>
/// Streams the scheduled basal-rate timeline as piecewise-constant <see cref="BasalSegment"/>s
/// over a half-open window. The boundaries reflect schedule-entry transitions, profile switches,
/// schedule-version changes, and CCP adjustment changes.
/// </summary>
/// <remarks>
/// Replaces the per-instant point-sampling pattern that was forcing call-sites to issue
/// thousands of <see cref="IBasalRateResolver.GetBasalRateAsync"/> calls when integrating over
/// a window. <see cref="IBasalRateResolver"/> stays for genuine point queries (current rate
/// for UI, alert-engine evaluation, etc.).
/// <para>
/// Time no basal schedule covers yields no segment, and nothing stands in for it. A schedule is read
/// whether or not therapy settings exist. An invented rate would be read as the wearer's own, and
/// delivery measured against it as if above or below their schedule.
/// </para>
/// </remarks>
public interface IBasalSegmentService
{
    /// <summary>
    /// Yield every basal segment overlapping <c>[fromMills, toMills)</c>, clipped to the window,
    /// in chronological order. Adjacent segments with identical effective rates are NOT merged.
    /// </summary>
    /// <param name="fromMills">Window start, Unix ms, inclusive.</param>
    /// <param name="toMills">Window end, Unix ms, exclusive.</param>
    IAsyncEnumerable<BasalSegment> GetSegmentsAsync(
        long fromMills,
        long toMills,
        CancellationToken ct = default);

    /// <summary>
    /// As <see cref="GetSegmentsAsync(long, long, CancellationToken)"/>, with <paramref name="specProfile"/>'s
    /// stored schedule read over the whole window in place of the active profile's, under the CCP in
    /// force at <paramref name="fromMills"/>, as <see cref="IBasalRateResolver.GetBasalRateAsync"/>
    /// reads a named profile.
    /// </summary>
    IAsyncEnumerable<BasalSegment> GetSegmentsAsync(
        long fromMills,
        long toMills,
        string specProfile,
        CancellationToken ct = default);
}
