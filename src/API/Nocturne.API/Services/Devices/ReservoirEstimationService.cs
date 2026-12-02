using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Devices;

/// <summary>
/// A reservoir level resolved from stored pump snapshots, depleted by insulin
/// delivered since the underlying reading.
/// </summary>
/// <param name="Units">Remaining insulin in units.</param>
/// <param name="IsLowerBound">True when the value only proves the reservoir holds at
/// least this much (capped reading like "50+", or a bound overriding a lower estimate).</param>
/// <param name="IsEstimated">True when the value was projected from an older reading
/// rather than taken directly from the newest snapshot, or when basal the scheduled fallback
/// could not count (no schedule in force) may have left the reservoir since that reading.</param>
public sealed record ReservoirEstimate(decimal Units, bool IsLowerBound, bool IsEstimated);

/// <summary>
/// Resolves the current reservoir level from pump snapshots, estimating between
/// exact readings.
/// </summary>
public interface IReservoirEstimationService
{
    /// <summary>
    /// Resolve the reservoir level as of <paramref name="asOf"/> (null = now).
    /// Returns null when no snapshot carries a reservoir value.
    /// </summary>
    Task<ReservoirEstimate?> GetEstimateAsync(DateTime? asOf, CancellationToken ct = default);
}

/// <summary>
/// Anchors on the newest exact reservoir reading (an uploaded level or a manual
/// reservoir report) and subtracts insulin delivered since: boluses plus temp-basal
/// segments (clipped per <see cref="StatisticsService.ClipOverlappingTempBasals"/>),
/// falling back to the scheduled basal, less the time the pump was suspended, when the window has no
/// temp basals or algorithm boluses (non-AID pumps). A newer capped reading ("50+") acts as a floor:
/// the true level is at least the bound, so a lower estimate is raised to it and
/// flagged as a lower bound.
/// </summary>
/// <remarks>
/// <para>
/// Pumps that report exact levels continuously (e.g. Omnipod Dash below 50 units)
/// anchor on their newest snapshot with nothing delivered since, so estimation
/// degrades to the raw reading. Anchors older than <see cref="MaxAnchorAge"/> are
/// ignored — depletion drift over longer windows makes the projection meaningless.
/// </para>
/// <para>
/// A tenant with no basal schedule (no therapy settings) has no scheduled basal to count, so the
/// fallback depletes nothing for the time no schedule covers and the estimate is marked
/// <see cref="ReservoirEstimate.IsEstimated"/>: it is an upper bound, the true level at most this.
/// The alert engine reads only <see cref="ReservoirEstimate.Units"/> and
/// <see cref="ReservoirEstimate.IsLowerBound"/>, so a reservoir rule does not yet see that bound.
/// </para>
/// </remarks>
internal sealed class ReservoirEstimationService(
    IPumpSnapshotRepository pumpSnapshots,
    IBolusRepository boluses,
    ITempBasalRepository tempBasals,
    IStateSpanRepository stateSpans,
    IBasalSegmentService basalSegments,
    InsulinDeliveryReader insulinDelivery,
    TimeProvider timeProvider,
    ILogger<ReservoirEstimationService> logger) : IReservoirEstimationService
{
    private static readonly TimeSpan MaxAnchorAge = TimeSpan.FromDays(14);

    /// <summary>Snapshots scanned for an exact anchor; Ypso-style pumps never carry a
    /// level, so the scan must skip arbitrarily many level-less snapshots cheaply.</summary>
    private const int SnapshotScanLimit = 200;

    private const int RecordFetchLimit = 5000;

    /// <summary>Deliveries below this are noise (rounding of clipped segments), not
    /// evidence that the value diverged from the anchor reading.</summary>
    private const double EstimationEpsilon = 0.05;

    public async Task<ReservoirEstimate?> GetEstimateAsync(DateTime? asOf, CancellationToken ct = default)
    {
        var now = asOf ?? timeProvider.GetUtcNow().UtcDateTime;
        var windowStart = now - MaxAnchorAge;

        var snapshots = (await pumpSnapshots.GetAsync(
            from: windowStart, to: asOf, device: null, source: null,
            limit: SnapshotScanLimit, offset: 0, descending: true, ct: ct)).ToList();
        if (snapshots.Count == SnapshotScanLimit)
        {
            logger.LogWarning(
                "Pump snapshot fetch returned exactly the scan limit ({Limit}) for window {From:o}..{To:o}; " +
                "older snapshots were likely truncated and the reservoir estimate may be skewed",
                SnapshotScanLimit, windowStart, now);
        }

        PumpSnapshot? anchor = null;
        PumpSnapshot? newestBound = null;
        foreach (var snapshot in snapshots.Where(s => s.Reservoir is not null))
        {
            if (ReservoirDisplayFormat.IsLowerBound(snapshot.ReservoirDisplay))
            {
                newestBound ??= snapshot;
                continue;
            }
            anchor = snapshot;
            break;
        }

        if (anchor is null)
        {
            return newestBound is null
                ? null
                : new ReservoirEstimate(newestBound.Reservoir!.Value.ToDecimal(), IsLowerBound: true, IsEstimated: false);
        }

        var (delivered, basalUncounted) = await GetInsulinDeliveredAsync(anchor.Timestamp, now, ct);
        var estimate = Math.Max(anchor.Reservoir!.Value - delivered, 0);

        // A capped reading newer than the anchor proves the level is still at least
        // the bound; an estimate below it is stale bolus/basal accounting, not signal.
        if (newestBound is { } bound && bound.Timestamp > anchor.Timestamp && bound.Reservoir!.Value > estimate)
            return new ReservoirEstimate(bound.Reservoir.Value.ToDecimal(), IsLowerBound: true, IsEstimated: false);

        return new ReservoirEstimate(
            Math.Round(estimate.ToDecimal(), 1),
            IsLowerBound: false,
            IsEstimated: delivered >= EstimationEpsilon || basalUncounted);
    }

    /// <returns>
    /// The insulin delivered over the window, and whether the scheduled fallback left time with no
    /// schedule uncounted.
    /// </returns>
    private async Task<(double Delivered, bool BasalUncounted)> GetInsulinDeliveredAsync(
        DateTime from, DateTime to, CancellationToken ct)
    {
        // The anchor reading already reflects a bolus stamped at the same instant
        // (uploaders write device status after treatments), so the window opens
        // just past it.
        var bolusRecords = (await boluses.GetAsync(
            from: from.AddMilliseconds(1), to: to, device: null, source: null,
            limit: RecordFetchLimit, offset: 0, descending: false, ct: ct)).ToList();
        if (bolusRecords.Count == RecordFetchLimit)
        {
            logger.LogWarning(
                "Bolus fetch returned exactly the fetch limit ({Limit}) for window {From:o}..{To:o}; " +
                "records were likely truncated and the reservoir estimate may be skewed",
                RecordFetchLimit, from, to);
        }
        var tempBasalReadStart = StatisticsService.TempBasalReadStart(from);
        var tempBasalRecords = (await tempBasals.GetAsync(
            from: tempBasalReadStart, to: to, device: null, source: null,
            limit: RecordFetchLimit, offset: 0, descending: false, ct: ct)).ToList();
        if (tempBasalRecords.Count == RecordFetchLimit)
        {
            logger.LogWarning(
                "Temp basal fetch returned exactly the fetch limit ({Limit}) for window {From:o}..{To:o}; " +
                "records were likely truncated and the reservoir estimate may be skewed",
                RecordFetchLimit, tempBasalReadStart, to);
        }

        var total = bolusRecords.Sum(b => b.Insulin);

        var toMs = to.ToMills();

        var anyTempBasalDelivery = false;
        // A suspension piece would read as reported delivery and skip the profile fallback.
        foreach (var tb in StatisticsService.DeliveredWithin(tempBasalRecords, PumpSuspensions.None, from, toMs))
        {
            if (StatisticsService.GetTempBasalInsulin(tb) is not { } insulin)
                continue;
            anyTempBasalDelivery = true;
            total += insulin;
        }

        // No temp basal delivery and no algorithm boluses means basal isn't recorded
        // as discrete deliveries (non-AID pump) — count the scheduled profile instead.
        if (anyTempBasalDelivery || bolusRecords.Any(b => b.Kind == BolusKind.Algorithm))
            return (total, false);

        var suspensions = await StatisticsService.ReadPumpSuspensionsAsync(stateSpans, tempBasals, boluses, from, to, ct);
        var schedule = await basalSegments.GetSegmentsAsync(from.ToMills(), toMs, ct).ToListAsync(ct);
        foreach (var piece in await insulinDelivery.ScheduledBasalPiecesAsync(
            from, to, suspensions, toMs, ct, schedule))
            total += StatisticsService.GetTempBasalInsulin(piece) ?? 0;

        var scheduledMs = schedule.Sum(s => s.EndMills - s.StartMills);
        return (total, scheduledMs < toMs - from.ToMills());
    }
}
