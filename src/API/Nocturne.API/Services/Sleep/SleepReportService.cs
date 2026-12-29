using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Sleep;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Sleep.Report;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Sleep;

/// <summary>
/// Orchestrates sleep report data by combining session records with CGM readings
/// and delegating all computation to <see cref="SleepReportCalculator"/>.
/// </summary>
/// <remarks>
/// Overnight TIR and hypo events use the clinical consensus bands, not the profile's
/// personal target, so they agree with every other report. Glucose is the canonical stream
/// (<see cref="GlucoseStreams.Canonical"/>), as the other reports read it, so a
/// reading posted by two uploaders counts once. Weekly buckets start on <see cref="CallerWeekStart"/>.
/// </remarks>
public class SleepReportService : ISleepReportService
{
    /// <summary>
    /// The most of one session glucose is read for. A longer one is no night but a record left open.
    /// </summary>
    internal static readonly TimeSpan LongestNight = TimeSpan.FromHours(24);

    private readonly ISleepSessionRepository _sessions;
    private readonly ISensorGlucoseRepository _glucose;
    private readonly IPatientRecordRepository _patientRecord;
    private readonly CallerWeekStart _weekStart;
    private readonly TimeProvider _time;
    private readonly ILogger<SleepReportService> _logger;

    public SleepReportService(
        ISleepSessionRepository sessions,
        ISensorGlucoseRepository glucose,
        IPatientRecordRepository patientRecord,
        CallerWeekStart weekStart,
        TimeProvider timeProvider,
        ILogger<SleepReportService> logger)
    {
        _sessions = sessions;
        _glucose  = glucose;
        _patientRecord = patientRecord;
        _weekStart = weekStart;
        _time = timeProvider;
        _logger   = logger;
    }

    /// <summary>
    /// Resolves the normative stage reference ranges for the current tenant's patient, using their
    /// date of birth (age) and biological sex. Falls back to adult-female norms when the record is
    /// absent or those fields are unset.
    /// </summary>
    private async Task<SleepStageReferenceRangeSet> ResolveReferenceRangesAsync(CancellationToken ct)
    {
        var record = await _patientRecord.GetAsync(ct);
        var age = record?.DateOfBirth is { } dob
            ? PatientAge.InYears(dob, DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime))
            : (int?)null;
        return SleepStageReferenceRangeSet.Resolve(age, record?.Sex);
    }

    /// <inheritdoc/>
    public async Task<SleepSingleNightReport?> GetSingleNightReportAsync(
        Guid sessionId,
        CancellationToken ct = default)
    {
        var session = await _sessions.GetSessionByIdAsync(sessionId, ct);
        if (session is null)
            return null;

        return await BuildSingleNightReportAsync(session, ct);
    }

    /// <inheritdoc/>
    public async Task<SleepSingleNightReport?> GetSingleNightReportByDateAsync(
        DateOnly displayDate,
        CancellationToken ct = default)
    {
        // A night displayed on `displayDate` starts (in its own timezone) between
        // noon that day and noon the next — so its UTC StartTime can land anywhere
        // from the previous day to two days out once timezone offsets are applied.
        // Query that padded window, then match on the same noon-rule night key the
        // trends report buckets by.
        // Kind=Utc so Npgsql accepts the bounds against timestamptz (same normalization
        // GetTrends applies); the ±1–2 day padding absorbs any timezone offset when the
        // session's own timezone shifts its night key.
        var midnight   = DateTime.SpecifyKind(displayDate.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
        var sessions = await _sessions.GetSessionsAsync(
            from:              midnight.AddDays(-1),
            to:                midnight.AddDays(2),
            type:              null,
            source:            null,
            limit:             int.MaxValue,
            offset:            0,
            descending:        false,
            includeStages:     true,
            cancellationToken: ct);

        var session = SleepReportCalculator.DeduplicateToOnePerNight(sessions)
            .FirstOrDefault(s => SleepReportCalculator.NightDate(s) == displayDate);
        if (session is null)
            return null;

        return await BuildSingleNightReportAsync(session, ct);
    }

    private async Task<IReadOnlyList<SensorGlucose>> ReadCanonicalGlucoseAsync(
        DateTime from, DateTime to, CancellationToken ct)
    {
        var raw = await _glucose.GetForAnalyticsAsync(
            from:           from,
            to:             to,
            device:         null,
            source:         null,
            limit:          int.MaxValue,
            offset:         0,
            descending:     false,
            afterTimestamp: null,
            afterId:        null,
            ct:             ct,
            streams:        GlucoseStreams.Canonical);
        return raw.ToList();
    }

    private async Task<SleepSingleNightReport> BuildSingleNightReportAsync(
        SleepSession session,
        CancellationToken ct)
    {
        var (glucoseFrom, glucoseTo) = GlucoseWindow(session, session.StartTime);
        var glucoseReadings = await ReadCanonicalGlucoseAsync(glucoseFrom, glucoseTo, ct);

        var thresholds = new GlycemicThresholds();
        var stages    = session.Stages ?? [];
        var breakdown = SleepReportCalculator.ComputeStageBreakdown(session);
        breakdown.ReferenceRanges = await ResolveReferenceRangesAsync(ct);
        var tir       = SleepReportCalculator.ComputeOvernightTir(session, glucoseReadings, thresholds);
        var hypos     = SleepReportCalculator.ComputeHypoEvents(session, glucoseReadings, stages, thresholds);
        var dawn      = SleepReportCalculator.ComputeDawnPhenomenon(session, glucoseReadings);
        var wakeEvents = SleepReportCalculator.ComputeWakeEvents(session, stages, glucoseReadings);
        var (score, scoreSource) = SleepReportCalculator.ResolveScore(session, hypos.Count, breakdown);

        return new SleepSingleNightReport
        {
            Session        = session,
            Score          = score,
            ScoreSource    = scoreSource ?? SleepScoreSource.Computed,
            StageBreakdown = breakdown,
            OvernightTir   = tir,
            HypoEvents     = hypos,
            DawnPhenomenon = dawn,
            WakeEvents     = wakeEvents,
        };
    }

    private static (DateTime From, DateTime To) GlucoseWindow(SleepSession session, DateTime earliest)
    {
        var from = session.StartTime < earliest ? earliest : session.StartTime;
        var to = session.EndTime - from > LongestNight ? from + LongestNight : session.EndTime;
        return (from, to < from ? from : to);
    }

    /// <inheritdoc/>
    public async Task<SleepTrendsReport> GetTrendsReportAsync(
        DateTime from,
        DateTime to,
        SleepSource? source = null,
        TimeZoneInfo? zone = null,
        CancellationToken ct = default)
    {
        var localDays = zone is { } tenantZone
            ? LocalSlotBinning.LocalDays(from, to, tenantZone)
            : LocalSlotBinning.UtcDays(from, to);
        var days = localDays.Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList();
        var allSessions = await _sessions.GetSessionsAsync(
            from:              from,
            to:                to,
            type:              null,
            source:            source,
            limit:             int.MaxValue,
            offset:            0,
            descending:        false,
            cancellationToken: ct);

        var daysInRange = days.Count;
        var referenceRanges = await ResolveReferenceRangesAsync(ct);

        if (!allSessions.Any())
            return new SleepTrendsReport
            {
                Days = days,
                Summary = SleepReportCalculator.ComputeTrendsSummary([], daysInRange, referenceRanges),
            };

        IReadOnlyList<SleepSession> sessions = source is null
            ? SleepReportCalculator.DeduplicateToOnePerNight(allSessions)
            : (IReadOnlyList<SleepSession>)allSessions.ToList();

        // A session that began before the range is read from a night before it at the earliest.
        var earliest = from - DateTime.MinValue > LongestNight ? from - LongestNight : from;
        var windows = sessions.Select(s => (Session: s, Glucose: GlucoseWindow(s, earliest))).ToList();
        var allGlucose = await ReadCanonicalGlucoseAsync(
            windows.Min(w => w.Glucose.From), windows.Max(w => w.Glucose.To), ct);

        // Slice the (date-range-bounded) glucose set per night so each night's
        // computation scans only its own window, not every reading in the range.
        var thresholds = new GlycemicThresholds();
        var nights = windows
            .Select(w =>
            {
                var first = SortedSearch.FirstEndingAfter(allGlucose, w.Glucose.From.Ticks - 1, static g => g.Timestamp.Ticks);
                var nightGlucose = allGlucose.Skip(first).TakeWhile(g => g.Timestamp <= w.Glucose.To).ToList();
                return SleepReportCalculator.ComputeNightSummary(w.Session, nightGlucose, thresholds);
            })
            .ToList();
        var summary = SleepReportCalculator.ComputeTrendsSummary(nights, daysInRange, referenceRanges);
        var weeks   = localDays.Count == 0
            ? []
            : SleepReportCalculator.ComputeWeekSummaries(
                nights, localDays[0], localDays[^1], await _weekStart.ResolveAsync(ct));

        return new SleepTrendsReport
        {
            Days    = days,
            Nights  = nights,
            Weeks   = weeks,
            Summary = summary,
        };
    }
}
