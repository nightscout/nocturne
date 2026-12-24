using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Constants;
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
    /// <param name="ct">Cancels the reads.</param>
    public static async Task<List<TempBasal>> CountOnceAsync(
        IEnumerable<TempBasal> temps,
        IBolusRepository boluses,
        IBasalSegmentService basalSegments,
        IStateSpanRepository stateSpans,
        IReadOnlyCollection<string>? dataSources,
        CancellationToken ct)
    {
        List<TempBasal> all = [.. temps];
        var extended = all.Where(IsExtendedBolus).ToList();
        if (extended.Count == 0)
            return all;

        var skew = StatisticsService.MirrorSkewTolerance;
        var reported = (await boluses.GetExtendedStartedWithinAsync(
                extended.Min(t => t.StartTimestamp) - skew, extended.Max(t => t.StartTimestamp) + skew, ct))
            .Where(b => dataSources is null || (b.DataSource is { } source && dataSources.Contains(source)))
            .ToList();
        var near = extended.Where(t => reported.Any(b => MayBeOne(t, b))).ToList();
        if (near.Count == 0)
            return all;

        var scheduled = new ScheduledBasal([], []);
        var unmeasured = near.Where(t => t.ScheduledRate is null).Select(t => t.StartMills).ToList();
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

            var units = (temp.Rate!.Value - rate) * RanForMs(temp, starts[StatisticsService.TempBasalStreamKey(temp)]) / 3_600_000.0;
            if (units <= 0)
                continue;

            // Each source reports a bolus once, so two like temp basals of one source need two boluses.
            var source = temp.DataSource!.ToUpperInvariant();
            var copy = byStart.Find(b => MayBeOne(temp, b)
                && PumpStep.Same(units, BolusDelivery.ExtendedUnits(b)!.Value)
                && !taken.Contains((b, source)));
            if (copy is null)
                continue;
            taken.Add((copy, source));
            atSchedule.Add(temp, rate);
        }

        return [.. temps.Select(t => atSchedule.TryGetValue(t, out var rate) ? t.AtSchedule(rate) : t)];
    }

    private static bool IsExtendedBolus(TempBasal temp) =>
        temp is { Origin: TempBasalOrigin.ExtendedBolus, Rate: > 0, EndMills: not null } && NamesOneSource(temp.DataSource);

    /// <summary>Whether the two can be one delivery, by their sources and starts alone.</summary>
    private static bool MayBeOne(TempBasal temp, Bolus bolus) =>
        BolusDelivery.ExtendedUnits(bolus) is > 0
        && NamesOneSource(bolus.DataSource)
        && !string.Equals(temp.DataSource, bolus.DataSource, StringComparison.OrdinalIgnoreCase)
        && Math.Abs(temp.StartMills - bolus.Mills) <= StatisticsService.MirrorSkewTolerance.TotalMilliseconds;

    private static bool NamesOneSource(string? dataSource) =>
        DataSources.NamesOneUploader(dataSource)
        && !string.Equals(dataSource, DataSources.Unknown, StringComparison.OrdinalIgnoreCase);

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
