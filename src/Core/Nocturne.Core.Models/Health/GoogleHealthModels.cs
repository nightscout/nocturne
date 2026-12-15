using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Core.Models.Health;

[JsonConverter(typeof(JsonStringEnumConverter<GoogleHealthSyncPhase>))]
public enum GoogleHealthSyncPhase
{
    [EnumMember(Value = "queued"), JsonStringEnumMemberName("queued")]
    Queued,

    [EnumMember(Value = "preparing"), JsonStringEnumMemberName("preparing")]
    Preparing,

    [EnumMember(Value = "refreshing_session"), JsonStringEnumMemberName("refreshing_session")]
    RefreshingSession,

    [EnumMember(Value = "reading"), JsonStringEnumMemberName("reading")]
    Reading,

    [EnumMember(Value = "validating"), JsonStringEnumMemberName("validating")]
    Validating,

    [EnumMember(Value = "integrating"), JsonStringEnumMemberName("integrating")]
    Integrating
}

public class GoogleHealthOptions
{
    [MaxLength(32)] public string[] DataTypes { get; set; } = [];
    [Range(1, 90)] public int HistoryDays { get; set; } = 7;
    public DateTimeOffset? ImportFrom { get; set; }
    public bool PreviewOnly { get; set; }

    /// <summary>
    /// Whether imported nutrition logs become carb entries that count toward carbs on board, one per
    /// log, for a person who logs carbs only in Google Health. Off, each log is a food entry offered as
    /// a match to the carb entries a pump or loop recorded. Null keeps the saved choice, so a save that
    /// does not name it never removes or creates carb entries.
    /// </summary>
    public bool? NutritionAsCarbs { get; set; }

    /// <summary>
    /// Whether a loop or follower reading the legacy treatments API gets the carbs of a log imported as it
    /// was eaten, with <see cref="NutritionAsCarbs"/>. Off, every such carb entry is held from them and counts
    /// only in Nocturne; turning it off deletes, for them, the entries they already got. Null keeps the saved
    /// choice; it is always off without <see cref="NutritionAsCarbs"/>.
    /// </summary>
    public bool? NutritionToLoops { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<GoogleHealthCategoryKind>))]
public enum GoogleHealthCategoryKind
{
    [EnumMember(Value = "vitals"), JsonStringEnumMemberName("vitals")]
    Vitals,

    [EnumMember(Value = "activity"), JsonStringEnumMemberName("activity")]
    Activity,

    [EnumMember(Value = "body_measurement"), JsonStringEnumMemberName("body_measurement")]
    BodyMeasurement,

    [EnumMember(Value = "nutrition"), JsonStringEnumMemberName("nutrition")]
    Nutrition,

    [EnumMember(Value = "sleep"), JsonStringEnumMemberName("sleep")]
    Sleep,

    [EnumMember(Value = "cycle_tracking"), JsonStringEnumMemberName("cycle_tracking")]
    CycleTracking
}

[JsonConverter(typeof(JsonStringEnumConverter<GoogleHealthTypeState>))]
public enum GoogleHealthTypeState
{
    [EnumMember(Value = "read_failed"), JsonStringEnumMemberName("read_failed")]
    ReadFailed,

    [EnumMember(Value = "no_readonly_scope"), JsonStringEnumMemberName("no_readonly_scope")]
    NoReadonlyScope,

    [EnumMember(Value = "not_readable"), JsonStringEnumMemberName("not_readable")]
    NotReadable,

    [EnumMember(Value = "not_yet_supported"), JsonStringEnumMemberName("not_yet_supported")]
    NotYetSupported,

    [EnumMember(Value = "not_scanned"), JsonStringEnumMemberName("not_scanned")]
    NotScanned,

    [EnumMember(Value = "permission_not_granted"), JsonStringEnumMemberName("permission_not_granted")]
    PermissionNotGranted,

    [EnumMember(Value = "needs_attention"), JsonStringEnumMemberName("needs_attention")]
    NeedsAttention,

    [EnumMember(Value = "importing"), JsonStringEnumMemberName("importing")]
    Importing,

    [EnumMember(Value = "importing_no_data"), JsonStringEnumMemberName("importing_no_data")]
    ImportingNoData,

    [EnumMember(Value = "available"), JsonStringEnumMemberName("available")]
    Available,

    [EnumMember(Value = "available_no_data"), JsonStringEnumMemberName("available_no_data")]
    AvailableNoData
}

/// <summary>
/// Where the connection is in its lifecycle, the first that applies in declaration order. A
/// failure is reported separately, by <see cref="GoogleHealthStatus.ErrorCode"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<GoogleHealthConnectionState>))]
public enum GoogleHealthConnectionState
{
    [EnumMember(Value = "unavailable"), JsonStringEnumMemberName("unavailable")]
    Unavailable,

    [EnumMember(Value = "disconnected"), JsonStringEnumMemberName("disconnected")]
    Disconnected,

    [EnumMember(Value = "review_required"), JsonStringEnumMemberName("review_required")]
    ReviewRequired,

    [EnumMember(Value = "nothing_selected"), JsonStringEnumMemberName("nothing_selected")]
    NothingSelected,

    [EnumMember(Value = "syncing"), JsonStringEnumMemberName("syncing")]
    Syncing,

    [EnumMember(Value = "active"), JsonStringEnumMemberName("active")]
    Active
}

/// <summary>What the last inventory scan found for a data type.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GoogleHealthFound>))]
public enum GoogleHealthFound
{
    [EnumMember(Value = "not_scanned"), JsonStringEnumMemberName("not_scanned")]
    NotScanned,

    [EnumMember(Value = "no_permission"), JsonStringEnumMemberName("no_permission")]
    NoPermission,

    [EnumMember(Value = "scan_failed"), JsonStringEnumMemberName("scan_failed")]
    ScanFailed,

    [EnumMember(Value = "found"), JsonStringEnumMemberName("found")]
    Found,

    [EnumMember(Value = "none"), JsonStringEnumMemberName("none")]
    None
}

public class GoogleHealthCategory
{
    public GoogleHealthCategoryKind Kind { get; set; }
    /// <summary>Whether any type in the category can be newly selected for import.</summary>
    public bool HasSelectable { get; set; }
    public GoogleHealthDataTypeStatus[] Types { get; set; } = [];
}

public class GoogleHealthDataTypeStatus
{
    public string DataType { get; set; } = "";
    public string? Destination { get; set; }
    public GoogleHealthTypeState State { get; set; }
    public GoogleHealthFound Found { get; set; }
    public int Count { get; set; }
    /// <summary>Whether the type may be added to the import selection.</summary>
    public bool Selectable { get; set; }
    public string? ErrorCode { get; set; }
}

public class GoogleHealthStatus
{
    /// <summary>Whether the instance operator has configured a Google client to connect through.</summary>
    public bool Available { get; set; }
    public GoogleHealthConnectionState ConnectionState { get; set; }
    public bool Configured { get; set; }
    public bool Connected { get; set; }
    /// <summary>
    /// Whether the connected grant lacks a scope Nocturne can import under that no sign-in asked for,
    /// so a sign-in can give it more access without a disconnect. A scope the person declined is not counted.
    /// </summary>
    public bool AccessMissing { get; set; }
    /// <summary>
    /// Whether the connected grant lacks a scope Nocturne can import under that the last sign-in asked for, so the
    /// person declined it. A sign-in can still give it without a disconnect.
    /// </summary>
    public bool AccessDeclined { get; set; }
    public bool IsDisconnecting { get; set; }
    public string[] SelectedTypes { get; set; } = [];
    public GoogleHealthCategory[] Categories { get; set; } = [];
    public int HistoryDays { get; set; } = 7;
    public DateTimeOffset? ImportFrom { get; set; }
    /// <summary><see cref="GoogleHealthOptions.NutritionAsCarbs"/> as saved.</summary>
    public bool NutritionAsCarbs { get; set; }
    /// <summary><see cref="GoogleHealthOptions.NutritionToLoops"/> as saved.</summary>
    public bool NutritionToLoops { get; set; }
    public DateTimeOffset? LastAttempt { get; set; }
    public DateTimeOffset? LastSync { get; set; }
    public DateTimeOffset? BackfillSyncedThrough { get; set; }
    public bool BackfillComplete { get; set; }
    public string? ErrorCode { get; set; }
    /// <summary>The reason <see cref="ErrorCode"/> stands for, which the web app translates; null when there is no error.</summary>
    public ConnectorSyncReason? ErrorReason { get; set; }
    public string[] ErrorDataTypes { get; set; } = [];
    public bool PreviewRequired { get; set; }
    public bool IsSyncing { get; set; }
    public GoogleHealthSyncPhase? SyncPhase { get; set; }
    public string? SyncDataType { get; set; }
    public int SyncCompletedDataTypes { get; set; }
    public int SyncTotalDataTypes { get; set; }
    public int SyncPagesRead { get; set; }
    public int? SyncProgressPercent { get; set; }
}

/// <summary>A data type in Google's catalog and whether, and where, Nocturne can import it.</summary>
public class GoogleHealthCapability
{
    public string DataType { get; set; } = "";
    public GoogleHealthCategoryKind Category { get; set; }
    public bool Supported { get; set; }
    public string? Destination { get; set; }
    /// <summary>Why an unsupported type cannot be read; null when Nocturne simply lacks it.</summary>
    public GoogleHealthTypeState? UnavailableReason { get; set; }
}

/// <summary>One data type's result from the last inventory scan.</summary>
public record GoogleHealthInventoryItem(string DataType, int Count, string? ErrorCode);

public class GoogleHealthAuthorize { public string Url { get; set; } = ""; }
public class GoogleHealthCallback
{
    [Required, MaxLength(1024)] public string State { get; set; } = "";
    [Required, MaxLength(4096)] public string Code { get; set; } = "";
}

public class GoogleHealthReading
{
    public string DataType { get; set; } = "";
    public string? OriginalId { get; set; }
    public long Mills { get; set; }
    public long? EndMills { get; set; }
    public int? UtcOffsetMinutes { get; set; }
    public decimal Value { get; set; }
    public string Unit { get; set; } = "";
}

/// <summary>One food a person logged in Google Health (a <c>nutrition-log</c> data point).</summary>
public class GoogleHealthNutritionLog
{
    /// <summary>The data point's resource name; null when Google sent none.</summary>
    public string? OriginalId { get; set; }

    public long StartMills { get; set; }
    public long EndMills { get; set; }

    /// <summary>The offset from UTC, in minutes, where the food was eaten; null when Google sent none.</summary>
    public int? UtcOffsetMinutes { get; set; }

    /// <summary>Google's meal type, as sent (<c>BREAKFAST</c>, <c>LUNCH</c>, ...); null when unspecified.</summary>
    public string? MealType { get; set; }

    /// <summary>The food's name (<c>foodDisplayName</c>).</summary>
    public string FoodName { get; set; } = "";

    /// <summary>The resource name of the identified food the log refers to; null for a food logged by name.</summary>
    public string? FoodResource { get; set; }

    public decimal? ServingAmount { get; set; }

    /// <summary>The serving unit's display name, or its resource name when Google sent no display name.</summary>
    public string? ServingUnit { get; set; }

    public decimal? EnergyKcal { get; set; }
    public decimal? CarbsGrams { get; set; }
    public decimal? FatGrams { get; set; }
    public decimal? ProteinGrams { get; set; }
    public decimal? FiberGrams { get; set; }

    /// <summary>
    /// Every nutrient Google sent: its <c>nutrients</c> list in grams, and <c>energyFromFat</c> in kcal.
    /// </summary>
    public List<FoodNutrient> Nutrients { get; set; } = [];
}
