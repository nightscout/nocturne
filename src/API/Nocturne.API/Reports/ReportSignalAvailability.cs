using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Health;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Reports;

/// <summary>
/// Whether each signal of the workspace has data in the last <paramref name="Hours"/> hours: the hours read, which for a
/// history-clamped caller are at most the 24 it may read.
/// </summary>
public sealed record CustomReportSignalAvailability(
    [property: Required] int Hours,
    [property: Required] IReadOnlyList<CustomReportSignalPresence> Signals);

/// <summary>One signal's availability.</summary>
/// <param name="Signal">The id of the signal in the workspace.</param>
/// <param name="State">
/// <c>data</c>: one of its sources has a record in the range the caller can read. <c>none</c>: none has.
/// <c>noAccess</c>: the caller holds the scopes of none of its cells, or of none of its sources, so nothing was read.
/// </param>
public sealed record CustomReportSignalPresence([property: Required] string Signal, [property: Required] string State);

/// <summary>
/// Records a signal draws. Its query reads one indexed row at most, under the caller's own context, so row level
/// security decides what it sees.
/// </summary>
/// <param name="Id">A name for the source, unique among <see cref="ReportDataSources"/>.</param>
/// <param name="Scopes">
/// The read scopes a caller must hold for the source to be asked about: those its records are served under, as the
/// datasets that draw it check them. A signal may draw a source its own cell does not need (insulin on board draws
/// the loop's snapshots, which need <c>devices.read</c>); without that scope the source is not asked, so whether the
/// table has rows is not told.
/// </param>
/// <param name="AnyInAsync">
/// Whether the source has a record in [from, to): a span by overlap, a lab result by the local days of the zone, as
/// <see cref="Datasets.LabHbA1cDataset"/> reads them, anything else by its time.
/// </param>
internal sealed record ReportDataSource(
    string Id,
    IReadOnlyList<string> Scopes,
    Func<NocturneDbContext, ReportSourceRepositories, DateTime, DateTime, TimeZoneInfo, CancellationToken, Task<bool>> AnyInAsync);

/// <summary>The sources the workspace's signals draw (<see cref="ReportWorkspace.SignalSpec"/>).</summary>
internal static class ReportDataSources
{
    public static readonly ReportDataSource SensorGlucose = new("sensorGlucose", [Scope.GlucoseRead],
        (db, _, from, to, _, ct) => Canonical(db).AnyAsync(e => e.Timestamp >= from && e.Timestamp < to, ct));

    public static readonly ReportDataSource BgChecks = new("bgChecks", [Scope.GlucoseRead],
        (db, _, from, to, _, ct) => db.BGChecks.AnyAsync(e => e.Glucose > 0 && e.Timestamp >= from && e.Timestamp < to, ct));

    public static readonly ReportDataSource Boluses = new("boluses", [Scope.TreatmentsRead],
        (db, _, from, to, _, ct) => db.Boluses.AnyAsync(e => e.Timestamp >= from && e.Timestamp < to, ct));

    public static readonly ReportDataSource Carbs = new("carbs", [Scope.TreatmentsRead],
        (db, _, from, to, _, ct) => db.CarbIntakes.AnyAsync(e => e.Timestamp >= from && e.Timestamp < to, ct));

    public static readonly ReportDataSource BasalInjections = new("basalInjections", [Scope.TreatmentsRead],
        (db, _, from, to, _, ct) => db.BasalInjections.AnyAsync(e => e.Timestamp >= from && e.Timestamp < to, ct));

    public static readonly ReportDataSource TempBasals = new("tempBasals", [Scope.TreatmentsRead],
        (db, _, from, to, _, ct) =>
            db.TempBasals
                .OverlapsWindow(e => e.Timestamp, e => e.EndTimestamp, from, to, OverlapEdges.BothExcluded)
                .AnyAsync(ct));

    public static readonly ReportDataSource ProfileActivations = new("profileActivations", [Datasets.StateSpansDataset.ScopeOf(ReportSpanKind.Profile)],
        (db, _, from, to, _, ct) =>
            db.ProfileActivations
                .OverlapsWindow(e => e.Timestamp, e => e.EndTimestamp, from, to, OverlapEdges.BothExcluded)
                .AnyAsync(ct));

    public static readonly ReportDataSource ApsSnapshots = new("apsSnapshots", [Scope.DevicesRead],
        (db, _, from, to, _, ct) => db.ApsSnapshots.AnyAsync(e => e.Timestamp >= from && e.Timestamp < to, ct));

    public static readonly ReportDataSource PumpSnapshots = new("pumpSnapshots", [Scope.DevicesRead],
        (db, _, from, to, _, ct) => db.PumpSnapshots.AnyAsync(e => e.Timestamp >= from && e.Timestamp < to, ct));

    public static readonly ReportDataSource UploaderSnapshots = new("uploaderSnapshots", [Scope.DevicesRead],
        (db, _, from, to, _, ct) => db.UploaderSnapshots.AnyAsync(e => e.Timestamp >= from && e.Timestamp < to, ct));

    public static readonly ReportDataSource HeartRate = new("heartRates", [Scope.HeartRateRead],
        async (_, r, from, to, _, ct) => await r.Heart.AnyObservedInAsync(
            from, to, await r.HealthSources.HiddenAsync(HealthMetric.HeartRate, from, to, ct), ct));

    public static readonly ReportDataSource StepCount = new("stepCounts", [Scope.StepCountRead],
        async (_, r, from, to, _, ct) => await r.Steps.AnyObservedInAsync(
            from, to, await r.HealthSources.HiddenAsync(HealthMetric.Steps, from, to, ct), ct));

    public static readonly ReportDataSource FluidIntake = new("fluidIntakes", [Scope.FoodRead],
        (_, r, from, to, _, ct) => r.Fluids.AnyObservedInAsync(from, to, ct));

    public static readonly ReportDataSource SleepSession = new("sleepSessions", [Scope.SleepRead],
        (_, r, from, to, _, ct) => r.Sleep.AnySessionOverlappingAsync(from, to, ct));

    public static readonly ReportDataSource PumpModeSpans = SpansOf("pumpModeSpans", ReportSpanKind.PumpMode, StateSpanCategory.PumpMode);
    public static readonly ReportDataSource OverrideSpans = SpansOf("overrideSpans", ReportSpanKind.Override, StateSpanCategory.Override);
    public static readonly ReportDataSource ActivitySpans = SpansOf("activitySpans", ReportSpanKind.Activity, [.. StateSpanCategories.DrawnActivities]);
    public static readonly ReportDataSource TemporaryTargetSpans = SpansOf("temporaryTargetSpans", ReportSpanKind.TemporaryTarget, StateSpanCategory.TemporaryTarget);
    public static readonly ReportDataSource PumpConnectivitySpans = SpansOf("pumpConnectivitySpans", ReportSpanKind.PumpConnectivity, StateSpanCategory.PumpConnectivity);
    public static readonly ReportDataSource DataExclusionSpans = SpansOf("dataExclusionSpans", ReportSpanKind.DataExclusion, StateSpanCategory.DataExclusion);
    public static readonly ReportDataSource MotionSpans = SpansOf("motionSpans", ReportSpanKind.Motion, StateSpanCategory.Motion);

    public static readonly ReportDataSource SensorEvents = DeviceEventsOf("sensorEvents", ReportDeviceEventGroup.Sensor);
    public static readonly ReportDataSource SiteEvents = DeviceEventsOf("siteEvents", ReportDeviceEventGroup.Site);
    public static readonly ReportDataSource PumpEvents = DeviceEventsOf("pumpEvents", ReportDeviceEventGroup.Pump);

    public static readonly ReportDataSource SystemEvents = new("systemEvents", [Scope.DevicesRead],
        (db, _, from, to, _, ct) =>
        {
            var (start, end) = (ReportTime.Mills(from), ReportTime.Mills(to));
            return db.SystemEvents.AnyAsync(e => e.Mills >= start && e.Mills < end, ct);
        });

    public static readonly ReportDataSource Trackers = new("trackers", [Scope.AlertsRead],
        (_, r, from, to, _, ct) => r.Trackers.AnyRunInAsync(from, to, ct));

    public static readonly ReportDataSource SleepStage = new("sleepStages", [Scope.SleepRead],
        (_, r, from, to, _, ct) => r.Sleep.AnyStageOverlappingAsync(from, to, ct));

    public static readonly ReportDataSource SleepBiometrics = new("sleepBiometrics", [Scope.SleepRead, Scope.HeartRateRead],
        (_, r, from, to, _, ct) => r.Sleep.AnyBiometricSampleInAsync(from, to, ct));

    public static readonly ReportDataSource LabHbA1c = new("labHbA1c", [Scope.GlucoseRead],
        (db, _, from, to, zone, ct) =>
        {
            var (start, end) = Datasets.LabHbA1cDataset.StoredDays(ReportTime.Utc(from), ReportTime.Utc(to), zone);
            return db.LabHbA1cResults.AnyAsync(e => e.MeasuredAt >= start && e.MeasuredAt < end, ct);
        });

    public static readonly ReportDataSource BodyWeight = new("bodyWeights", [Scope.TherapyRead],
        (_, r, from, to, _, ct) => r.Weight.AnyMeasuredInAsync(from, to, BodyWeightMeasure.Weight, ct));

    public static readonly ReportDataSource BodyFat = new("bodyFat", [Scope.TherapyRead],
        (_, r, from, to, _, ct) => r.Weight.AnyMeasuredInAsync(from, to, BodyWeightMeasure.BodyFat, ct));

    public static readonly ReportDataSource LeanMass = new("leanMass", [Scope.TherapyRead],
        (_, r, from, to, _, ct) => r.Weight.AnyMeasuredInAsync(from, to, BodyWeightMeasure.LeanMass, ct));

    public static readonly ReportDataSource AlertExcursions = new("alertExcursions", [Scope.AlertsRead],
        (db, _, from, to, _, ct) =>
            db.AlertExcursions.OfCondition()
                .OverlapsWindow(e => e.StartedAt, e => e.EndedAt, from, to, OverlapEdges.BothExcluded)
                .AnyAsync(ct));

    public static readonly ReportDataSource AlertInstances = new("alertInstances", [Scope.AlertsRead],
        (db, _, from, to, _, ct) => db.AlertInstances.OfCondition().AnyAsync(e => e.TriggeredAt >= from && e.TriggeredAt < to, ct));

    public static readonly ReportDataSource Dnd = new("dndWindows", [Scope.AlertsRead],
        (_, r, from, to, _, ct) => r.Dnd.AnyOverlappingAsync(from, to, ct));

    public static readonly ReportDataSource SensorTrendRates = new("sensorTrendRates", [Scope.GlucoseRead],
        (db, _, from, to, _, ct) => Canonical(db).AnyAsync(e => e.Timestamp >= from && e.Timestamp < to && e.TrendRate != null, ct));

    public static readonly ReportDataSource SensorNoise = new("sensorNoise", [Scope.GlucoseRead],
        (db, _, from, to, _, ct) => Canonical(db).AnyAsync(e => e.Timestamp >= from && e.Timestamp < to && e.Noise != null, ct));

    public static readonly ReportDataSource MeterGlucose = new("meterGlucose", [Scope.GlucoseRead],
        (db, _, from, to, _, ct) => db.MeterGlucose.AnyAsync(e => e.Mgdl > 0 && e.Timestamp >= from && e.Timestamp < to, ct));

    public static readonly ReportDataSource CompressionLows = new("compressionLows", [Scope.GlucoseRead],
        (db, _, from, to, _, ct) =>
        {
            var (start, end) = (ReportTime.Mills(from), ReportTime.Mills(to));
            return db.CompressionLowSuggestions
                .OverlapsWindow(e => e.StartMills, e => e.EndMills, start, end, OverlapEdges.BothExcluded)
                .AnyAsync(ct);
        });

    /// <summary>
    /// The readings of the canonical stream with a usable value. Time under a data exclusion span still counts:
    /// the chart draws those readings, so a signal over them has data.
    /// </summary>
    private static IQueryable<SensorGlucoseEntity> Canonical(NocturneDbContext db) =>
        db.SensorGlucose.ExcludeDuplicates().Where(e => !e.IsSecondaryStream).WithUsableValue();

    private static ReportDataSource DeviceEventsOf(string id, ReportDeviceEventGroup group)
    {
        string[] types = [.. Enum.GetValues<DeviceEventType>().Where(t => Datasets.DeviceEventsDataset.GroupOf(t) == group).Select(t => t.ToString())];
        return new(id, [Scope.DevicesRead], (db, _, from, to, _, ct) =>
            db.DeviceEvents.AnyAsync(e => types.Contains(e.EventType) && e.Timestamp >= from && e.Timestamp < to, ct));
    }

    /// <summary>The state spans of the categories a kind draws, under the kind's scope.</summary>
    private static ReportDataSource SpansOf(string id, ReportSpanKind kind, params StateSpanCategory[] categories)
    {
        string[] names = [.. categories.Select(c => c.ToString())];
        return new(id, [Datasets.StateSpansDataset.ScopeOf(kind)], (db, _, from, to, _, ct) =>
            db.StateSpans
                .Where(e => names.Contains(e.Category))
                .OverlapsWindow(e => e.StartTimestamp, e => e.EndTimestamp, from, to, OverlapEdges.BothExcluded)
                .WhereCanRunAt(from, OverlapEdges.BothExcluded)
                .AnyAsync(ct));
    }
}

/// <summary>Whether each workspace signal has data in a range, for the request's caller.</summary>
public interface ICustomReportSignalAvailability
{
    /// <param name="hours">The length of the range, which ends now, in hours; brought within 1 and the longest range the workspace takes.</param>
    /// <param name="granted">
    /// The caller's read scopes: a signal none of whose cells they satisfy is not read, nor a source whose scopes they do
    /// not hold (<see cref="ReportDataSource.Scopes"/>).
    /// </param>
    /// <param name="historyClamped">The caller reads only the last 24 hours, so the range is cut to them as a run cuts it.</param>
    /// <param name="cancellationToken">Stops the read.</param>
    Task<CustomReportSignalAvailability> ForRangeAsync(int hours, IReadOnlySet<string> granted, bool historyClamped, CancellationToken cancellationToken);
}

/// <summary>
/// Answers availability per source, not per signal: each source that a signal the caller may read draws, and whose
/// scopes the caller holds, is asked once, whatever number of signals share it. A signal none of whose sources the
/// caller may ask about is <see cref="NoAccess"/>.
/// </summary>
internal sealed class ReportSignalAvailability(
    IReportDatasetRegistry registry,
    INocturneDbContextFactory contexts,
    ReportSourceRepositories repositories,
    TimeProvider time,
    TenantClockResolver tenantClock,
    IDataOverviewService overview) : ICustomReportSignalAvailability
{
    public const string Data = "data";
    public const string None = "none";
    public const string NoAccess = "noAccess";

    public async Task<CustomReportSignalAvailability> ForRangeAsync(
        int hours, IReadOnlySet<string> granted, bool historyClamped, CancellationToken cancellationToken)
    {
        var workspace = ReportWorkspace.Build(registry, granted);
        hours = Math.Clamp(hours, 1, (int)workspace.MaxRangeHours);
        if (historyClamped)
            hours = Math.Min(hours, (int)ReportSpecRunner.ClampedHistory.TotalHours);
        var permitted = workspace.Signals.Where(s => s.Permitted).Select(s => s.Id).ToHashSet();
        var now = time.GetUtcNow();
        var (from, to) = (now.AddHours(-hours).UtcDateTime, now.UtcDateTime);

        bool Holds(ReportDataSource source) => source.Scopes.All(scope => Scope.Satisfies(granted, scope));
        var asked = ReportWorkspace.SignalTable.ToDictionary(
            s => s.Id, s => permitted.Contains(s.Id) ? s.Sources.Where(Holds).ToList() : []);
        var needed = asked.Values.SelectMany(sources => sources).Distinct().ToList();
        var found = new Dictionary<ReportDataSource, bool>();
        if (needed.Count > 0)
        {
            var zone = needed.Contains(ReportDataSources.LabHbA1c)
                ? (await tenantClock.ResolveAsync(cancellationToken)).Zone ?? TimeZoneInfo.Utc
                : TimeZoneInfo.Utc;
            await using var db = await contexts.CreateAsync(cancellationToken);
            foreach (var source in needed)
                found[source] = await source.AnyInAsync(db, repositories, from, to, zone, cancellationToken);
        }

        var estimated = false;
        if (!historyClamped && permitted.Contains("eHbA1c"))
        {
            var zone = (await tenantClock.ResolveAsync(cancellationToken)).Zone;
            if (zone is not null)
            {
                var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(from, zone));
                var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(to.AddTicks(-1), zone));
                for (var year = first.Year; year <= last.Year; year++)
                {
                    var timeline = await overview.GetEHbA1cTimelineAsync(year, null, cancellationToken);
                    estimated |= timeline?.Points.Any(p => DateOnly.TryParseExact(p.Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day) && day >= first && day <= last) == true;
                }
            }
        }
        return new CustomReportSignalAvailability(hours, [.. ReportWorkspace.SignalTable.Select(s => new CustomReportSignalPresence(s.Id,
            s.Id == "eHbA1c" && permitted.Contains(s.Id) ? estimated ? Data : None :
            asked[s.Id].Count == 0 ? NoAccess : asked[s.Id].Any(found.GetValueOrDefault) ? Data : None))]);
    }
}

/// <summary>
/// The repositories of the sources whose rows live in a persistence module of their own; each call opens its own
/// context as the scope's reader, so row level security and the history clamp apply as they do to the shared context.
/// </summary>
internal sealed record ReportSourceRepositories(
    IHealthSourceRule HealthSources,
    IHeartRateRepository Heart,
    IObservedHealthSeriesRepository<StepCount> Steps,
    IObservedHealthSeriesRepository<FluidIntake> Fluids,
    IBodyWeightRepository Weight,
    ISleepSessionRepository Sleep,
    IDndWindowRepository Dnd,
    ITrackerRepository Trackers);
