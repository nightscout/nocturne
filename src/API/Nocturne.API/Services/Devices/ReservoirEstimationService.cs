using Nocturne.API.Services.Analytics;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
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
/// rather than taken directly from the newest snapshot, or when part of the time since that reading has
/// no temp basal, suspension or basal schedule, so basal delivered then is not counted.</param>
/// <param name="IsUpperBound">True when part of the time since the reading has no temp basal, suspension or
/// basal schedule, so the basal delivered then is not counted and the reservoir holds at most this much.
/// Never set with <paramref name="IsLowerBound"/>.</param>
public sealed record ReservoirEstimate(decimal Units, bool IsLowerBound, bool IsEstimated, bool IsUpperBound);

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
/// segments (clipped per <see cref="StatisticsService.ClipOverlappingTempBasals"/>), and the scheduled
/// basal over the time no temp basal or suspension covers (<see cref="InsulinDeliveryReader.ScheduledBasalFillAsync"/>).
/// A newer capped reading ("50+") acts as a floor: the true level is at least the bound, so a lower
/// estimate is raised to it and flagged as a lower bound.
/// </summary>
/// <remarks>
/// <para>
/// Pumps that report exact levels continuously (e.g. Omnipod Dash below 50 units)
/// anchor on their newest snapshot with nothing delivered since, so estimation
/// degrades to the raw reading. Anchors older than <see cref="MaxAnchorAge"/> are
/// ignored — depletion drift over longer windows makes the projection meaningless.
/// </para>
/// <para>
/// Time the fill leaves <see cref="ScheduledBasalFill.Uncounted"/> depletes nothing and marks the estimate
/// <see cref="ReservoirEstimate.IsEstimated"/> and <see cref="ReservoirEstimate.IsUpperBound"/>: the true level is at most this.
/// The alert engine reads it as <see cref="ReservoirEstimate.IsUpperBound"/>, as it reads
/// <see cref="ReservoirEstimate.IsLowerBound"/>, so a reservoir rule is unknown where the bound cannot decide it.
/// </para>
/// </remarks>
internal sealed class ReservoirEstimationService(
    IPumpSnapshotRepository pumpSnapshots,
    IBolusRepository boluses,
    ITempBasalRepository tempBasals,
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
                : new ReservoirEstimate(newestBound.Reservoir!.Value.ToDecimal(), IsLowerBound: true, IsEstimated: false, IsUpperBound: false);
        }

        var (delivered, basalUncounted) = await GetInsulinDeliveredAsync(anchor.Timestamp, now, ct);
        var estimate = Math.Max(anchor.Reservoir!.Value - delivered, 0);

        // A capped reading newer than the anchor proves the level is still at least
        // the bound; an estimate below it is stale bolus/basal accounting, not signal.
        if (newestBound is { } bound && bound.Timestamp > anchor.Timestamp && bound.Reservoir!.Value > estimate)
            return new ReservoirEstimate(bound.Reservoir.Value.ToDecimal(), IsLowerBound: true, IsEstimated: false, IsUpperBound: false);

        return new ReservoirEstimate(
            Math.Round(estimate.ToDecimal(), 1),
            IsLowerBound: false,
            IsEstimated: delivered >= EstimationEpsilon || basalUncounted,
            IsUpperBound: basalUncounted);
    }

    /// <returns>
    /// The insulin delivered over the window, and whether time with no schedule was left uncounted
    /// (<see cref="ScheduledBasalFill.Uncounted"/>).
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

        var toMs = to.ToMills();
        var suspensions = await insulinDelivery.ReadPumpSuspensionsAsync(from, to, ct);
        var schedule = await insulinDelivery.ScheduledBasalFillAsync(
            tempBasalRecords, bolusRecords.Where(b => b.Kind == BolusKind.Algorithm), suspensions, from, to, toMs, ct);
        var basal = StatisticsService.DeliveredWithin(tempBasalRecords, suspensions, from, toMs)
            .Concat(schedule.Pieces)
            .Sum(tb => StatisticsService.GetTempBasalInsulin(tb) ?? 0);
        return (bolusRecords.Sum(b => b.Insulin) + basal, schedule.Uncounted);
    }
}
