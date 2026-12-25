using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;

namespace Nocturne.Core.Clinical.Treatments;

/// <summary>
/// The ticks of an <see cref="IobCobSeries"/>, its <c>startTime</c> to its <c>endTime</c>, and every
/// bound its inputs are read over. Every reader of a series takes its bounds from here; a read may
/// reach further for another output it feeds, never less far.
/// </summary>
public sealed record IobCobSeriesWindow(long FirstTick, long LastTick, long IntervalMs)
{
    /// <summary>
    /// Where boluses are read from: <see cref="IIobCobReader.InsulinLookbackHours"/> before the first tick. An
    /// extended bolus still running then is read as well, however long before it started.
    /// </summary>
    public long InsulinReadStart => FirstTick - IIobCobReader.InsulinLookbackHours * LocalSlotBinning.HourMs;

    /// <summary>
    /// Where carb intakes are read from: <see cref="DailyProfileCalculator.ActingMs"/> before the first tick, which
    /// covers the time a carb entry is on board.
    /// </summary>
    public long CarbReadStart => FirstTick - DailyProfileCalculator.ActingMs;

    /// <summary>
    /// Where temp basals are read from: <see cref="StatisticsService.TempBasalReadStart"/> of
    /// <see cref="InsulinReadStart"/>, so a temp that began before the look-back and still ran in
    /// it is read.
    /// </summary>
    public long TempBasalReadStart =>
        StatisticsService.TempBasalReadStart(InsulinReadStart.ToUtcDateTime()).ToMills();

    private readonly long? _readEnd;

    /// <summary>
    /// Where treatments are read to: the last tick, after which none counts, or later for a caller
    /// whose other outputs read the same records further.
    /// </summary>
    public long ReadEnd
    {
        get => _readEnd is { } end ? Math.Max(end, LastTick) : LastTick;
        init => _readEnd = value > LastTick
            ? value
            : value == LastTick
                ? null
                : throw new ArgumentOutOfRangeException(nameof(ReadEnd), value, "Treatments are read at least to the last tick.");
    }

    /// <summary>The least <see cref="TreatmentLimit"/>, and the limit of a reading at one time.</summary>
    public const int MinimumTreatmentLimit = 12_000;

    /// <summary>
    /// The most boluses, and the most carb intakes, a read takes: at least two for each minute read, which leaves
    /// room beside a loop that doses on every reading of a one-minute sensor. A read that meets its limit loses
    /// treatments, and insulin on board is then too low where they are missing.
    /// </summary>
    public int TreatmentLimit =>
        (int)Math.Clamp(2 * (ReadEnd - InsulinReadStart) / LocalSlotBinning.MinuteMs, MinimumTreatmentLimit, int.MaxValue);

    /// <summary>
    /// Where APS and pump snapshots are read from: <see cref="DeviceReportedValues.RecencyThresholdMs"/>
    /// before the first tick, the oldest snapshot that can still hold at it.
    /// </summary>
    public long DeviceReadStart => FirstTick - DeviceReportedValues.RecencyThresholdMs;

    /// <summary>
    /// Where APS and pump snapshots are read to: <see cref="DeviceClockSkew.ToleranceMs"/>
    /// past the last tick, which a live tick admits.
    /// </summary>
    public long DeviceReadEnd => LastTick + DeviceClockSkew.ToleranceMs;

    /// <summary>
    /// Where the therapy timeline and the overrides that scale the scheduled basal start: the
    /// look-back, as <see cref="IobCobSeries.Build"/> reads them under every chunk of insulin on board.
    /// </summary>
    public long TherapyStart => InsulinReadStart;

    /// <summary>
    /// Where the therapy timeline ends, exclusive: past the last tick, since the carb delay reads the insulin activity
    /// at the time the carbs will be absorbed, under the settings in force then.
    /// </summary>
    public long TimelineEnd => LastTick + 1 + DailyProfileCalculator.ActingMs;

    /// <summary>Where the scheduled basal ends, exclusive: no insulin past the last tick is read.</summary>
    public long ScheduleEnd => LastTick + 1;

    /// <summary>Where the overrides that scale the scheduled basal are read to, inclusive.</summary>
    public long OverrideEnd => LastTick;
}
