using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Profiles.Resolvers;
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
/// Never set with <paramref name="IsLowerBound"/>. <paramref name="Units"/> is then rounded up to 0.1 U, so it never sits
/// below the true bound.</param>
/// <param name="Floor">With <paramref name="IsUpperBound"/>, the least the reservoir can hold: <paramref name="Units"/> less
/// the most basal that could have run in the uncounted time (the most basal rate known, times that time), rounded down to
/// 0.1 U and not below zero. Null when no basal rate is known, or when the estimate is not an upper bound.</param>
public sealed record ReservoirEstimate(decimal Units, bool IsLowerBound, bool IsEstimated, bool IsUpperBound, decimal? Floor);

/// <summary>
/// Resolves the current reservoir level from pump snapshots, estimating between
/// exact readings.
/// </summary>
public interface IReservoirEstimationService
{
    /// <summary>
    /// Resolve the reservoir level as of <paramref name="asOf"/> (null = now).
    /// Returns null when no snapshot carries a reservoir value, or when what was delivered since is not known.
    /// </summary>
    Task<ReservoirEstimate?> GetEstimateAsync(DateTime? asOf, CancellationToken ct = default);
}

/// <summary>
/// Anchors on the newest exact reservoir reading (an uploaded level or a manual
/// reservoir report) and subtracts insulin delivered since: boluses plus the basal that left the pump
/// (<see cref="InsulinDeliveryReader.PumpDeliveredAsync"/>).
/// A newer capped reading ("50+") acts as a floor: the true level is at least the bound, so a lower
/// estimate is raised to it and flagged as a lower bound.
/// </summary>
/// <remarks>
/// <para>
/// Pumps that report exact levels continuously (e.g. Omnipod Dash below 50 units)
/// anchor on their newest snapshot with nothing delivered since, so estimation
/// degrades to the raw reading. Anchors older than <see cref="MaxAnchorAge"/> are
/// ignored — depletion drift over longer windows makes the projection meaningless.
/// A level past <see cref="ValueLimits.InsulinUnits"/> is no reading, and neither is a snapshot dated further
/// ahead than a wrong clock explains (<see cref="FutureDatedReadings.Margin"/>).
/// </para>
/// <para>
/// Time whose basal is not known (<see cref="PumpDelivered.UncountedTime"/>) depletes nothing and marks the estimate
/// <see cref="ReservoirEstimate.IsEstimated"/> and <see cref="ReservoirEstimate.IsUpperBound"/>: the true level is at most this.
/// The alert engine reads it as <see cref="ReservoirEstimate.IsUpperBound"/>, as it reads
/// <see cref="ReservoirEstimate.IsLowerBound"/>, so a reservoir rule is unknown where the bound cannot decide it.
/// </para>
/// <para>
/// The most basal that could have run in the uncounted time bounds the level from below
/// (<see cref="ReservoirEstimate.Floor"/>): the maximum basal rate in Loop's settings in force at the estimate's time
/// (<see cref="LoopMaximumBasalRate.AtAsync"/>), else the highest temp basal rate of the last <see cref="HighestRateWindow"/>.
/// </para>
/// </remarks>
internal sealed class ReservoirEstimationService(
    IPumpSnapshotRepository pumpSnapshots,
    IBolusRepository boluses,
    ITempBasalRepository tempBasals,
    InsulinDeliveryReader insulinDelivery,
    TimeProvider timeProvider,
    IActiveProfileResolver activeProfiles,
    ITherapySettingsRepository therapySettings,
    ProfileVersionCache versions,
    ILogger<ReservoirEstimationService> logger) : IReservoirEstimationService
{
    private static readonly TimeSpan HighestRateWindow = TimeSpan.FromDays(7);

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
            from: windowStart, to: asOf ?? now + FutureDatedReadings.Margin, device: null, source: null,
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
        foreach (var snapshot in snapshots.Where(HoldsLevel))
        {
            if (ReservoirDisplayFormat.IsLowerBound(snapshot.ReservoirDisplay))
            {
                newestBound ??= snapshot;
                continue;
            }
            anchor = snapshot;
            break;
        }

        if (anchor is null
            && snapshots is [var newest, ..]
            && CareLinkLevels.LeavesOut(newest, PumpLevel.Reservoir)
            && await pumpSnapshots.GetLastWithLevelAsync(newest, PumpLevel.Reservoir, ct) is { } last
            && last.Timestamp >= windowStart
            && HoldsLevel(last))
        {
            anchor = last;
        }

        if (anchor is null)
        {
            return newestBound is null
                ? null
                : new ReservoirEstimate(newestBound.Reservoir!.Value.ToDecimal(), IsLowerBound: true, IsEstimated: false, IsUpperBound: false, Floor: null);
        }

        if (await GetInsulinDeliveredAsync(anchor.Timestamp, now, ct) is not var (delivered, uncounted))
            return null;
        var estimate = Math.Max(anchor.Reservoir!.Value - delivered, 0);

        // A capped reading newer than the anchor proves the level is still at least
        // the bound; an estimate below it is stale bolus/basal accounting, not signal.
        if (newestBound is { } bound && bound.Timestamp > anchor.Timestamp && bound.Reservoir!.Value > estimate)
            return new ReservoirEstimate(bound.Reservoir.Value.ToDecimal(), IsLowerBound: true, IsEstimated: false, IsUpperBound: false, Floor: null);

        if (uncounted <= TimeSpan.Zero)
        {
            return new ReservoirEstimate(
                Math.Round(estimate.ToDecimal(), 1),
                IsLowerBound: false,
                IsEstimated: delivered >= EstimationEpsilon,
                IsUpperBound: false,
                Floor: null);
        }

        var exact = estimate.ToDecimal();
        var mostBasal = await MostBasalPerHourAsync(now, ct);
        return new ReservoirEstimate(
            RoundToTenth(exact, Math.Ceiling),
            IsLowerBound: false,
            IsEstimated: true,
            IsUpperBound: true,
            Floor: mostBasal is { } rate
                ? Math.Max(0m, RoundToTenth(exact - rate * uncounted.TotalHours.ToDecimal(), Math.Floor))
                : null);
    }

    private static bool HoldsLevel(PumpSnapshot snapshot) =>
        CareLinkLevels.ReservoirOf(snapshot).OrUnknown(ValueLimits.InsulinUnits) is not null;

    private static decimal RoundToTenth(decimal value, Func<decimal, decimal> toWhole) => toWhole(value * 10m) / 10m;

    /// <summary>The most a pump can run in an hour: Loop's maximum basal rate setting in force at <paramref name="now"/> where
    /// it records one, else the highest temp basal rate over <see cref="HighestRateWindow"/>, a momentary one
    /// (<see cref="TempBasal.IsMomentary"/>) left out. Null when neither is known.</summary>
    private async Task<decimal?> MostBasalPerHourAsync(DateTime now, CancellationToken ct)
    {
        var setting = await LoopMaximumBasalRate.AtAsync(activeProfiles, therapySettings, versions, now, ct);
        if (setting.OrUnknown(ValueLimits.InsulinUnits) is { } most and > 0)
            return most.ToDecimal();

        var recent = await tempBasals.GetAsync(
            from: now - HighestRateWindow, to: now, device: null, source: null,
            limit: RecordFetchLimit, offset: 0, descending: false, ct: ct);
        var highest = recent.Where(t => !t.IsMomentary).Max(t => t.DeliveredRate().OrUnknown(ValueLimits.InsulinUnits));
        return highest is > 0 ? highest.Value.ToDecimal() : null;
    }

    /// <returns>
    /// The insulin delivered over the window, and how much of it has basal that is not known
    /// (<see cref="PumpDelivered.UncountedTime"/>). Null when a record says more than a pump can deliver, since
    /// the reservoir would read as empty.
    /// </returns>
    private async Task<(double Delivered, TimeSpan Uncounted)?> GetInsulinDeliveredAsync(
        DateTime from, DateTime to, CancellationToken ct)
    {
        // The anchor reading already reflects a bolus stamped at the same instant
        // (uploaders write device status after treatments), so the window opens
        // just past it. An extended bolus that ran then left the reservoir only in part.
        var bolusRecords = await boluses.ReadActingAsync(
            from.AddMilliseconds(1), to, RecordFetchLimit, descending: false, ct);
        if (bolusRecords.Count >= RecordFetchLimit)
        {
            logger.LogWarning(
                "Bolus fetch returned exactly the fetch limit ({Limit}) for window {From:o}..{To:o}; " +
                "records were likely truncated and the reservoir estimate may be skewed",
                RecordFetchLimit, from, to);
        }
        var basal = await insulinDelivery.PumpDeliveredAsync(from, to, RecordFetchLimit, ct);
        if (basal.TempBasalsRead == RecordFetchLimit)
        {
            logger.LogWarning(
                "Temp basal fetch returned exactly the fetch limit ({Limit}) for window {From:o}..{To:o}; " +
                "records were likely truncated and the reservoir estimate may be skewed",
                RecordFetchLimit, StatisticsService.TempBasalReadStart(from), to);
        }

        if (bolusRecords.Any(b => !ValueLimits.IsWithin(b.Insulin, ValueLimits.InsulinUnits))
            || !ValueLimits.IsWithin(basal.BasalUnits, ValueLimits.InsulinUnits * MaxAnchorAge.TotalDays))
        {
            logger.LogWarning(
                "A record in window {From:o}..{To:o} says more insulin than a pump can deliver; the reservoir is unknown",
                from, to);
            return null;
        }

        return (basal.ExtendedBoluses.Split(bolusRecords).Sum(b => BolusDelivery.Of(b).UnitsWithin(from.ToMills(), to.ToMills())) + basal.BasalUnits, basal.UncountedTime);
    }
}
