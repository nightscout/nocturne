using Nocturne.API.Controllers.V4.Analytics;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Analytics;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models.Widget;

namespace Nocturne.API.Authorization;

/// <summary>
/// Per-category read scopes for the V4 analytics payloads that merge several data categories into
/// one response, the shape <see cref="ActogramReadScopeGuard"/> documents: the controller attribute
/// lists the categories as an OR so any caller holding one of them is admitted, and the guard
/// empties the categories the caller does not hold. Attribute arguments must be compile-time
/// constants, so each attribute repeats its admission list inline and the <c>AdmissionScopes</c>
/// members here are what the guard tests pin it against.
/// </summary>
internal static class AnalyticsReadScopes
{
    /// <summary>
    /// The two categories the retrospective, prediction and correlation payloads span. Glucose
    /// covers the sensor/meter/calibration/BG-check readings and everything derived from them;
    /// treatments covers insulin, carbs and the basal and IOB/COB series computed from them.
    /// </summary>
    public static readonly IReadOnlyList<string> GlucoseAndTreatments =
    [
        Scope.GlucoseRead,
        Scope.TreatmentsRead,
    ];

    public static bool Allows(IReadOnlySet<string> grantedScopes, string scope) =>
        Scope.Satisfies(grantedScopes, scope);
}

/// <summary>
/// Per-category read scopes for the dashboard chart, the widest merge in the API: glucose readings
/// and their threshold band, the treatment markers and the IOB/COB/basal series derived from them,
/// device and system events, profile switches, and the heart-rate and step overlays.
/// </summary>
/// <seealso cref="AnalyticsReadScopes"/>
internal static class ChartDataReadScopeGuard
{
    public static readonly IReadOnlyList<string> AdmissionScopes =
    [
        Scope.GlucoseRead,
        Scope.TreatmentsRead,
        Scope.DevicesRead,
        Scope.TherapyRead,
        Scope.HeartRateRead,
        Scope.StepCountRead,
        Scope.SleepRead,
        Scope.FoodRead,
    ];

    /// <summary>
    /// A series with no known or scheduled rate is served because something shows a pump, which may be a status alone, so it needs
    /// the devices scope too.
    /// </summary>
    public static List<BasalPoint> NarrowBasalSeries(List<BasalPoint> series, IReadOnlySet<string> grantedScopes) =>
        AnalyticsReadScopes.Allows(grantedScopes, Scope.DevicesRead) || series.Any(p => p.Rate is not null || p.ScheduledRate is not null) ? series : [];

    public static DashboardChartData Redact(
        DashboardChartData data,
        IReadOnlySet<string> grantedScopes)
    {
        data.WithheldCategories = [.. AdmissionScopes.Where(scope => !AnalyticsReadScopes.Allows(grantedScopes, scope))];

        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead))
        {
            // Thresholds are the band edges of the glucose series, so they leave with it.
            data.GlucoseData = [];
            data.InvalidGlucoseData = [];
            data.Thresholds = new ChartThresholdsDto();
            data.BgCheckMarkers = [];
            data.DataExclusionSpans = [];
        }

        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead))
        {
            data.IobSeries = [];
            data.CobSeries = [];
            data.IobMissingSettings = null;
            data.CobMissingSettings = null;
            data.BasalSeries = [];
            data.BolusMarkers = [];
            data.CarbMarkers = [];
            data.BasalInjectionMarkers = [];
            data.Notes = [];
            data.OverrideSpans = [];
            data.TemporaryTargetSpans = [];
            data.PumpModeSpans.RemoveAll(s => s.Category == StateSpanCategory.LoopSuspension);
            data.TempBasalSpans = [];
            data.BasalDeliverySpans = [];
            data.DefaultBasalRate = null;
            data.MaxBasalRate = 0;
            data.MinIob = 0;
            data.MaxIob = 0;
            data.MaxCob = 0;
        }

        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.DevicesRead))
        {
            data.DeviceEventMarkers = [];
            data.SystemEventMarkers = [];
            data.PumpModeSpans = [];
        }

        data.BasalSeries = NarrowBasalSeries(data.BasalSeries, grantedScopes);

        // Read off both the basal delivery spans and the pump status, so it needs both scopes.
        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead)
            || !AnalyticsReadScopes.Allows(grantedScopes, Scope.DevicesRead))
            data.LastPumpSyncMills = null;

        // The target lines are the active profile's target, therapy data like the profile spans.
        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.TherapyRead))
        {
            data.ProfileSpans = [];
            data.Thresholds = data.Thresholds with { TargetLow = null, TargetHigh = null };
        }

        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.HeartRateRead))
            data.HeartRateSeries = [];

        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.StepCountRead))
            data.StepSeries = [];

        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.FoodRead))
            data.FluidMarkers = [];

        // ActivitySpans is the one field with two governing categories: the exercise, illness and
        // travel state spans are treatment annotations, while the sleep sessions projected in
        // beside them are their own category, so it is filtered per span rather than emptied.
        data.ActivitySpans = [.. data.ActivitySpans.Where(s => AnalyticsReadScopes.Allows(
            grantedScopes,
            s.Kind == ChartSpanKind.Sleep ? Scope.SleepRead : Scope.TreatmentsRead))];

        return data;
    }
}

/// <summary>
/// Per-category read scopes for the retrospective "what was happening at this moment" payloads:
/// the glucose value and direction on one side, the IOB/COB/basal state and the recent treatments
/// that produced it on the other.
/// </summary>
/// <seealso cref="AnalyticsReadScopes"/>
internal static class RetrospectiveReadScopeGuard
{
    public static readonly IReadOnlyList<string> AdmissionScopes = AnalyticsReadScopes.GlucoseAndTreatments;

    public static RetrospectiveDataResponse Redact(
        RetrospectiveDataResponse data,
        IReadOnlySet<string> grantedScopes)
    {
        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead))
            data.Glucose = null;

        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead))
        {
            data.IobMissingSettings = null;
            data.CobMissingSettings = null;
            data.Iob = null;
            data.Cob = null;
            data.Basal = null;
            data.RecentTreatments = [];
        }

        return data;
    }

    public static RetrospectiveTimelineResponse Redact(
        RetrospectiveTimelineResponse data,
        IReadOnlySet<string> grantedScopes)
    {
        var glucose = AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead);
        var treatments = AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead);

        if (glucose && treatments)
            return data;

        // The timeline interleaves both categories in every point, so redaction is per field
        // rather than per collection; the frontend already renders a point with a null glucose.
        foreach (var point in data.Data ?? [])
        {
            if (!glucose)
            {
                point.Glucose = null;
                point.GlucoseDirection = null;
                point.OutsideSensorRange = null;
            }

            if (!treatments)
            {
                point.Iob = null;
                point.BolusIob = null;
                point.BasalIob = null;
                point.Cob = null;
                point.BasalRate = null;
                point.IsTemp = false;
            }
        }

        return data;
    }
}

/// <summary>
/// Per-category read scopes for the glucose forecast: the curves and the current/eventual glucose
/// they run from are the glucose category, while the insulin and carb state the forecast was
/// computed against is the treatment category.
/// </summary>
/// <seealso cref="AnalyticsReadScopes"/>
internal static class PredictionReadScopeGuard
{
    public static readonly IReadOnlyList<string> AdmissionScopes = AnalyticsReadScopes.GlucoseAndTreatments;

    public static GlucosePredictionResponse Redact(
        GlucosePredictionResponse data,
        IReadOnlySet<string> grantedScopes)
    {
        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead))
        {
            data.CurrentBg = null;
            data.Delta = null;
            data.EventualBg = null;
            data.IsEstimate = false;
            data.Predictions = new PredictionCurves();
        }

        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead))
        {
            data.Iob = null;
            data.Cob = null;
            data.CarbsNotCounted = false;
            data.SensitivityRatio = null;
        }

        return data;
    }
}

/// <summary>
/// Per-category read scopes for the correlation lookup, which fans one correlation id out across
/// the glucose repositories (sensor, meter, calibration, BG check) and the treatment repositories
/// (bolus, carb intake, note, bolus calculation).
/// </summary>
/// <remarks>
/// Redaction here is a decision not to query rather than a decision to empty: the controller skips
/// the repositories whose category the caller does not hold, so a partial read costs less than a
/// full one.
/// </remarks>
/// <seealso cref="AnalyticsReadScopes"/>
internal static class CorrelationReadScopeGuard
{
    public static readonly IReadOnlyList<string> AdmissionScopes = AnalyticsReadScopes.GlucoseAndTreatments;

    public static bool AllowsGlucose(IReadOnlySet<string> grantedScopes) =>
        AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead);

    public static bool AllowsTreatments(IReadOnlySet<string> grantedScopes) =>
        AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead);
}

/// <summary>
/// Per-category read scopes for the widget summary, which packs the current and historical glucose,
/// the IOB/COB state, the basal, the loop's newest cycle, the tracker statuses and the firing alarm into
/// one small payload. The insulin and carbs on board the loop reported are treatments as the summary's own
/// are, and so is the automatic bolus it enacted. The rest of the command, with its rate, is device data, as in the
/// snapshot that reports it, and so is the name of the device that reported a figure. The schedule behind
/// the basal is therapy data, and so is a rate that is only the schedule's.
/// </summary>
/// <remarks>
/// Trackers carry no <see cref="ShareDataCategories"/> category; the controller drops them by
/// <see cref="TrackerReadAccess"/> instead. A public share is narrowed by <see cref="ShareView"/>, not by
/// <see cref="Redact"/>.
/// </remarks>
/// <seealso cref="AnalyticsReadScopes"/>
internal static class WidgetSummaryReadScopeGuard
{
    public static readonly IReadOnlyList<string> AdmissionScopes =
    [
        Scope.GlucoseRead,
        Scope.TreatmentsRead,
        Scope.DevicesRead,
        Scope.AlertsRead,
    ];

    /// <summary>
    /// The scopes that serve a share a value. The alarm is not served to one, so <see cref="Scope.AlertsRead"/>
    /// alone gives it nothing.
    /// </summary>
    public static readonly IReadOnlyList<string> ShareAdmissionScopes =
    [
        Scope.GlucoseRead,
        Scope.TreatmentsRead,
        Scope.DevicesRead,
    ];

    /// <summary>The data sources whose name a share is served: those the web app shows by a name of their own.</summary>
    private static readonly IReadOnlySet<string> ShareNamedDataSources =
        new HashSet<string>(StringComparer.Ordinal) { DataSources.Rockit };

    /// <summary>Whether the caller is served any value: a share needs one of <see cref="ShareAdmissionScopes"/>.</summary>
    public static bool Admits(IReadOnlySet<string> grantedScopes, bool isShare) =>
        !isShare || ShareAdmissionScopes.Any(scope => AnalyticsReadScopes.Allows(grantedScopes, scope));

    /// <summary>Whether the alarm is read for the caller. It is never read for a share.</summary>
    public static bool ReadsAlarm(IReadOnlySet<string> grantedScopes, bool isShare) =>
        !isShare && AnalyticsReadScopes.Allows(grantedScopes, Scope.AlertsRead);

    /// <summary>
    /// What a public share is served: a new response that holds only the properties named here, so that one added to
    /// the summary is hidden from shares until it is added here too. Never served are the trackers, the alarm and the
    /// predictions, the names of devices, uploaders, profiles and insulins, the schedule, which therapy settings are
    /// missing, and the reason a loop gives for a failure, which is free text. An insulin or carbs on board figure
    /// is served only when a device reported it, and so needs both the treatments and the devices.
    /// </summary>
    public static V4SummaryResponse ShareView(V4SummaryResponse data, IReadOnlySet<string> grantedScopes)
    {
        var glucose = AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead);
        var treatments = AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead);
        var devices = AnalyticsReadScopes.Allows(grantedScopes, Scope.DevicesRead);

        var view = new V4SummaryResponse
        {
            StaleAfterMills = data.StaleAfterMills,
            ServerMills = data.ServerMills,
            AlarmKnown = false,
        };

        if (glucose)
        {
            view.Current = data.Current is { } current ? ShareReading(current) : null;
            view.CurrentHoldsUntilMills = data.CurrentHoldsUntilMills;
            view.History = [.. data.History.Select(ShareReading)];
            view.Thresholds = data.Thresholds is { } bounds
                ? new V4GlucoseThresholds
                {
                    UrgentLow = bounds.UrgentLow,
                    Low = bounds.Low,
                    High = bounds.High,
                    UrgentHigh = bounds.UrgentHigh,
                }
                : null;
        }

        if (treatments && devices)
        {
            if (data.IobKnown && ShareDetail(data.IobDetail) is { } iobDetail)
            {
                view.Iob = data.Iob;
                view.IobKnown = true;
                view.IobDetail = iobDetail;
            }

            if (data.CobKnown && ShareDetail(data.CobDetail) is { } cobDetail)
            {
                view.Cob = data.Cob;
                view.CobKnown = true;
                view.CobDetail = cobDetail;
            }
        }

        if (treatments)
        {
            view.Basal = data.Basal is { } basal && basal.Origin != BasalDeliveryOrigin.Inferred
                ? new V4BasalStatus
                {
                    Rate = basal.Rate,
                    Origin = basal.Origin,
                    IsExtendedBolus = basal.IsExtendedBolus,
                    StartMills = basal.StartMills,
                    EndMills = basal.EndMills,
                    HoldsUntilMills = basal.HoldsUntilMills,
                }
                : null;
            view.BasalInjection = data.BasalInjection is { } injection
                ? new V4BasalInjectionStatus
                {
                    Units = injection.Units,
                    Mills = injection.Mills,
                    EstimatedRate = injection.EstimatedRate,
                }
                : null;
        }

        if (devices && data.Loop is { } loop)
        {
            view.Loop = new V4LoopStatus
            {
                Algorithm = loop.Algorithm,
                DataSource = loop.DataSource is { } source && ShareNamedDataSources.Contains(source) ? source : null,
                CycleMills = loop.CycleMills,
                Failure = loop.Failure,
                EnactedUntilMills = loop.EnactedUntilMills,
                WarnFromMills = loop.WarnFromMills,
                UrgentFromMills = loop.UrgentFromMills,
                EventualBg = glucose ? loop.EventualBg : null,
                EventualBgIsEstimate = glucose && loop.EventualBgIsEstimate,
                Iob = treatments ? loop.Iob : null,
                Cob = treatments ? loop.Cob : null,
                Enacted = loop.Enacted is { } enacted
                    ? new V4LoopEnacted
                    {
                        Mills = enacted.Mills,
                        Rate = enacted.Rate,
                        Duration = enacted.Duration,
                        BolusVolume = treatments ? enacted.BolusVolume : null,
                    }
                    : null,
            };
        }

        return view;
    }

    private static V4GlucoseReading ShareReading(V4GlucoseReading reading) =>
        new()
        {
            Sgv = reading.Sgv,
            Direction = reading.Direction,
            TrendRate = reading.TrendRate,
            Delta = reading.Delta,
            Mills = reading.Mills,
            Noise = reading.Noise,
            Status = reading.Status,
            OutsideSensorRange = reading.OutsideSensorRange,
        };

    /// <summary>The detail of a figure a device reported; null for a calculated one, which a share is not served.</summary>
    private static V4OnBoardDetail? ShareDetail(V4OnBoardDetail? detail) =>
        detail is { Source: OnBoardSource.Algorithm or OnBoardSource.Pump }
            ? new V4OnBoardDetail
            {
                Source = detail.Source,
                Algorithm = detail.Algorithm,
                BasalIob = detail.BasalIob,
                HoldsUntilMills = detail.HoldsUntilMills,
            }
            : null;

    public static V4SummaryResponse Redact(
        V4SummaryResponse data,
        IReadOnlySet<string> grantedScopes)
    {
        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead))
        {
            data.Current = null;
            data.CurrentHoldsUntilMills = null;
            data.PrimaryCgm = null;
            data.History = [];
            data.Predictions = null;
            data.Thresholds = null;
            if (data.Loop is { } cycle)
            {
                cycle.EventualBg = null;
                cycle.EventualBgIsEstimate = false;
            }
        }

        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead))
        {
            data.Iob = 0;
            data.IobKnown = false;
            data.IobMissingSettings = null;
            data.Cob = 0;
            data.CobKnown = false;
            data.CobMissingSettings = null;
            data.IobDetail = null;
            data.CobDetail = null;
            data.Basal = null;
            data.BasalInjection = null;
            if (data.Loop is { } loop)
            {
                loop.Iob = null;
                loop.Cob = null;
                if (loop.Enacted is { } enacted)
                    enacted.BolusVolume = null;
            }
        }

        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.TherapyRead) && data.Basal is { } basal)
        {
            basal.ScheduledRate = null;
            basal.ProfileName = null;
            if (basal.Origin == BasalDeliveryOrigin.Inferred)
                data.Basal = null;
        }

        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.DevicesRead))
        {
            data.Loop = null;
            if (data.PrimaryCgm is { } primaryCgm)
                primaryCgm.Name = null;
            if (data.IobDetail is { } iobDetail)
                iobDetail.Device = null;
            if (data.CobDetail is { } cobDetail)
                cobDetail.Device = null;
        }

        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.AlertsRead))
        {
            data.Alarm = null;
            data.AlarmKnown = false;
        }

        return data;
    }
}

/// <summary>
/// Per-category read scopes for the Erroneous readings report: the readings, their values, the
/// sensor-error spans (a <c>DataExclusion</c> span marks glucose readings) and the finger sticks are
/// the glucose category, and Trio's sensor-state notes are treatments, the scope the notes endpoint
/// requires. The report is built only from what the caller may read, so its summary counts nothing
/// the caller could not see.
/// </summary>
/// <seealso cref="AnalyticsReadScopes"/>
internal static class ErroneousReadingsReadScopeGuard
{
    public static readonly IReadOnlyList<string> AdmissionScopes =
    [
        Scope.GlucoseRead,
        Scope.TreatmentsRead,
    ];

    public static ErroneousReadingsCategories Categories(IReadOnlySet<string> grantedScopes) => new(
        Glucose: AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead),
        Notes: AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead));
}

/// <summary>
/// Per-category read scopes for the "right now" therapy state: the pump mode, the pump's reservoir
/// and battery readings and the CGM sensor's own readings are the device category, the sensitivity
/// adjustment is read off the active therapy profile, and the thresholds follow glucose, and their
/// target lines therapy, as in <see cref="ChartDataReadScopeGuard"/>.
/// Glucose alone admits the caller because the dashboard sparkline draws its band from these
/// thresholds for any viewer of the glucose series.
/// </summary>
/// <seealso cref="AnalyticsReadScopes"/>
internal static class CurrentTherapyStateReadScopeGuard
{
    public static readonly IReadOnlyList<string> AdmissionScopes =
    [
        Scope.GlucoseRead,
        Scope.DevicesRead,
        Scope.TherapyRead,
    ];

    /// <summary>Whether the caller may read the pump and the CGM sensor: what they report, and when.</summary>
    public static bool ReadsDevices(IReadOnlySet<string> grantedScopes) =>
        AnalyticsReadScopes.Allows(grantedScopes, Scope.DevicesRead);

    public static CurrentTherapyStateResponse Redact(
        CurrentTherapyStateResponse data,
        IReadOnlySet<string> grantedScopes)
    {
        if (!ReadsDevices(grantedScopes))
        {
            data.CurrentPumpMode = null;
            data.PumpModeStartMills = null;
            data.PumpValuesMills = null;
            data.PumpLastReportedMills = null;
            data.Reservoir = null;
            data.ReservoirMills = null;
            data.PumpBatteryPercent = null;
            data.PumpBatteryPercentMills = null;
            data.PumpBatteryVoltage = null;
            data.LinkBatteryVoltage = null;
            data.TransmitterBatteryPercent = null;
            data.TransmitterBatteryMills = null;
            data.SensorLifeLeftMinutes = null;
            data.SensorLifeLeftMills = null;
        }

        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead))
            data.Thresholds = new ChartThresholdsDto();

        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.TherapyRead))
        {
            data.SensitivityPercent = null;
            data.Thresholds = data.Thresholds with { TargetLow = null, TargetHigh = null };
        }

        return data;
    }
}

/// <summary>
/// Per-category read scopes for the statistics reads that take in more than the category they are
/// admitted on. <c>GET /periods</c> and <c>GET /punch-card</c>, admitted on <c>glucose.read</c> or
/// <c>reports.read</c>, also summarise insulin and carbs and count sensor sessions from device
/// events; <c>GET /site-change-impact</c>, admitted on <c>reports.read</c>, reads the site changes
/// among them. Category row level security hides those categories only
/// from shares, so for a member, guest, OAuth client or token the narrowing has to happen here.
/// </summary>
/// <remarks>
/// Insulin and carb aggregates need <c>reports.read</c> or <c>treatments.read</c>; a list of
/// individual treatment records needs <c>treatments.read</c>, as <c>insulin-delivery-stats</c> does
/// for <c>ManualBoluses</c>.
/// <c>GET /periods</c> is served from <see cref="Nocturne.API.Services.Caching.ITenantCache"/>,
/// whose value holds every category; <see cref="Redact"/> narrows a copy and never the cached
/// instance.
/// <para>
/// Row level security leaves a share no rows of a category it does not hold, whatever else it holds,
/// so for a share the figures of such a category are zeros or absent and are withheld here.
/// </para>
/// </remarks>
/// <seealso cref="AnalyticsReadScopes"/>
internal static class StatisticsReadScopeGuard
{
    public static readonly IReadOnlyList<string> AdmissionScopes =
    [
        Scope.GlucoseRead,
        Scope.ReportsRead,
    ];

    public static bool AllowsTreatmentAggregates(IReadOnlySet<string> grantedScopes) =>
        AnalyticsReadScopes.Allows(grantedScopes, Scope.ReportsRead)
        || AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead);

    public static bool AllowsDevices(IReadOnlySet<string> grantedScopes) =>
        AnalyticsReadScopes.Allows(grantedScopes, Scope.DevicesRead);

    public static MultiPeriodStatistics Redact(
        MultiPeriodStatistics data,
        IReadOnlySet<string> grantedScopes,
        bool isShare)
    {
        var glucose = !isShare || AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead);
        var treatments = ServesTreatments(grantedScopes, isShare);
        var devices = AllowsDevices(grantedScopes);

        if (!isShare && treatments && devices)
            return data;

        PeriodStatistics Narrow(PeriodStatistics period) =>
            StatisticsReadScopeGuard.Narrow(period, WithheldParts(glucose, treatments, devices));

        return new MultiPeriodStatistics
        {
            LastDay = Narrow(data.LastDay),
            Last3Days = Narrow(data.Last3Days),
            LastWeek = Narrow(data.LastWeek),
            Last14Days = Narrow(data.Last14Days),
            LastMonth = Narrow(data.LastMonth),
            Last90Days = Narrow(data.Last90Days),
            LastUpdated = data.LastUpdated,
        };
    }

    /// <summary>What <c>GET /punch-card</c> leaves out for the caller.</summary>
    public static List<StatisticsPart> WithheldFromPunchCard(IReadOnlySet<string> grantedScopes, bool isShare) =>
        WithheldParts(
            glucose: !isShare || AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead),
            treatments: ServesTreatments(grantedScopes, isShare),
            devices: true);

    private static bool ServesTreatments(IReadOnlySet<string> grantedScopes, bool isShare) =>
        isShare
            ? AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead)
            : AllowsTreatmentAggregates(grantedScopes);

    private static List<StatisticsPart> WithheldParts(bool glucose, bool treatments, bool devices)
    {
        List<StatisticsPart> withheld = [];
        if (!glucose)
            withheld.Add(StatisticsPart.Glucose);
        if (!treatments)
            withheld.Add(StatisticsPart.Treatments);
        if (!devices)
            withheld.Add(StatisticsPart.SensorWarmups);
        return withheld;
    }

    private static PeriodStatistics Narrow(PeriodStatistics period, List<StatisticsPart> withheld)
    {
        var glucose = !withheld.Contains(StatisticsPart.Glucose);
        var treatments = !withheld.Contains(StatisticsPart.Treatments);
        var devices = !withheld.Contains(StatisticsPart.SensorWarmups);
        var analytics = glucose ? period.Analytics : null;

        return new PeriodStatistics
        {
            PeriodDays = period.PeriodDays,
            StartDate = period.StartDate,
            EndDate = period.EndDate,
            Analytics = devices ? analytics : WithoutSensorWarmups(analytics),
            TreatmentSummary = treatments ? period.TreatmentSummary : null,
            InsulinDelivery = treatments ? period.InsulinDelivery : null,
            HasSufficientData = glucose && period.HasSufficientData,
            Gmi = glucose ? period.Gmi : null,
            Reliability = glucose ? period.Reliability : null,
            EntryCount = glucose ? period.EntryCount : null,
            TreatmentCount = treatments ? period.TreatmentCount : null,
            WithheldParts = withheld,
        };
    }

    private static GlucoseAnalytics? WithoutSensorWarmups(GlucoseAnalytics? analytics) =>
        analytics is null
            ? null
            : new GlucoseAnalytics
            {
                BasicStats = analytics.BasicStats,
                TimeInRange = analytics.TimeInRange,
                GlycemicVariability = analytics.GlycemicVariability,
                DataQuality = new DataQuality
                {
                    TotalReadings = analytics.DataQuality.TotalReadings,
                    MissingReadings = analytics.DataQuality.MissingReadings,
                    DataCompleteness = analytics.DataQuality.DataCompleteness,
                    CgmActivePercent = analytics.DataQuality.CgmActivePercent,
                    GapAnalysis = analytics.DataQuality.GapAnalysis,
                    NoiseLevel = analytics.DataQuality.NoiseLevel,
                    CalibrationEvents = analytics.DataQuality.CalibrationEvents,
                    SensorWarmups = null,
                },
                Reliability = analytics.Reliability,
                Time = analytics.Time,
                ClinicalAssessment = analytics.ClinicalAssessment,
                TimeZoneUnavailableReason = analytics.TimeZoneUnavailableReason,
            };
}

/// <summary>
/// Per-category read scopes for <c>GET /api/v4/statistics/range-analytics</c>, admitted on
/// <c>reports.read</c>. The target range schedule, in <see cref="ReportAnalysisResult.PersonalRange"/>
/// and <see cref="ReportAnalysisResult.PersonalTargetSteps"/>, is a therapy setting.
/// </summary>
/// <remarks>The response is built per request and never cached server-side, so it is narrowed in place.</remarks>
/// <seealso cref="AnalyticsReadScopes"/>
internal static class RangeAnalyticsReadScopeGuard
{
    public static ReportAnalysisResult Redact(ReportAnalysisResult data, IReadOnlySet<string> grantedScopes)
    {
        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.TherapyRead))
        {
            data.PersonalRange = null;
            data.PersonalTargetSteps = [];
        }
        return data;
    }
}

/// <summary>
/// Per-category read scopes for the reports admitted on <c>reports.read</c> that carry single records or
/// settings beside their figures: the matched readings of the CGM comparison are glucose, the doses of the
/// sensor-integrity report are treatments, and the profile's basal rate beside the hourly insulin is a
/// therapy setting.
/// </summary>
/// <remarks>The responses are built per request and never cached server-side, so they are narrowed in place.</remarks>
/// <seealso cref="AnalyticsReadScopes"/>
internal static class ReportRecordsReadScopeGuard
{
    public static CgmComparisonResult Redact(CgmComparisonResult data, IReadOnlySet<string> grantedScopes)
    {
        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead))
            data.Pairs = [];
        return data;
    }

    public static SensorIntegrityReport Redact(SensorIntegrityReport data, IReadOnlySet<string> grantedScopes) =>
        AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead)
            ? data
            : data with
            {
                HypoEvents = [.. data.HypoEvents.Select(e => e with { Event = e.Event with { InsulinDuringCluster = [] } })],
            };

    /// <summary>A rate of 0 is what an hour without a profile already carries.</summary>
    public static HourlyInsulinDeliveryResponse Redact(HourlyInsulinDeliveryResponse data, IReadOnlySet<string> grantedScopes)
    {
        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.TherapyRead))
        {
            foreach (var hour in data.Hours)
                hour.ProfileBasalRate = 0;
        }
        return data;
    }
}

/// <summary>
/// Per-category read scopes for <c>GET /api/v4/statistics/aid-system-metrics</c>, admitted on
/// <c>reports.read</c>. The CGM active time and the AID and pump shares, with their segments, are
/// withheld as Loop health withholds the same figures
/// (<see cref="LoopAnalysisReadScopeGuard.WithheldLoopHealth"/>). The target range is a therapy
/// setting. The site changes and the registered device names are devices.
/// </summary>
/// <remarks>The response is built per request and never cached server-side, so it is narrowed in place.</remarks>
/// <seealso cref="AnalyticsReadScopes"/>
internal static class AidSystemMetricsReadScopeGuard
{
    public static AidSystemMetrics Redact(AidSystemMetrics data, IReadOnlySet<string> grantedScopes)
    {
        var loopHealth = LoopAnalysisReadScopeGuard.WithheldLoopHealth(grantedScopes);
        var devices = AnalyticsReadScopes.Allows(grantedScopes, Scope.DevicesRead);
        var therapy = AnalyticsReadScopes.Allows(grantedScopes, Scope.TherapyRead);

        if (loopHealth.Contains(LoopAnalysisSeries.CgmActivity))
            data.CgmActivePercent = null;
        if (loopHealth.Contains(LoopAnalysisSeries.LoopActivity))
        {
            data.AidActivePercent = null;
            data.PumpUsePercent = null;
            data.Segments = [];
        }
        if (!therapy)
        {
            data.TargetLow = null;
            data.TargetHigh = null;
        }
        if (!devices)
        {
            data.SiteChangeCount = null;
            data.CgmDeviceNames = null;
            data.PumpDeviceNames = null;
        }
        return data;
    }
}

/// <summary>
/// Per-category read scopes for Loop Analysis, admitted on <c>reports.read</c>: glucose is the
/// glucose category; delivered basal, the insulin above schedule, IOB/COB, boluses and carbs are
/// treatments; the profile names and the separate schedule series (scheduled basal, target range)
/// are therapy settings. Both of those series also carry treatments (the scheduled basal is scaled
/// by any override, the target range overlays temporary targets), so they need treatments too.
/// The masks follow the categories of the spans they are drawn from, as
/// <see cref="ChartDataReadScopeGuard"/> serves them: overrides, temporary targets, exercise and
/// illness are treatments, pump mode and the registered pumps are devices. A loop suspension is masked with the pump
/// modes and is a treatment, so its part of that mask needs both (<see cref="ReadsLoopSuspensions"/>).
/// </summary>
/// <remarks>
/// <para>
/// The schedule can be worked back from the delivered basal and the components of insulin above
/// schedule. That is not a disclosure past <c>treatments.read</c>: a schedule value carried inside
/// delivery is treatment data, as <see cref="ChartDataReadScopeGuard"/> serves the basal series and
/// its scheduled rate under that scope. <c>therapy.read</c> gates the schedule and target series
/// served in their own right, and the profile names.
/// </para>
/// <para>
/// Loop health reads the APS loop cycles, which are devices: the loop gaps, the <c>max_iob</c>
/// share, the suggestions and the sensitivity ratio. Zero delivery and the automatic boluses are
/// treatments; the closed-loop and pump shares, and the unrecorded delivery gaps, draw on both.
/// The limits are therapy settings, and oref's are reported by the cycles. Time at the maximum
/// basal rate is measured on delivered basal against the cap the cycles say was in force, and for
/// Loop the hours at the cap show where its setting sits, so it needs all three.
/// </para>
/// <para>The response is built per request and never cached server-side, so it is narrowed in place.</para>
/// </remarks>
/// <seealso cref="AnalyticsReadScopes"/>
internal static partial class LoopAnalysisReadScopeGuard
{
    public const string AdmissionScope = Scope.ReportsRead;

    /// <inheritdoc cref="LoopAnalysisFilter.ReadLoopSuspensions"/>
    public static bool ReadsLoopSuspensions(IReadOnlySet<string> grantedScopes) =>
        AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead);

    /// <summary>
    /// Drops from <paramref name="masks"/> every part the caller could not otherwise see: a profile
    /// name without <c>therapy.read</c>, and each mask drawn from a category the caller lacks, which
    /// would otherwise show where those spans fell through the analysed time.
    /// </summary>
    /// <returns>The query parameter names that were ignored, for the response to report.</returns>
    public static List<string> NarrowFilter(LoopAnalysisMasks masks, IReadOnlySet<string> grantedScopes)
    {
        var ignored = new List<string>();
        foreach (var rule in FilterRules)
        {
            if (AnalyticsReadScopes.Allows(grantedScopes, rule.Scope) || !rule.IsSet(masks))
                continue;
            rule.Clear(masks);
            ignored.Add(rule.Name);
        }
        return ignored;
    }

    /// <summary>
    /// Every filter <see cref="NarrowFilter"/> would drop for this caller, set or not, with the
    /// scope it needs.
    /// </summary>
    public static List<LoopAnalysisUnavailableFilter> UnavailableFilters(IReadOnlySet<string> grantedScopes) =>
    [
        .. FilterRules
            .Where(rule => !AnalyticsReadScopes.Allows(grantedScopes, rule.Scope))
            .Select(rule => new LoopAnalysisUnavailableFilter { Filter = rule.Name, RequiredScope = rule.Scope }),
    ];

    /// <summary>The query parameter of every filter the guard narrows.</summary>
    public static IEnumerable<string> FilterNames => FilterRules.Select(rule => rule.Name);

    /// <summary>Each filter by its query parameter, the scope it is drawn from, and how to drop it.</summary>
    private sealed record FilterRule(
        string Name, string Scope, Func<LoopAnalysisMasks, bool> IsSet, Action<LoopAnalysisMasks> Clear);

    private static readonly FilterRule[] FilterRules =
    [
        new("profileName", Scope.TherapyRead, m => m.ProfileName is not null, m => m.ProfileName = null),
        new("excludeOverrides", Scope.TreatmentsRead, m => m.ExcludeOverrides, m => m.ExcludeOverrides = false),
        new("excludeTemporaryTargets", Scope.TreatmentsRead, m => m.ExcludeTemporaryTargets, m => m.ExcludeTemporaryTargets = false),
        new("excludeExercise", Scope.TreatmentsRead, m => m.ExcludeExercise, m => m.ExcludeExercise = false),
        new("excludeIllness", Scope.TreatmentsRead, m => m.ExcludeIllness, m => m.ExcludeIllness = false),
        new("excludeOpenLoop", Scope.DevicesRead, m => m.ExcludeOpenLoop, m => m.ExcludeOpenLoop = false),
    ];

    /// <summary>
    /// The Daily profile series the caller's scopes withhold. <see cref="Redact{T}"/> empties exactly these, so the
    /// response's <see cref="LoopAnalysisResponse.WithheldSeries"/> and its nulls cannot disagree.
    /// </summary>
    public static HashSet<LoopAnalysisSeries> WithheldDailyProfile(IReadOnlySet<string> grantedScopes)
    {
        var glucose = AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead);
        var treatments = AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead);
        var therapy = AnalyticsReadScopes.Allows(grantedScopes, Scope.TherapyRead);

        var withheld = new HashSet<LoopAnalysisSeries>();
        Withhold(withheld, !glucose, LoopAnalysisSeries.Glucose);
        Withhold(withheld, !treatments,
            LoopAnalysisSeries.DeliveredBasal,
            LoopAnalysisSeries.NetLoopCorrection,
            LoopAnalysisSeries.NetLoopCorrectionComponents,
            LoopAnalysisSeries.HourlyNetLoopCorrection,
            LoopAnalysisSeries.Iob,
            LoopAnalysisSeries.Cob,
            LoopAnalysisSeries.ManualBoluses,
            LoopAnalysisSeries.Carbs,
            LoopAnalysisSeries.InsulinSummary,
            LoopAnalysisSeries.NetLoopCorrectionSummary);
        Withhold(withheld, !therapy || !treatments,
            LoopAnalysisSeries.ScheduledBasal,
            LoopAnalysisSeries.Target,
            LoopAnalysisSeries.DeliveredToScheduledRatio);
        return withheld;
    }

    /// <summary>A page: the series the caller's scopes withhold, and how its response drops exactly those.</summary>
    private sealed record Page(
        Func<IReadOnlySet<string>, HashSet<LoopAnalysisSeries>> Withheld,
        Action<LoopAnalysisResponse, HashSet<LoopAnalysisSeries>> Narrow);

    /// <summary>
    /// Every page, by its response type, and the envelope served on its own, which carries no
    /// series. Every <see cref="LoopAnalysisSeries"/> belongs to exactly one page or to the envelope
    /// (<see cref="WithheldEnvelope"/>), so a page's response never lists another's series; a new
    /// page adds one entry here.
    /// </summary>
    private static readonly Dictionary<Type, Page> Pages = new()
    {
        [typeof(LoopAnalysisResponse)] = new(_ => [], (_, _) => { }),
        [typeof(DailyProfileResponse)] = PageOf<DailyProfileResponse, DailyProfileRange>(
            WithheldDailyProfile, r => [r.Primary, r.Comparison], Narrow),
        [typeof(PredictionAccuracyResponse)] = PageOf<PredictionAccuracyResponse, PredictionAccuracyRange>(
            WithheldPredictions, r => [r.Primary, r.Comparison], Narrow),
        [typeof(LoopHealthResponse)] = PageOf<LoopHealthResponse, LoopHealthRange>(
            WithheldLoopHealth, r => [r.Primary, r.Comparison], Narrow),
        [typeof(EventResponseReport)] = PageOf<EventResponseReport, EventResponseRange>(
            WithheldEvents, r => [r.Primary, r.Comparison], Narrow),
        [typeof(SettingsEvidenceReport)] = new(WithheldSettingsEvidence, NarrowSettingsEvidence),
        [typeof(RecurringEventsReport)] = new(WithheldRecurringEvents, NarrowRecurringEvents),
    };

    private static Page PageOf<TResponse, TRange>(
        Func<IReadOnlySet<string>, HashSet<LoopAnalysisSeries>> withheld,
        Func<TResponse, TRange?[]> ranges,
        Action<TRange, HashSet<LoopAnalysisSeries>> narrow)
        where TResponse : LoopAnalysisResponse
        where TRange : class =>
        new(withheld, (response, hidden) =>
        {
            foreach (var range in ranges((TResponse)response))
                if (range is not null)
                    narrow(range, hidden);
        });

    public static IReadOnlyCollection<Type> PageResponses => Pages.Keys;

    public static HashSet<LoopAnalysisSeries> WithheldFrom(Type response, IReadOnlySet<string> grantedScopes) =>
        Pages[response].Withheld(grantedScopes);

    /// <summary>
    /// Lists the series the caller's scopes withhold from <typeparamref name="T"/>'s page and empties
    /// exactly those.
    /// </summary>
    public static T Redact<T>(T data, IReadOnlySet<string> grantedScopes) where T : LoopAnalysisResponse
    {
        var page = Pages[typeof(T)];
        var withheld = page.Withheld(grantedScopes);
        withheld.UnionWith(WithheldEnvelope(grantedScopes));
        data.WithheldSeries = [.. withheld.Order()];
        if (withheld.Contains(LoopAnalysisSeries.ProfileNames))
            data.ProfileNames = [];
        // The counts are of temporary targets and overrides, which are treatments.
        if (!AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead))
            data.AppliedExercise = new AppliedExerciseAdjustments();
        if (withheld.Count > 0)
            page.Narrow(data, withheld);
        return data;
    }

    /// <summary>
    /// The series of the envelope every page carries, which <see cref="Redact{T}"/> withholds whatever
    /// the page: the profile names are therapy settings.
    /// </summary>
    public static HashSet<LoopAnalysisSeries> WithheldEnvelope(IReadOnlySet<string> grantedScopes)
    {
        var withheld = new HashSet<LoopAnalysisSeries>();
        Withhold(withheld, !AnalyticsReadScopes.Allows(grantedScopes, Scope.TherapyRead), LoopAnalysisSeries.ProfileNames);
        return withheld;
    }

    /// <summary>
    /// The prediction figures the caller's scopes withhold, as <see cref="WithheldDailyProfile"/> is for the
    /// Daily profile. A curve's accuracy compares the APS snapshots, which are devices, with the
    /// sensor readings, which are glucose, so it needs both. Its context and its interrupted counts
    /// are drawn from treatments.
    /// </summary>
    /// <remarks>
    /// Without treatments a curve kept for every context still leaves out its interrupted values, so
    /// a lower n in an hour hints weakly at when meals and corrections happen. That residue is
    /// accepted: the counts themselves, which would say it outright, are withheld.
    /// </remarks>
    public static HashSet<LoopAnalysisSeries> WithheldPredictions(IReadOnlySet<string> grantedScopes)
    {
        var glucose = AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead);
        var devices = AnalyticsReadScopes.Allows(grantedScopes, Scope.DevicesRead);
        var treatments = AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead);

        var withheld = new HashSet<LoopAnalysisSeries>();
        Withhold(withheld, !devices, LoopAnalysisSeries.PredictionCount);
        Withhold(withheld, !glucose || !devices, LoopAnalysisSeries.PredictionCurves);
        Withhold(withheld, !treatments, LoopAnalysisSeries.PredictionContexts);
        return withheld;
    }

    private static void Withhold(HashSet<LoopAnalysisSeries> withheld, bool hidden, params LoopAnalysisSeries[] series)
    {
        if (hidden)
            withheld.UnionWith(series);
    }

    private static void Narrow(PredictionAccuracyRange range, HashSet<LoopAnalysisSeries> withheld)
    {
        if (withheld.Contains(LoopAnalysisSeries.PredictionCount))
        {
            range.Predictions = null;
            range.Algorithms = [];
        }

        if (withheld.Contains(LoopAnalysisSeries.PredictionCurves))
        {
            range.Curves = [];
            range.HiddenCurves = [];
        }

        if (withheld.Contains(LoopAnalysisSeries.PredictionContexts))
        {
            var everyContext = Enum.GetValues<PredictionContext>().Length;
            // From the algorithms, not the curves carried: oref uploads its COB curve only while carbs
            // are absorbing, so which partial curves a range carried would say when carbs were on board.
            // With every curve withheld none is hidden for want of treatments alone.
            if (!withheld.Contains(LoopAnalysisSeries.PredictionCurves))
                range.HiddenCurves =
                [
                    .. range.Algorithms
                        .SelectMany(PredictionAccuracyCalculator.CurvesOf)
                        .Where(PredictionAccuracyCalculator.IsReportedInSomeContexts)
                        .Distinct()
                        .Order(),
                ];
            range.Curves.RemoveAll(c => c.Contexts.Count < everyContext);
            foreach (var curve in range.Curves)
            {
                curve.ByContext = [];
                foreach (var horizon in curve.Horizons.Concat(curve.ByHour.SelectMany(h => h.Horizons)))
                    horizon.Interrupted = null;
            }
        }
    }

    /// <summary>
    /// The Loop health figures the caller's scopes withhold, as <see cref="WithheldDailyProfile"/> is for the
    /// Daily profile.
    /// </summary>
    public static HashSet<LoopAnalysisSeries> WithheldLoopHealth(IReadOnlySet<string> grantedScopes)
    {
        var glucose = AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead);
        var treatments = AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead);
        var devices = AnalyticsReadScopes.Allows(grantedScopes, Scope.DevicesRead);
        var therapy = AnalyticsReadScopes.Allows(grantedScopes, Scope.TherapyRead);

        var withheld = new HashSet<LoopAnalysisSeries>();
        Withhold(withheld, !glucose, LoopAnalysisSeries.CgmActivity);
        Withhold(withheld, !treatments || !devices, LoopAnalysisSeries.LoopActivity, LoopAnalysisSeries.UnrecordedDelivery);
        Withhold(withheld, !treatments, LoopAnalysisSeries.ZeroDelivery, LoopAnalysisSeries.AutomaticBoluses);
        Withhold(withheld, !devices || !treatments || !therapy, LoopAnalysisSeries.MaxBasal);
        Withhold(withheld, !devices,
            LoopAnalysisSeries.LoopGaps,
            LoopAnalysisSeries.AtMaxIob,
            LoopAnalysisSeries.SuggestedNotEnacted,
            LoopAnalysisSeries.SensitivityRatio);
        Withhold(withheld, !therapy || !devices, LoopAnalysisSeries.LoopLimits);
        Withhold(withheld, !therapy || !devices, LoopAnalysisSeries.OrefMaxIob);
        return withheld;
    }

    /// <summary>
    /// The Settings evidence the caller's scopes withhold: all of it, or none. Every figure combines
    /// glucose, the insulin delivered and the profile's settings, and its episodes place each bolus
    /// and meal in time, so no part of it stands without all three.
    /// </summary>
    public static HashSet<LoopAnalysisSeries> WithheldSettingsEvidence(IReadOnlySet<string> grantedScopes)
    {
        var withheld = new HashSet<LoopAnalysisSeries>();
        Withhold(
            withheld,
            !AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead)
                || !AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead)
                || !AnalyticsReadScopes.Allows(grantedScopes, Scope.TherapyRead),
            LoopAnalysisSeries.SettingsEvidence);
        return withheld;
    }

    private static void NarrowSettingsEvidence(LoopAnalysisResponse response, HashSet<LoopAnalysisSeries> withheld)
    {
        if (!withheld.Contains(LoopAnalysisSeries.SettingsEvidence))
            return;
        var report = (SettingsEvidenceReport)response;
        report.Primary = null;
        report.Comparison = null;
    }

    private static void Narrow(LoopHealthRange range, HashSet<LoopAnalysisSeries> withheld)
    {
        bool Hidden(LoopAnalysisSeries series) => withheld.Contains(series);

        if (Hidden(LoopAnalysisSeries.CgmActivity))
        {
            range.Activity.Cgm = null;
            range.Activity.CgmActivePercent = null;
        }
        if (Hidden(LoopAnalysisSeries.LoopActivity))
        {
            range.Activity.ClosedLoop = null;
            range.Activity.Pump = null;
            range.Activity.AidActivePercent = null;
            range.Activity.PumpUsePercent = null;
        }
        if (Hidden(LoopAnalysisSeries.LoopGaps)) range.Cadence.LoopGaps = null;
        if (Hidden(LoopAnalysisSeries.UnrecordedDelivery)) range.Cadence.UnrecordedDelivery = null;
        if (Hidden(LoopAnalysisSeries.ZeroDelivery)) range.ZeroDelivery = null;
        if (Hidden(LoopAnalysisSeries.MaxBasal)) range.MaxBasal = null;
        if (Hidden(LoopAnalysisSeries.AtMaxIob)) range.AtMaxIob = null;
        if (Hidden(LoopAnalysisSeries.AutomaticBoluses)) range.AutomaticBoluses = null;
        if (Hidden(LoopAnalysisSeries.SuggestedNotEnacted)) range.SuggestedNotEnacted = null;
        if (Hidden(LoopAnalysisSeries.SensitivityRatio)) range.SensitivityRatio = null;
        if (Hidden(LoopAnalysisSeries.LoopLimits)) range.Limits.LoopMaximumBasalRate = null;
        if (Hidden(LoopAnalysisSeries.OrefMaxIob)) range.Limits.OrefMaxIob = null;

        var unknown = range.Unknown;
        if (Hidden(LoopAnalysisSeries.LoopGaps)) unknown.LoopGaps = null;
        if (Hidden(LoopAnalysisSeries.UnrecordedDelivery)) unknown.UnrecordedDelivery = null;
        if (Hidden(LoopAnalysisSeries.MaxBasal)) unknown.MaxBasal = null;
        if (Hidden(LoopAnalysisSeries.AtMaxIob)) unknown.AtMaxIob = null;
        if (Hidden(LoopAnalysisSeries.SuggestedNotEnacted)) unknown.SuggestedNotEnacted = null;
        if (Hidden(LoopAnalysisSeries.OrefMaxIob)) unknown.OrefMaxIob = null;
        if (Hidden(LoopAnalysisSeries.LoopLimits)) unknown.LoopMaximumBasalRate = null;
    }

    private static void Narrow(DailyProfileRange range, HashSet<LoopAnalysisSeries> withheld)
    {
        bool Hidden(LoopAnalysisSeries series) => withheld.Contains(series);

        foreach (var slot in range.Slots)
        {
            if (Hidden(LoopAnalysisSeries.Glucose)) slot.Glucose = null;
            if (Hidden(LoopAnalysisSeries.ScheduledBasal)) slot.ScheduledBasal = null;
            if (Hidden(LoopAnalysisSeries.DeliveredBasal)) slot.DeliveredBasal = null;
            if (Hidden(LoopAnalysisSeries.NetLoopCorrection)) slot.NetLoopCorrection = null;
            if (Hidden(LoopAnalysisSeries.NetLoopCorrectionComponents))
            {
                slot.ManualTemp = null;
                slot.Suspend = null;
                slot.Inferred = null;
            }
            if (Hidden(LoopAnalysisSeries.Iob))
            {
                slot.Iob = null;
                slot.IobSource = null;
            }
            if (Hidden(LoopAnalysisSeries.Cob))
            {
                slot.Cob = null;
                slot.CobSource = null;
            }
            if (Hidden(LoopAnalysisSeries.ManualBoluses)) slot.ManualBoluses = null;
            if (Hidden(LoopAnalysisSeries.Carbs)) slot.Carbs = null;
            if (Hidden(LoopAnalysisSeries.Target))
            {
                slot.TargetLow = null;
                slot.TargetHigh = null;
            }
        }

        foreach (var day in range.Days)
        {
            if (Hidden(LoopAnalysisSeries.Glucose)) day.Coverage.Glucose = null;
            if (Hidden(LoopAnalysisSeries.ScheduledBasal)) day.Coverage.ScheduledBasal = null;
            if (Hidden(LoopAnalysisSeries.DeliveredBasal)) day.Coverage.DeliveredBasal = null;
            if (Hidden(LoopAnalysisSeries.NetLoopCorrection))
            {
                day.Coverage.NetLoopCorrection = null;
                day.NetLoopCorrection = null;
            }
            if (Hidden(LoopAnalysisSeries.Iob) || Hidden(LoopAnalysisSeries.Cob)) day.Coverage.IobCob = null;
            if (Hidden(LoopAnalysisSeries.InsulinSummary))
            {
                day.TotalInsulin = null;
                day.DeliveredBasal = null;
                day.AutomaticBolus = null;
                day.ManualBolus = null;
            }
        }

        if (Hidden(LoopAnalysisSeries.HourlyNetLoopCorrection)) range.HourlyNetLoopCorrection = [];
        if (Hidden(LoopAnalysisSeries.NetLoopCorrectionSummary))
        {
            range.Summary.NetLoopCorrectionPerDay = null;
            range.Summary.NetLoopCorrectionTddPercent = null;
            range.Summary.NetLoopCorrectionDays = null;
        }
        if (Hidden(LoopAnalysisSeries.InsulinSummary)) range.Summary.Insulin = null;
        if (Hidden(LoopAnalysisSeries.DeliveredToScheduledRatio)) range.Summary.DeliveredToScheduledRatio = null;

        range.Summary.DaysWithData = range.Days.Count(day =>
            (day.HasGlucose && !Hidden(LoopAnalysisSeries.Glucose))
            || (day.HasTreatments && !Hidden(LoopAnalysisSeries.DeliveredBasal)));
    }
}
