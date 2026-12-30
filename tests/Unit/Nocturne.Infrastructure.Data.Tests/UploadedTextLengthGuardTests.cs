using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.Infrastructure.Data.Tests;

/// <summary>
/// Every text column of limited length that an upload writes says what happens to a longer text: it is cut on
/// save (<see cref="FitToColumnAttribute"/>), or it is in one of the lists here with the reason. Without either, one
/// long text refuses every record of its upload.
/// </summary>
/// <remarks>
/// The tables are those of <see cref="V4RecordTables"/> and <see cref="OtherUploadTables"/>. A new upload table
/// outside both is not seen, and neither is whether a reason is true. <c>timezone_timeline</c> is left out: an upload
/// and a connector write only the id of a known time zone there, and every known id fits. The V4 bodies are guarded by
/// <c>ValidatorColumnCapTests</c>.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Category", "Guard")]
public class UploadedTextLengthGuardTests
{
    private static readonly Type[] OtherUploadTables =
    [
        typeof(DeviceStatusExtrasEntity), typeof(DeviceEntity), typeof(FoodEntity), typeof(TreatmentFoodEntity),
        typeof(SettingsEntity), typeof(ConnectorFoodEntryEntity), typeof(SystemEventEntity), typeof(SleepSessionEntity),
        typeof(AidConfigurationEntity), typeof(PatientDeviceEntity), typeof(DeviceClockObservationEntity),
    ];

    /// <summary>
    /// Identities and texts something reads whole, which are never cut. A legacy upload with a longer one is refused
    /// alone: <c>UnstorableText</c> in the API leaves the record out before the write, and a treatment's write tells
    /// which record the store refused. A v3 array of settings is refused whole. A V4 body is capped by its validator. A
    /// record a connector builds is refused alone by <c>ConnectorPublisherBase</c>.
    /// </summary>
    private static readonly string[] RefusedAlone =
    [
        .. Column("legacy_id",
            "sensor_glucose", "meter_glucose", "calibrations", "boluses", "carb_intakes", "bolus_calculations",
            "device_events", "bg_checks", "notes", "aps_snapshots", "pump_snapshots", "uploader_snapshots",
            "sensor_state_reports", "temp_basals", "basal_injections", "site_placements", "profile_activations",
            "therapy_settings", "basal_schedules", "carb_ratio_schedules", "sensitivity_schedules",
            "target_range_schedules"),
        .. Column("data_source",
            "sensor_glucose", "meter_glucose", "calibrations", "boluses", "carb_intakes", "bolus_calculations",
            "device_events", "bg_checks", "notes", "aps_snapshots", "pump_snapshots", "uploader_snapshots",
            "sensor_state_reports", "temp_basals", "basal_injections", "site_placements", "profile_activations",
            "therapy_settings", "basal_schedules", "carb_ratio_schedules", "sensitivity_schedules",
            "target_range_schedules", "heart_rates", "step_counts", "fluid_intakes", "body_weights", "sleep_sessions",
            "device_status_extras"),
        .. Column("sync_identifier",
            "sensor_glucose", "boluses", "carb_intakes", "device_events", "bg_checks", "notes", "aps_snapshots",
            "pump_snapshots", "uploader_snapshots", "temp_basals", "basal_injections", "profile_activations",
            "heart_rates", "step_counts", "fluid_intakes", "body_weights"),
        .. Column("original_id", "state_spans", "sleep_sessions"),
        .. Column("profile_name",
            "therapy_settings", "basal_schedules", "carb_ratio_schedules", "sensitivity_schedules",
            "target_range_schedules"),
        "therapy_settings.timezone", "therapy_settings.units", "therapy_settings.start_date",
        "profile_activations.base_profile_name",
        "foods.external_id", "foods.external_source",
        "connector_food_entries.external_entry_id", "connector_food_entries.external_food_id",
        "system_events.original_id",
        "settings.key", "settings.created_at",
        "patient_devices.serial_number",
    ];

    private const string ParsedValue = "the name of a value the upload is parsed to";

    private const string Hash = "24 hex characters the save works out of the legacy id";
    private const string ObjectId = "only a 24-character ObjectId is stored in it";
    private const string ConnectorConstant = "a constant of the connector";
    private const string ConfigurationText = "AapsConfigurationReader cuts it";
    private const string SleepLabel = "written by a health import or a V4 body, not by a legacy upload";

    /// <summary>Columns no text of an upload reaches at a length of its sender's choice, each with the reason.</summary>
    private static readonly Dictionary<string, string> NotTooLong = new()
    {
        ["boluses.legacy_id_hash"] = Hash,
        ["temp_basals.legacy_id_hash"] = Hash,
        ["carb_intakes.legacy_id_hash"] = Hash,
        ["bg_checks.legacy_id_hash"] = Hash,
        ["notes.legacy_id_hash"] = Hash,
        ["device_events.legacy_id_hash"] = Hash,
        ["bolus_calculations.legacy_id_hash"] = Hash,
        ["profile_activations.legacy_id_hash"] = Hash,
        ["state_spans.legacy_id_hash"] = Hash,
        ["carb_intakes.split_carbs_hash"] = Hash,
        ["devices.type"] = "DeviceService resolves a longer type to no device",
        ["devices.serial"] = "DeviceService resolves a longer serial to no device",
        ["devices.category"] = ParsedValue,
        ["state_spans.state"] = "the setter of StateSpan cuts it",
        ["state_spans.source"] = "the setter of StateSpan cuts it",
        ["state_spans.category"] = ParsedValue,
        ["sensor_glucose.direction"] = ParsedValue,
        ["sensor_glucose.quality"] = ParsedValue,
        ["sensor_glucose.glucose_processing"] = ParsedValue,
        ["sensor_glucose.outside_sensor_range"] = ParsedValue,
        ["boluses.bolus_type"] = ParsedValue,
        ["boluses.bolus_kind"] = ParsedValue,
        ["boluses.pump_record_id"] = "a number, or the sequence numbers a pump gives one bolus",
        ["bolus_calculations.calculation_type"] = ParsedValue,
        ["device_events.event_type"] = ParsedValue,
        ["aps_snapshots.aps_system"] = ParsedValue,
        ["sensor_state_reports.state"] = ParsedValue,
        ["sensor_state_reports.reported_field"] = "the name of the field the state was read from",
        ["temp_basals.origin"] = ParsedValue,
        ["temp_basals.origin_evidence"] = ParsedValue,
        ["temp_basals.pump_record_id"] = "a number",
        ["basal_injections.notes"] = "written by a V4 body or a connector's own text, not by a legacy upload",
        ["site_placements.kind"] = ParsedValue,
        ["site_placements.notes"] = "written by a V4 body alone",
        ["site_placements.body_site"] = ParsedValue,
        ["site_placements.orientation"] = ParsedValue,
        ["profile_activations.phase"] = ParsedValue,
        ["profile_activations.origin"] = ParsedValue,
        ["profile_activations.ended_by"] = "the name of the person who ended it, from subjects.name, which holds one character less",
        ["heart_rates.original_id"] = ObjectId,
        ["step_counts.original_id"] = ObjectId,
        ["fluid_intakes.original_id"] = ObjectId,
        ["body_weights.original_id"] = ObjectId,
        ["foods.original_id"] = ObjectId,
        ["settings.original_id"] = ObjectId,
        ["body_weights.created_at"] = "a time a connector formats, or a V4 body",
        ["connector_food_entries.connector_source"] = ConnectorConstant,
        ["system_events.event_type"] = ParsedValue,
        ["system_events.category"] = ParsedValue,
        ["system_events.code"] = "a code of the connector's service, or a V4 body",
        ["system_events.source"] = ConnectorConstant,
        ["aid_configurations.app"] = ConfigurationText,
        ["aid_configurations.version"] = ConfigurationText,
        ["aid_configurations.aps_plugin"] = ConfigurationText,
        ["aid_configurations.sensitivity_plugin"] = ConfigurationText,
        ["aid_configurations.insulin_plugin"] = ConfigurationText,
        ["aid_configurations.smoothing_plugin"] = ConfigurationText,
        ["aid_configurations.pump"] = ConfigurationText,
        ["patient_devices.device_category"] = ParsedValue,
        ["patient_devices.aid_algorithm"] = ParsedValue,
        ["patient_devices.catalog_id"] = "written by a V4 body, not by a connector",
        ["device_clock_observations.connector"] = ConnectorConstant,
        ["sleep_sessions.timezone"] = SleepLabel,
        ["sleep_sessions.source_device"] = SleepLabel,
        ["sleep_sessions.source_app"] = SleepLabel,
        ["sleep_sessions.type"] = ParsedValue,
        ["sleep_sessions.detection_method"] = ParsedValue,
        ["sleep_sessions.source"] = ParsedValue,
    };

    private static readonly IModel Model =
        new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>().UseNpgsql("Host=unused").Options).Model;

    private static IEnumerable<string> Column(string column, params string[] tables) =>
        tables.Select(table => $"{table}.{column}");

    /// <summary>The text columns of limited length of the upload tables that a save does not cut.</summary>
    private static HashSet<string> UncutColumns() =>
        [.. V4RecordTables.All.Select(t => t.Entity).Concat(OtherUploadTables).Distinct()
            .Select(entity => Model.FindEntityType(entity)!)
            .SelectMany(entity => entity.GetProperties()
                .Where(p => p.ClrType == typeof(string) && p.GetMaxLength() is not null
                    && p.PropertyInfo?.IsDefined(typeof(FitToColumnAttribute), inherit: true) != true)
                .Select(p => $"{entity.GetTableName()}.{p.GetColumnName()}"))];

    [Fact]
    public void EveryLimitedTextColumnAnUploadWritesIsCutOrListedWithAReason()
    {
        UncutColumns().Except(RefusedAlone).Except(NotTooLong.Keys).Should().BeEmpty(
            "a longer text in one of these refuses every record of its upload: cut it with [FitToColumn] when it is only read, or check it before the write");
    }

    [Fact]
    public void EveryListedColumnIsStillAnUncutColumnOfAnUploadTable()
    {
        RefusedAlone.Concat(NotTooLong.Keys).Except(UncutColumns()).Should().BeEmpty(
            "a column that is cut now, or is gone, leaves the list");
    }

    [Fact]
    public void NoColumnIsInBothLists()
    {
        RefusedAlone.Intersect(NotTooLong.Keys).Should().BeEmpty();
    }
}
