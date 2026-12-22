using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Clinical.Treatments;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// Reads the basal that runs now: the delivered piece that covers now
/// (<see cref="StatisticsService.ClipOverlappingTempBasals"/>), else a temp basal the loop enacted when it
/// uploads no temp basal records, else the schedule. Null when none of them gives a rate, and when the piece
/// that covers now has none: its delivery is unknown (<see cref="TempBasal.Rate"/>). Null also when a read fails.
/// The rates are not rounded.
/// </summary>
/// <remarks>
/// A share is served the piece of a temp basal record or nothing. The database hides the suspensions and the
/// schedule from it, so an enacted temp could be one the pump did not run, and a time no record covers is unknown.
/// A suspension fills only the time no record covers, so the piece of a record is the one its owner is served.
/// A share limited to the last 24 hours does not see a record that began before them. Where two sources overlap,
/// that can change which one <see cref="StatisticsService.ClipOverlappingTempBasals"/> ranks first, so its rate
/// can be the other source's, as for a history-clamped member.
/// </remarks>
public sealed class CurrentBasalReader(
    InsulinDeliveryReader insulinDelivery,
    IApsSnapshotRepository apsSnapshots,
    ICategoryReadContext categoryReadContext,
    ILogger<CurrentBasalReader> logger)
{
    /// <summary>How far back a temp basal still marks the tenant as a pump user.</summary>
    public static readonly TimeSpan PumpLookback = TimeSpan.FromHours(24);

    private const long MinuteMills = 60_000;

    /// <summary>The longest temp basal a loop enacts.</summary>
    private static readonly TimeSpan LongestEnactedTemp = TimeSpan.FromHours(2);

    /// <summary>Every cycle of <see cref="LongestEnactedTemp"/> for a loop that runs each minute.</summary>
    private const int MaxCyclesOfEnactedTemp = 120;

    /// <summary>
    /// The basal at <paramref name="now"/>, for a caller that has read neither the records nor the newest loop cycle.
    /// </summary>
    /// <remarks>
    /// The records are read over the window of <see cref="IIobCobReader.ReadInputsAsync"/>, because the window
    /// decides which of two overlapping sources ranks first.
    /// </remarks>
    public async Task<V4BasalStatus?> ReadAsync(long now, CancellationToken cancellationToken)
    {
        try
        {
            var to = now.ToUtcDateTime();
            var from = to.AddMilliseconds(-DailyProfileCalculator.ActingMs);
            var tempBasals = (await insulinDelivery.ReadTempBasalsAsync(from, to, cancellationToken)).ToList();
            var suspensions = categoryReadContext.IsShare
                ? PumpSuspensions.None
                : await insulinDelivery.ReadPumpSuspensionsAsync(from, to, cancellationToken);
            return await ReadAsync(
                tempBasals, suspensions, () => ReadNewestCycleAsync(now, cancellationToken), now, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Unknown(ex);
        }
    }

    /// <summary>
    /// The basal at <paramref name="now"/> from <paramref name="inputs"/> and <paramref name="newestCycle"/>
    /// (<see cref="ReadNewestCycleAsync"/>), both read at that instant.
    /// </summary>
    public async Task<V4BasalStatus?> ReadAsync(
        IobCobInputs inputs, ApsSnapshot? newestCycle, long now, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAsync(
                inputs.TempBasals, inputs.Suspensions, () => Task.FromResult(newestCycle), now, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Unknown(ex);
        }
    }

    /// <summary>The newest cycle of the automated insulin delivery system; null when there is none or the read fails.</summary>
    public async Task<ApsSnapshot?> ReadNewestCycleAsync(long now, CancellationToken cancellationToken)
    {
        try
        {
            return (await apsSnapshots.GetAsync(
                from: null, to: DeviceClockSkew.LatestCredible(now.ToUtcDateTime()), device: null, source: null,
                limit: 1, offset: 0, descending: true, ct: cancellationToken)).FirstOrDefault();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Error reading the newest loop cycle");
            return null;
        }
    }

    /// <summary>Whether <paramref name="temps"/> hold one that ran in <see cref="PumpLookback"/>.</summary>
    public static bool HasRecentTempBasals(IEnumerable<TempBasal> temps, long now) =>
        StatisticsService.DeliveredWithin(temps, PumpSuspensions.None, now.ToUtcDateTime() - PumpLookback, now).Count > 0;

    private V4BasalStatus? Unknown(Exception ex)
    {
        logger.LogWarning(ex, "Error reading the current basal");
        return null;
    }

    private async Task<V4BasalStatus?> ReadAsync(
        List<TempBasal> tempBasals,
        PumpSuspensions suspensions,
        Func<Task<ApsSnapshot?>> newestCycle,
        long now,
        CancellationToken cancellationToken)
    {
        var piece = StatisticsService
            .ClipOverlappingTempBasals(tempBasals, suspensions, now + 1)
            .FirstOrDefault(p => p.StartMills <= now && p.EndMills > now);
        var pumpRate = piece?.Origin == TempBasalOrigin.Suspended ? 0 : piece?.Rate;
        if (piece is not null && pumpRate is null)
        {
            return null;
        }

        var holdLimit = now + DeviceReportedValues.RecencyThresholdMs;
        if (categoryReadContext.IsShare)
        {
            if (piece is null)
            {
                return null;
            }

            var recorded = BasalOfRecord(piece, pumpRate!.Value, tempBasals);
            recorded.HoldsUntilMills = Math.Min(recorded.EndMills ?? long.MaxValue, holdLimit);
            return recorded;
        }

        var schedule = await insulinDelivery.ReadBasalScheduleAsync(
            now.ToUtcDateTime(), (holdLimit + 1).ToUtcDateTime(), cancellationToken);
        var scheduled = new ScheduledBasal(schedule.Segments, schedule.Overrides);

        var basal = pumpRate is { } delivered
            ? BasalOfRecord(piece!, delivered, tempBasals)
            : await ReadEnactedTempAsync(tempBasals, newestCycle, now, cancellationToken) is { } enacted
                ? new V4BasalStatus
                {
                    Rate = enacted.Rate,
                    Origin = BasalDeliveryOrigin.Algorithm,
                    ScheduledRate = scheduled.At(now),
                    StartMills = enacted.StartMills,
                    EndMills = enacted.EndMills,
                }
                : scheduled.At(now) is { } rate
                    ? new V4BasalStatus { Rate = rate, Origin = BasalDeliveryOrigin.Inferred, ScheduledRate = rate }
                    : null;
        if (basal is null)
        {
            return null;
        }

        if (piece is not null)
        {
            basal.ScheduledRate = scheduled.Under(piece, now);
        }

        basal.ProfileName = ProfileAt(schedule, now);
        basal.HoldsUntilMills = Math.Min(
            basal.EndMills ?? long.MaxValue, NextScheduleChange(schedule, scheduled, now, holdLimit) ?? holdLimit);
        return basal;
    }

    private static V4BasalStatus BasalOfRecord(TempBasal piece, double rate, List<TempBasal> records) =>
        new()
        {
            Rate = rate,
            Origin = piece.Origin.ToDeliveryOrigin(),
            StartMills = piece.RecordStartMills,
            EndMills = records.Find(t => t.Id == piece.Id && t.StartMills == piece.RecordStartMills)?.EndMills,
        };

    private static string? ProfileAt(ProfileBasalSchedule schedule, long mills) =>
        schedule.Segments.FirstOrDefault(s => s.StartMills <= mills && s.EndMills > mills).ProfileName;

    /// <summary>When the scheduled rate or the profile first differs from the one at <paramref name="now"/>, up to <paramref name="until"/>.</summary>
    private static long? NextScheduleChange(ProfileBasalSchedule schedule, ScheduledBasal scheduled, long now, long until)
    {
        var current = (scheduled.At(now), ProfileAt(schedule, now));
        return schedule.Segments.SelectMany(s => new[] { s.StartMills, s.EndMills })
            .Concat(schedule.Overrides.SelectMany(o => new[] { o.Start, o.End }))
            .Where(t => t > now && t <= until)
            .Order()
            .Select(t => (long?)t)
            .FirstOrDefault(t => (scheduled.At(t!.Value), ProfileAt(schedule, t.Value)) != current);
    }

    private readonly record struct EnactedTemp(double Rate, long StartMills, long EndMills);

    /// <summary>
    /// The temp basal of the newest command a loop enacted, while it runs, for a loop that uploads its
    /// cycles and no treatments. A command with no length cancels, so nothing runs. Null for a tenant with temp
    /// basal records in <see cref="PumpLookback"/>.
    /// </summary>
    private async Task<EnactedTemp?> ReadEnactedTempAsync(
        List<TempBasal> tempBasals, Func<Task<ApsSnapshot?>> readNewestCycle, long now, CancellationToken cancellationToken)
    {
        var from = now.ToUtcDateTime() - LongestEnactedTemp;
        if (HasRecentTempBasals(tempBasals, now)
            || await readNewestCycle() is not { } newestCycle
            || newestCycle.Timestamp < from)
        {
            return null;
        }

        var newest = CommandsTemp(newestCycle)
            ? newestCycle
            : (await apsSnapshots.GetAsync(
                from: from, to: newestCycle.Timestamp, device: null, source: null,
                limit: MaxCyclesOfEnactedTemp, offset: 0, descending: true, ct: cancellationToken))
                .FirstOrDefault(CommandsTemp);
        if (newest is not { EnactedRate: { } rate, EnactedDuration: { } minutes and > 0 })
        {
            return null;
        }

        var start = ApsStoredColumns.EnactedMills(newest, DeviceClockSkew.LatestCredible(now.ToUtcDateTime()));
        var end = start + minutes * MinuteMills;
        return end > now ? new EnactedTemp(rate, start, end) : null;
    }

    private static bool CommandsTemp(ApsSnapshot cycle) =>
        cycle is { Enacted: true, EnactedRate: not null, EnactedDuration: not null };
}
