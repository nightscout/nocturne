using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Treatments;

/// <summary>
/// One extended bolus that two sources report, one as a <see cref="Bolus"/> and one as a temp basal
/// (<see cref="TempBasalOrigin.ExtendedBolus"/>). The bolus counts, and the temp basal keeps only its scheduled part.
/// Every calculation that sums insulin reads its temp basals through <see cref="CountOnceAsync"/>; a list of what was
/// uploaded, and a write back to a record, do not.
/// </summary>
/// <remarks>
/// <para>
/// Duplicate groups link records of one type only, so they cannot link these two. The two are one delivery when
/// different sources reported them, they start within <see cref="StatisticsService.MirrorSkewTolerance"/> of each other,
/// and the temp basal gave above its schedule what the extended part of the bolus gave (<see cref="PumpStep.Same"/>). The
/// part of a dual bolus given at once is in the bolus alone. One pump runs one extended bolus at a time, so two of the
/// same units that start that close are not two doses.
/// </para>
/// <para>
/// A temp basal with no known schedule under it has no known part above it, so it is left as it is. So is one while the
/// bolus still reports less than all of it, since the insulin the bolus does not have yet would then be in neither.
/// </para>
/// </remarks>
public static class ExtendedBolusCopies
{
    /// <summary>
    /// <paramref name="temps"/> with each copy of a stored bolus at its schedule. Reads nothing when no temp basal is an
    /// extended bolus, and no schedule when no bolus started near one.
    /// </summary>
    /// <param name="temps">The temp basals of one read, with the later records of their streams that cut them short.</param>
    /// <param name="boluses">Read as the caller sees them, so a bolus hidden from it takes nothing from a temp basal.</param>
    /// <param name="basalSegments">The profile's schedule, for a temp basal that reports no scheduled rate.</param>
    /// <param name="stateSpans">The overrides that scale that schedule.</param>
    /// <param name="dataSources">The sources the caller counts boluses of, or null for all.</param>
    /// <param name="bolusesUntil">
    /// Where the caller stops counting boluses. One dated later, as by a pump clock that runs ahead, takes nothing yet.
    /// </param>
    /// <param name="ct">Cancels the reads.</param>
    /// <param name="givenAfter">
    /// The instant after which the caller counts insulin as it is given, or null for one that counts a bolus whole. One of
    /// unknown shape that started by then takes nothing, since the temp basal alone tells what was given after it.
    /// </param>
    public static async Task<List<TempBasal>> CountOnceAsync(
        IEnumerable<TempBasal> temps,
        IBolusRepository boluses,
        IBasalSegmentService basalSegments,
        IStateSpanRepository stateSpans,
        IReadOnlyCollection<string>? dataSources,
        DateTime bolusesUntil,
        CancellationToken ct,
        DateTime? givenAfter = null)
    {
        List<TempBasal> all = [.. temps];
        var extended = all.Where(IsExtendedBolus).ToList();
        if (extended.Count == 0)
            return all;

        var skew = StatisticsService.MirrorSkewTolerance;
        var reported = (await boluses.GetExtendedStartedWithinAsync(
                extended.Min(t => t.StartTimestamp) - skew, TimeBounds.Earlier(extended.Max(t => t.StartTimestamp) + skew, bolusesUntil), ct))
            .Where(b => dataSources is null || (b.DataSource is { } source && dataSources.Contains(source)))
            .Where(b => !(b.Timestamp <= givenAfter && BolusDelivery.Of(b).ShapeUnknown))
            .ToList();

        var scheduled = new ScheduledBasal([], []);
        var unmeasured = extended
            .Where(t => t.ScheduledRate is null && reported.Any(b => MayBeOne(t, b)))
            .Select(t => t.StartMills)
            .ToList();
        if (unmeasured.Count > 0)
        {
            var (from, to) = (unmeasured.Min(), unmeasured.Max() + 1);
            scheduled = new ScheduledBasal(
                await basalSegments.GetSegmentsAsync(from, to, ct).ToListAsync(ct),
                await ScheduledBasal.OverridesAsync(stateSpans, from, to, ct));
        }

        return CountOnce(all, reported, scheduled);
    }

    /// <inheritdoc cref="CountOnceAsync"/>
    /// <param name="scheduled">The schedule at the start of every temp basal that reports no scheduled rate.</param>
    public static List<TempBasal> CountOnce(
        IReadOnlyList<TempBasal> temps, IReadOnlyList<Bolus> boluses, ScheduledBasal scheduled)
    {
        var starts = temps
            .GroupBy(StatisticsService.TempBasalStreamKey)
            .ToDictionary(g => g.Key, g => g.Select(t => t.StartMills).Distinct().Order().ToArray());
        var atSchedule = new Dictionary<TempBasal, double>(ReferenceEqualityComparer.Instance);
        var taken = new HashSet<(Bolus, string)>();
        var byStart = boluses.OrderBy(b => b.Mills).ToList();
        foreach (var temp in temps.Where(IsExtendedBolus).OrderBy(t => t.StartMills))
        {
            if (scheduled.Under(temp, temp.StartMills) is not { } rate)
                continue;

            var aboveSchedule = temp.Rate!.Value - rate;
            var ranFor = RanForMs(temp, starts[StatisticsService.TempBasalStreamKey(temp)]);
            if (aboveSchedule <= 0 || ranFor <= 0)
                continue;

            // Each source reports a bolus once, so two like temp basals of one source need two boluses.
            var source = SourceOf(temp.DataSource).ToUpperInvariant();
            var copy = byStart.Find(b => MayBeOne(temp, b)
                && GaveTheSame(aboveSchedule, ranFor, b)
                && !taken.Contains((b, source)));
            if (copy is null)
                continue;
            taken.Add((copy, source));
            atSchedule.Add(temp, rate);
        }

        return [.. temps.Select(t => atSchedule.TryGetValue(t, out var rate) ? t.AtSchedule(rate) : t)];
    }

    private static bool IsExtendedBolus(TempBasal temp) =>
        temp is { Origin: TempBasalOrigin.ExtendedBolus, Rate: > 0, EndMills: not null };

    /// <summary>Whether the two can be one delivery, by their sources and starts alone.</summary>
    private static bool MayBeOne(TempBasal temp, Bolus bolus) =>
        BolusDelivery.ExtendedUnits(bolus) is > 0
        && !string.Equals(SourceOf(temp.DataSource), SourceOf(bolus.DataSource), StringComparison.OrdinalIgnoreCase)
        && Math.Abs(temp.StartMills - bolus.Mills) <= StatisticsService.MirrorSkewTolerance.TotalMilliseconds;

    /// <summary>
    /// Whether a rate over <paramref name="ranFor"/> milliseconds gives the extended units of <paramref name="bolus"/>.
    /// Two sources can time the end of one delivery up to a minute apart, and at a high rate that is more than a pump
    /// step, so the rate over the length the bolus reports counts too.
    /// </summary>
    private static bool GaveTheSame(double rate, long ranFor, Bolus bolus)
    {
        var units = BolusDelivery.ExtendedUnits(bolus)!.Value;
        return PumpStep.Same(rate * ranFor / 3_600_000.0, units)
            || (bolus.Duration is > 0 and var minutes
                && Math.Abs(minutes * 60_000 - ranFor) <= LengthTolerance.TotalMilliseconds
                && PumpStep.Same(rate * minutes / 60, units));
    }

    private static readonly TimeSpan LengthTolerance = TimeSpan.FromMinutes(1);

    /// <summary>A record with no source is a direct upload, as AAPS sends its own, and those count as one source.</summary>
    private static string SourceOf(string? dataSource) => dataSource ?? DeduplicationInput.UnknownDataSource;

    /// <summary>
    /// How long a record ran: to its own end, or to the next record of its stream, which ends it
    /// (<see cref="StatisticsService.ClipOverlappingTempBasals"/>).
    /// </summary>
    private static long RanForMs(TempBasal temp, long[] streamStarts)
    {
        var next = SortedSearch.FirstEndingAfter(streamStarts, temp.StartMills, static start => start);
        var end = next < streamStarts.Length ? Math.Min(temp.EndMills!.Value, streamStarts[next]) : temp.EndMills!.Value;
        return end - temp.StartMills;
    }
}
