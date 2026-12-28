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

/// <param name="Piece">
/// The piece of a temp basal record that delivers, or of a suspension where no record does: 0 U/h, with the scheduled
/// rate beside it. Null when none does.
/// </param>
/// <param name="IsUnknown">
/// Whether what runs is not known: the piece has no known rate, or none runs and the last one ended only because
/// <see cref="TempBasal.MaxDuration"/> passed, with no record of its end, or one that the reader may not see could run
/// (<see cref="VisibleHistory.BasalReadableFrom"/>). False with no piece means no temp basal runs.
/// </param>
public readonly record struct RunningTempBasal(TempBasal? Piece, bool IsUnknown);

/// <summary>
/// Reads the basal that runs now: the delivered piece that covers now
/// (<see cref="StatisticsService.ClipOverlappingTempBasals"/>), else a temp basal the loop enacted when it
/// uploads no temp basal records, else the schedule. Null when none of them gives a rate, and when the piece
/// that covers now has none: its delivery is unknown (<see cref="TempBasal.Rate"/>).
/// </summary>
/// <remarks>
/// A share is served the piece of a temp basal record or nothing. The database hides the suspensions and the
/// schedule from it, so an enacted temp could be one the pump did not run, and a time no record covers is unknown.
/// A suspension fills only the time no record of a known rate covers, so the rate of a record is the one its owner is
/// served, and where the owner is served a suspension over a record of no known rate, the share gets nothing. An
/// extended bolus that another source reports as a bolus differs (<see cref="ExtendedBolusCopies"/>): without the
/// schedule a share cannot tell that the two are one, so it is served a record that reports no scheduled rate as it is.
/// A share limited to the last 24 hours does not see a record that began before them. Where two sources overlap,
/// that can change which one <see cref="StatisticsService.ClipOverlappingTempBasals"/> ranks first, so its rate
/// can be the other source's, as for a history-clamped member.
/// </remarks>
public sealed class CurrentBasalReader(
    InsulinDeliveryReader insulinDelivery,
    IApsSnapshotRepository apsSnapshots,
    ICategoryReadContext categoryReadContext,
    TimeProvider timeProvider,
    ILogger<CurrentBasalReader> logger)
{
    /// <summary>How far back a temp basal still marks the tenant as a pump user.</summary>
    public static readonly TimeSpan PumpLookback = TimeSpan.FromHours(24);

    /// <summary>Some pumps step their basal by 0.025 units per hour.</summary>
    private const int RateDigits = 3;

    private const long MinuteMills = 60_000;

    private static readonly long CapMills = (long)TempBasal.MaxDuration.TotalMilliseconds;

    /// <summary>The longest temp basal a loop enacts.</summary>
    private static readonly TimeSpan LongestEnactedTemp = TimeSpan.FromHours(2);

    /// <summary>Every cycle of <see cref="LongestEnactedTemp"/> for a loop that runs each minute.</summary>
    private const int MaxCyclesOfEnactedTemp = 120;

    /// <summary>
    /// The basal at <paramref name="now"/>, for a caller that has read neither the records nor the newest loop cycle.
    /// A read that fails throws, so that a caller can tell it from an unknown basal.
    /// </summary>
    /// <remarks>
    /// The records are read over the window of <see cref="IIobCobReader.ReadInputsAsync"/>, because the window
    /// decides which of two overlapping sources ranks first.
    /// </remarks>
    public async Task<V4BasalStatus?> ReadAsync(long now, CancellationToken cancellationToken)
    {
        var (tempBasals, suspensions) = await ReadRecordsAsync(ActingWindowStart(now), now, cancellationToken);
        return await ReadAsync(
            tempBasals, suspensions, () => ReadNewestCycleAsync(now, cancellationToken), now, cancellationToken);
    }

    /// <summary>
    /// The temp basal the pump runs at <paramref name="at"/>: the piece <see cref="ReadAsync(long, CancellationToken)"/>
    /// serves, without its fallbacks to an enacted command and the schedule, which are no record of a temp basal.
    /// A piece whose record has no scheduled rate gets the schedule's at <paramref name="at"/>, as
    /// <see cref="ScheduledBasal.Under"/> serves it. Throws when the records cannot be read; a schedule that cannot be
    /// read leaves only the scheduled rate null.
    /// </summary>
    public async Task<RunningTempBasal> ReadRunningAsync(DateTime at, CancellationToken cancellationToken)
    {
        var now = at.ToMills();
        var (tempBasals, suspensions) = await ReadRecordsAsync(ActingWindowStart(now), now, cancellationToken);
        if (PieceAt(tempBasals, suspensions, now) is not { } piece)
        {
            var visibleFrom = categoryReadContext.HistoryVisibleFrom(timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
            return new RunningTempBasal(
                null,
                now < VisibleHistory.BasalReadableFrom(visibleFrom)
                || await EndedOnlyByTheCapAsync(tempBasals, suspensions, now, cancellationToken));
        }

        piece.ScheduledRate ??= await ReadScheduledRateAsync(now, cancellationToken);

        return new RunningTempBasal(piece, piece.DeliveredRate() is null);
    }

    /// <summary>
    /// The stored temp basal records to end at <paramref name="at"/> so that none delivers then: the one that delivers,
    /// then the one of another source that would take over from it, and so on. While a suspension stands over them, the
    /// ones that have an end and no known rate count too, because they run on after the resume. Empty when there is none.
    /// </summary>
    public async Task<IReadOnlyList<TempBasal>> ReadRunningRecordsAsync(DateTime at, CancellationToken cancellationToken)
    {
        var now = at.ToMills();
        var (tempBasals, suspensions) = await ReadRecordsAsync(ActingWindowStart(now), now, cancellationToken, stored: true);
        var running = new List<TempBasal>();
        while (running.Count < tempBasals.Count
            && (RecordAt(tempBasals, suspensions, now) ?? EndedRecordUnderSuspensionAt(tempBasals, now)) is { } record)
        {
            running.Add(record);
            tempBasals[tempBasals.IndexOf(record)] = record.WithSpan(record.StartMills, now);
        }

        return running;
    }

    /// <summary>
    /// The basal at <paramref name="now"/> from <paramref name="inputs"/> and <paramref name="newestCycle"/>
    /// (<see cref="ReadNewestCycleAsync"/>), both read at that instant. Null also when a read fails; a failed
    /// <paramref name="newestCycle"/> counts only where the basal depends on it.
    /// </summary>
    public async Task<V4BasalStatus?> ReadAsync(
        IobCobInputs inputs, Task<ApsSnapshot?> newestCycle, long now, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAsync(
                WithoutExtendedBoluses(inputs.TempBasals), inputs.Suspensions, () => newestCycle, now, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Error reading the current basal");
            return null;
        }
    }

    /// <summary>The newest cycle of the automated insulin delivery system; null when there is none.</summary>
    public async Task<ApsSnapshot?> ReadNewestCycleAsync(long now, CancellationToken cancellationToken) =>
        (await apsSnapshots.GetAsync(
            from: null, to: DeviceClockSkew.LatestCredible(now.ToUtcDateTime()), device: null, source: null,
            limit: 1, offset: 0, descending: true, ct: cancellationToken)).FirstOrDefault();

    /// <summary>Whether <paramref name="temps"/> hold one that ran in <see cref="PumpLookback"/>.</summary>
    public static bool HasRecentTempBasals(IEnumerable<TempBasal> temps, long now) =>
        StatisticsService.DeliveredWithin(temps, PumpSuspensions.None, now.ToUtcDateTime() - PumpLookback, now).Count > 0;

    private async Task<(List<TempBasal> TempBasals, PumpSuspensions Suspensions)> ReadRecordsAsync(
        long windowStart, long now, CancellationToken cancellationToken, bool stored = false)
    {
        var (from, to) = (windowStart.ToUtcDateTime(), now.ToUtcDateTime());
        var tempBasals = WithoutExtendedBoluses(stored
            ? await insulinDelivery.ReadStoredTempBasalsAsync(from, to, cancellationToken)
            : await insulinDelivery.ReadTempBasalsAsync(from, to, cancellationToken));
        var suspensions = categoryReadContext.IsShare
            ? PumpSuspensions.None
            : await insulinDelivery.ReadPumpSuspensionsAsync(from, to, cancellationToken);
        return (tempBasals, suspensions);
    }

    /// <summary>An extended bolus the pump gives beside its basal does not change the basal that runs.</summary>
    private static List<TempBasal> WithoutExtendedBoluses(IEnumerable<TempBasal> temps) =>
        [.. temps.Where(t => t.ExtendedBolusRate is null)];

    private static long ActingWindowStart(long now) => now - IIobCobReader.InsulinLookbackHours * LocalSlotBinning.HourMs;

    private async Task<double?> ReadScheduledRateAsync(long now, CancellationToken cancellationToken)
    {
        try
        {
            var schedule = await insulinDelivery.ReadBasalScheduleAsync(
                now.ToUtcDateTime(), (now + 1).ToUtcDateTime(), cancellationToken);
            return new ScheduledBasal(schedule.Segments, schedule.Overrides).At(now);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            logger.LogWarning(ex, "Error reading the scheduled basal rate; leaving it unknown");
            return null;
        }
    }

    private static TempBasal? PieceAt(List<TempBasal> tempBasals, PumpSuspensions suspensions, long now) =>
        StatisticsService
            .ClipOverlappingTempBasals(tempBasals, suspensions, now + 1)
            .FirstOrDefault(p => p.StartMills <= now && p.EndMills > now);

    private static TempBasal? RecordAt(List<TempBasal> tempBasals, PumpSuspensions suspensions, long now) =>
        PieceAt(tempBasals, suspensions, now) is { } piece ? RecordOf(piece, tempBasals) : null;

    /// <summary>One with no end does not run on after the suspension, so it is none.</summary>
    private static TempBasal? EndedRecordUnderSuspensionAt(List<TempBasal> tempBasals, long now) =>
        RecordAt(tempBasals, PumpSuspensions.None, now) is { EndMills: not null } record ? record : null;

    private static TempBasal? RecordOf(TempBasal piece, List<TempBasal> records) =>
        records.Find(t => t.Id == piece.Id && t.RecordStartMills == piece.RecordStartMills
            && (t.EndMills is null || t.EndMills > piece.StartMills));

    /// <summary>
    /// Whether the last piece before <paramref name="now"/>, where none runs, ended because
    /// <see cref="TempBasal.MaxDuration"/> passed since its record started, with no end of its own and no later record.
    /// </summary>
    /// <remarks>
    /// Read again around the newest record unless the records at <paramref name="now"/> hold all that could still run
    /// when it started, so that the answer stays the same until a new record comes. The clip runs to
    /// <paramref name="now"/>, since a suspension can have a recorded end after more than the longest run.
    /// </remarks>
    private async Task<bool> EndedOnlyByTheCapAsync(
        List<TempBasal> tempBasals, PumpSuspensions suspensions, long now, CancellationToken cancellationToken)
    {
        var newestTemp = tempBasals.Count > 0
            ? tempBasals.Max(t => t.StartMills)
            : (await insulinDelivery.ReadNewestTempBasalAsync(now.ToUtcDateTime(), cancellationToken))?.StartMills;
        var newestSuspension = suspensions.Until(now).Select(s => (long?)s.StartMills).Max();
        if (newestSuspension is null && !categoryReadContext.IsShare)
        {
            newestSuspension = (await insulinDelivery.ReadNewestPumpSuspensionAsync(now.ToUtcDateTime(), cancellationToken))
                ?.StartMills;
        }

        if (new[] { newestTemp, newestSuspension }.Max() is not { } newestStart)
        {
            return false;
        }

        if (newestStart < ActingWindowStart(now))
        {
            (tempBasals, suspensions) = await ReadRecordsAsync(newestStart, now, cancellationToken);
        }

        var last = StatisticsService.ClipOverlappingTempBasals(tempBasals, suspensions, now).MaxBy(p => p.EndMills);
        if (last is not { EndMills: { } end } || end != last.RecordStartMills + CapMills || newestStart >= end)
        {
            return false;
        }

        return RecordOf(last, tempBasals) is { } record
            ? record.EndMills is null
            : !suspensions.RecordedChanges.Contains(end);
    }

    private async Task<V4BasalStatus?> ReadAsync(
        List<TempBasal> tempBasals,
        PumpSuspensions suspensions,
        Func<Task<ApsSnapshot?>> newestCycle,
        long now,
        CancellationToken cancellationToken)
    {
        var piece = PieceAt(tempBasals, suspensions, now);
        var pumpRate = piece?.DeliveredRate();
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

        basal.ScheduledRate = basal.ScheduledRate is { } own ? ScaledRounding.Round(own, RateDigits) : null;
        basal.Rate = ScaledRounding.Round(basal.Rate, RateDigits);
        basal.ProfileName = ProfileAt(schedule, now) is { } profile ? ProfileDisplayName.Of(profile) : null;
        basal.HoldsUntilMills = Math.Min(
            basal.EndMills ?? long.MaxValue, NextScheduleChange(schedule, scheduled, now, holdLimit) ?? holdLimit);
        return basal;
    }

    private static V4BasalStatus BasalOfRecord(TempBasal piece, double rate, List<TempBasal> records)
    {
        var isExtendedBolus = piece.Origin == TempBasalOrigin.ExtendedBolus;
        return new V4BasalStatus
        {
            Rate = ScaledRounding.Round(rate, RateDigits),
            Origin = isExtendedBolus ? BasalDeliveryOrigin.Manual : piece.Origin.ToDeliveryOrigin(),
            IsExtendedBolus = isExtendedBolus,
            StartMills = piece.RecordStartMills,
            EndMills = RecordOf(piece, records) is { } record ? record.EndMills ?? EndFromACopy(record, records) : null,
        };
    }

    /// <summary>
    /// The end that another source's copy gives <paramref name="open"/>, a record with no end that runs now; null when
    /// none does. See <see cref="StatisticsService.ClipOverlappingTempBasals"/>.
    /// </summary>
    private static long? EndFromACopy(TempBasal open, List<TempBasal> records)
    {
        var longest = open.StartMills + CapMills;
        var end = StatisticsService.ClipOverlappingTempBasals(records, PumpSuspensions.None, longest)
            .Last(p => p.Id == open.Id && p.RecordStartMills == open.StartMills).EndMills;
        return end < longest ? end : null;
    }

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
