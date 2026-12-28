using Nocturne.Core.Models;

namespace Nocturne.API.Reports;

/// <summary>
/// The categories a report read is audited under: what a read-audit row's <c>EntityType</c> lists. A category names
/// records as an auditor reads them, so several tables share one (boluses, carbs and temp basals are all
/// <see cref="ReportReadCategory.Treatments"/>) and it is not a <see cref="ReportDataSource"/>.
/// </summary>
internal static class ReportReadCategory
{
    public const string Glucose = "glucose";
    public const string MeterGlucose = "meter_glucose";
    public const string LabHbA1cResults = "lab_hba1c_results";
    public const string CompressionLows = "compression_lows";
    public const string Treatments = "treatments";
    public const string Foods = "foods";
    public const string Profiles = "profiles";
    public const string TargetGroup = "target_group";
    public const string StateSpans = "state_spans";
    public const string ExerciseMarks = "exercise_marks";
    public const string PumpModes = "pump_modes";
    public const string PumpConnectivity = "pump_connectivity";
    public const string DataExclusions = "data_exclusions";
    public const string DeviceStatus = "device_status";
    public const string DeviceEvents = "device_events";
    public const string SystemEvents = "system_events";
    public const string Trackers = "trackers";
    public const string HeartRate = "heart_rates";
    public const string StepCount = "step_counts";
    public const string FluidIntake = "fluid_intakes";
    public const string BodyWeight = "body_weights";
    public const string Sleep = "sleep";
    public const string SleepSession = "sleep_sessions";
    public const string SleepStage = "sleep_stages";
    public const string SleepBiometricSample = "sleep_biometric_samples";
    public const string AlertExcursions = "alert_excursions";
    public const string AlertInstances = "alert_instances";
    public const string DndWindow = "dnd_windows";

    /// <summary>The category a read of state spans of <paramref name="category"/> is audited under.</summary>
    public static string Of(StateSpanCategory category) => category switch
    {
        StateSpanCategory.PumpMode => PumpModes,
        StateSpanCategory.PumpConnectivity => PumpConnectivity,
        StateSpanCategory.Profile => Profiles,
        StateSpanCategory.DataExclusion => DataExclusions,
        StateSpanCategory.Exercise or StateSpanCategory.Illness or StateSpanCategory.Travel => StateSpans,
        StateSpanCategory.Override or StateSpanCategory.TemporaryTarget or StateSpanCategory.Motion
            or StateSpanCategory.LoopSuspension => Treatments,
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, null),
    };
}

/// <summary>
/// What a custom report run read, by category and record count, for its read-audit row
/// (<see cref="ReportReadAudit"/>). One per request scope; the datasets fill it as they read.
/// </summary>
internal sealed class ReportReadLog
{
    private readonly List<string> _datasets = [];

    public IReadOnlyList<string> Datasets => _datasets;

    public int RecordCount { get; private set; }

    public void Record(string dataset, int records)
    {
        if (!_datasets.Contains(dataset))
            _datasets.Add(dataset);
        RecordCount += records;
    }

    /// <summary>The reads of <paramref name="logs"/> as one log, its categories in the order they were first read.</summary>
    public static ReportReadLog Of(IEnumerable<ReportReadLog> logs)
    {
        var all = new ReportReadLog();
        foreach (var log in logs)
        {
            foreach (var dataset in log.Datasets)
                all.Record(dataset, 0);
            all.RecordCount += log.RecordCount;
        }
        return all;
    }
}
