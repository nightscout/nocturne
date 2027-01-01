using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.Core.Clinical.Treatments;

/// <summary>
/// One extended bolus that two sources report, one as a <see cref="Bolus"/> and one as a temp basal
/// (<see cref="TempBasalOrigin.ExtendedBolus"/>). The bolus counts, and the temp basal keeps its scheduled part over the
/// time the bolus covers. Every calculation that sums insulin reads its temp basals through <see cref="ReadAsync"/>; a
/// list of what was uploaded, and a write back to a record, do not.
/// </summary>
/// <remarks>
/// <para>
/// Duplicate groups link records of one type only, so they cannot link these two. The two are one delivery when
/// different sources reported them, they start within <see cref="StatisticsService.MirrorSkewTolerance"/> of each other,
/// the rate of the temp basal above its schedule is the rate of the extended part of the bolus
/// (<see cref="PumpStep.Same"/>), and neither fits another record. The rates agree while the bolus still runs and after a
/// stop, when the units do not. A bolus of unknown length has no rate, so its units are compared.
/// </para>
/// <para>
/// A temp basal that runs on after the bolus ends keeps the rest as it is: no bolus covers it, as when the pump's source
/// is late. A dual bolus that does not say how it was split takes the split from the temp basal
/// (<see cref="Split"/>). A temp basal with no known schedule under it has no known rate above it, so it is left as it is.
/// </para>
/// <para>
/// One given beside the basal (<see cref="TempBasal.ExtendedBolusRate"/>) says its own rate, so it needs no schedule, and
/// over the time of the bolus it gives nothing to the basal that another record measures. Where its own source also
/// reports the temp basal that delivered it, that temp basal is the copy (<see cref="ExtendedBolusOverlay"/>).
/// </para>
/// </remarks>
public sealed class ExtendedBolusCopies
{
    /// <summary>How far apart two sources can time the end of one delivery. A shorter rest of a temp basal is no delivery.</summary>
    private static readonly TimeSpan LengthTolerance = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The sources that report all the units of a dual bolus and not its split. Any other leaves the split out while the
    /// extended part is missing from the units too, so its bolus and the temp basal are not all of one delivery yet.
    /// </summary>
    private static readonly HashSet<string> ReportsAllUnitsWithoutSplit =
        new(StringComparer.OrdinalIgnoreCase) { DataSources.MyLifeConnector };

    private readonly Dictionary<(string Stream, bool Beside), long[]> _streamStarts;

    private readonly Dictionary<Guid, (double Extended, double Minutes)> _splits = [];

    /// <summary>The temp basals, with each copy of a stored bolus at its schedule over the time of the bolus.</summary>
    public List<TempBasal> TempBasals { get; }

    /// <summary>Whether <see cref="ReadAsync"/> read the profile's schedule.</summary>
    public bool ScheduleRead { get; private init; }

    /// <param name="temps">The temp basals of one read, each extended bolus with its scheduled rate where one is known.</param>
    /// <param name="boluses">The extended boluses that started near one of them.</param>
    public ExtendedBolusCopies(IReadOnlyList<TempBasal> temps, IReadOnlyList<Bolus> boluses)
    {
        _streamStarts = temps
            .GroupBy(StreamOf)
            .ToDictionary(g => g.Key, g => g.Select(t => t.StartMills).Distinct().Order().ToArray());
        var alsoTemps = temps.Where(t => t.ExtendedBolusRate is null && IsExtendedBolus(t)).Select(t => t.StartMills).ToList();
        var fits = (
            from temp in temps.Where(IsExtendedBolus)
            where temp.ExtendedBolusRate is null || !alsoTemps.Any(start => ExtendedBolusOverlay.IsCopy(start, temp.StartMills))
            let rate = temp.ScheduledRate
            let above = temp.ExtendedBolusRate ?? temp.Rate - rate
            where above > 0
            from bolus in boluses
            where MayBeOne(temp, bolus) && GaveTheSame(above.Value, RanForMs(temp), bolus)
            select (Temp: temp, Rate: rate, Above: above.Value, Bolus: bolus)).ToList();
        var bolusesOf = fits.ToLookup(f => f.Temp, f => f.Bolus, ReferenceEqualityComparer.Instance);
        var tempsOf = fits.ToLookup(f => (f.Bolus.Id, Source: SourceOf(f.Temp.DataSource).ToUpperInvariant()));

        var copies = new Dictionary<TempBasal, (double? Rate, Bolus Bolus)>(ReferenceEqualityComparer.Instance);
        foreach (var (temp, rate, above, bolus) in fits)
        {
            // Each source of temp basals reports a bolus once, so a mirror's copy is no second one.
            if (bolusesOf[temp].Count() > 1 || tempsOf[(bolus.Id, SourceOf(temp.DataSource).ToUpperInvariant())].Count() > 1)
                continue;
            copies.Add(temp, (rate, bolus));
            if (SplitIsUnknown(bolus))
                _splits.TryAdd(bolus.Id, (UnitsOver(RanForMs(temp), above), RanForMs(temp) / 60_000.0));
        }

        TempBasals = [.. temps.SelectMany(t => copies.TryGetValue(t, out var copy) ? Counted(t, copy.Rate, copy.Bolus) : [t])];
    }

    /// <summary>
    /// The records of one read, each extended bolus among the temp basals with the scheduled rate that divides it into
    /// basal and bolus (<see cref="DeliveredPieceSplit"/>): its own, else the profile's at its start. Reads nothing when
    /// no temp basal is an extended bolus.
    /// </summary>
    /// <remarks>
    /// A schedule that cannot be read fails the read: figures divided without it would look right.
    /// </remarks>
    /// <param name="temps">The temp basals of one read.</param>
    /// <param name="boluses">Read as the caller sees them, so a bolus hidden from it takes nothing from a temp basal.</param>
    /// <param name="schedule">The profile's rate, for an extended bolus that reports no scheduled rate.</param>
    /// <param name="dataSources">The sources the caller counts boluses of, or null for all.</param>
    /// <param name="bolusesUntil">
    /// Where the caller stops counting boluses. One dated later, as by a pump clock that runs ahead, takes nothing yet.
    /// </param>
    /// <param name="ct">Cancels the reads.</param>
    /// <param name="givenAfter">
    /// The instant after which the caller counts insulin as it is given, or null for one that counts a bolus whole. One of
    /// unknown shape that started by then takes nothing, since the temp basal alone tells what was given after it.
    /// </param>
    public static async Task<ExtendedBolusCopies> ReadAsync(
        IEnumerable<TempBasal> temps,
        IBolusRepository boluses,
        IExtendedBolusSchedule schedule,
        IReadOnlyCollection<string>? dataSources,
        DateTime bolusesUntil,
        CancellationToken ct,
        DateTime? givenAfter = null)
    {
        List<TempBasal> all = [.. temps];
        var unmeasured = all.Where(t => t is { Origin: TempBasalOrigin.ExtendedBolus, ScheduledRate: null }).ToList();
        if (unmeasured.Count > 0)
        {
            var rates = await schedule.RatesAtAsync([.. unmeasured.Select(t => t.StartMills)], ct);
            foreach (var temp in unmeasured)
                temp.MeasureAgainst(rates.TryGetValue(temp.StartMills, out var rate) ? rate : null);
        }

        var extended = all.Where(IsExtendedBolus).ToList();
        if (extended.Count == 0)
            return new ExtendedBolusCopies(all, []) { ScheduleRead = unmeasured.Count > 0 };

        var skew = StatisticsService.MirrorSkewTolerance;
        var reported = (await boluses.GetExtendedStartedWithinAsync(
                extended.Min(t => t.StartTimestamp) - skew,
                TimeBounds.Earlier(extended.Max(t => t.StartTimestamp) + skew, bolusesUntil), ct))
            .Where(b => dataSources is null || (b.DataSource is { } source && dataSources.Contains(source)))
            .Where(b => !(b.Timestamp <= givenAfter && BolusDelivery.Of(b).ShapeUnknown))
            .ToList();

        return new ExtendedBolusCopies(all, reported) { ScheduleRead = unmeasured.Count > 0 };
    }

    /// <summary>
    /// <paramref name="boluses"/> with the split of a dual bolus that does not say it: the units its temp basal gave above
    /// the schedule were given over the time of the temp basal, and the rest at once. For a reader of when the insulin of
    /// a bolus was given; a total does not need it.
    /// </summary>
    public List<Bolus> Split(IEnumerable<Bolus> boluses) =>
        [.. boluses.Select(b => _splits.TryGetValue(b.Id, out var split) ? b.WithExtendedPart(split.Extended, split.Minutes) : b)];

    /// <summary>The temp basal at its schedule while the bolus ran, and the rest of it, if any, as it is.</summary>
    private IEnumerable<TempBasal> Counted(TempBasal temp, double? scheduledRate, Bolus bolus)
    {
        var delivery = BolusDelivery.Of(bolus);
        var end = temp.StartMills + RanForMs(temp);
        var covered = temp.StartMills + delivery.ExtendedMs;
        if (delivery.ExtendedMs == 0 || end - covered <= LengthTolerance.TotalMilliseconds)
            return AtSchedule(temp);

        var rest = temp.WithSpan(covered, end);
        (rest.ScheduledRate, rest.ContinuesABolus) = (scheduledRate, true);
        return [.. AtSchedule(temp.WithSpan(temp.StartMills, covered)), rest];

        IEnumerable<TempBasal> AtSchedule(TempBasal piece) => scheduledRate is { } rate ? [piece.AtSchedule(rate, bolus)] : [];
    }

    private static bool GaveTheSame(double aboveSchedule, long ranFor, Bolus bolus)
    {
        var delivery = BolusDelivery.Of(bolus);
        if (delivery.ExtendedMs > 0)
            return PumpStep.Same(aboveSchedule, delivery.Extended / (delivery.ExtendedMs / 3_600_000.0));

        var units = UnitsOver(ranFor, aboveSchedule);
        return SplitIsUnknown(bolus)
            ? units < bolus.Insulin - PumpStep.Noise
            : PumpStep.Same(units, BolusDelivery.ExtendedUnits(bolus) ?? 0);
    }

    private static bool SplitIsUnknown(Bolus bolus) =>
        bolus.BolusType is BolusType.Dual && BolusDelivery.ExtendedUnits(bolus) is null
        && ReportsAllUnitsWithoutSplit.Contains(SourceOf(bolus.DataSource));

    private static double UnitsOver(long ranFor, double rate) => rate * ranFor / 3_600_000.0;

    /// <summary>
    /// How long a record ran: to its own end, or to the next record of its stream, which ends it
    /// (<see cref="StatisticsService.ClipOverlappingTempBasals"/>).
    /// </summary>
    private long RanForMs(TempBasal temp)
    {
        var starts = _streamStarts[StreamOf(temp)];
        var next = SortedSearch.FirstEndingAfter(starts, temp.StartMills, static start => start);
        return (next < starts.Length ? Math.Min(temp.EndMills!.Value, starts[next]) : temp.EndMills!.Value) - temp.StartMills;
    }

    /// <summary>A temp basal does not end the bolus given beside it, nor the bolus a temp basal.</summary>
    private static (string Stream, bool Beside) StreamOf(TempBasal temp) =>
        (StatisticsService.TempBasalStreamKey(temp), temp.ExtendedBolusRate is not null);

    private static bool IsExtendedBolus(TempBasal temp) =>
        temp is { Origin: TempBasalOrigin.ExtendedBolus, Rate: > 0 } && temp.EndMills > temp.StartMills;

    /// <summary>Whether the two can be one delivery, by their sources and starts alone.</summary>
    private static bool MayBeOne(TempBasal temp, Bolus bolus) =>
        bolus.Insulin > 0
        && (SplitIsUnknown(bolus) || BolusDelivery.ExtendedUnits(bolus) > 0)
        && !string.Equals(SourceOf(temp.DataSource), SourceOf(bolus.DataSource), StringComparison.OrdinalIgnoreCase)
        && Math.Abs(temp.StartMills - bolus.Mills) <= StatisticsService.MirrorSkewTolerance.TotalMilliseconds;

    /// <summary>A record with no source is a direct upload, as AAPS sends its own, and those count as one source.</summary>
    private static string SourceOf(string? dataSource) => dataSource ?? DeduplicationInput.UnknownDataSource;
}
