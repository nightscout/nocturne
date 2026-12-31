using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.API.Models;

/// <summary>A type of record that a source's latest records are listed under.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LatestRecordType>))]
public enum LatestRecordType
{
    [EnumMember(Value = "sensorGlucose"), JsonStringEnumMemberName("sensorGlucose")] SensorGlucose,
    [EnumMember(Value = "meterGlucose"), JsonStringEnumMemberName("meterGlucose")] MeterGlucose,
    [EnumMember(Value = "calibration"), JsonStringEnumMemberName("calibration")] Calibration,
    [EnumMember(Value = "bolus"), JsonStringEnumMemberName("bolus")] Bolus,
    [EnumMember(Value = "carbIntake"), JsonStringEnumMemberName("carbIntake")] CarbIntake,
    [EnumMember(Value = "bolusCalculation"), JsonStringEnumMemberName("bolusCalculation")] BolusCalculation,
    [EnumMember(Value = "deviceEvent"), JsonStringEnumMemberName("deviceEvent")] DeviceEvent,
    [EnumMember(Value = "bgCheck"), JsonStringEnumMemberName("bgCheck")] BGCheck,
    [EnumMember(Value = "note"), JsonStringEnumMemberName("note")] Note,
    [EnumMember(Value = "apsSnapshot"), JsonStringEnumMemberName("apsSnapshot")] ApsSnapshot,
    [EnumMember(Value = "pumpSnapshot"), JsonStringEnumMemberName("pumpSnapshot")] PumpSnapshot,
    [EnumMember(Value = "uploaderSnapshot"), JsonStringEnumMemberName("uploaderSnapshot")] UploaderSnapshot,
    [EnumMember(Value = "sensorStateReport"), JsonStringEnumMemberName("sensorStateReport")] SensorStateReport,
    [EnumMember(Value = "deviceStatusExtras"), JsonStringEnumMemberName("deviceStatusExtras")] DeviceStatusExtras,
    [EnumMember(Value = "tempBasal"), JsonStringEnumMemberName("tempBasal")] TempBasal,
    [EnumMember(Value = "basalInjection"), JsonStringEnumMemberName("basalInjection")] BasalInjection,
    [EnumMember(Value = "stateSpan"), JsonStringEnumMemberName("stateSpan")] StateSpan,
    [EnumMember(Value = "profileActivation"), JsonStringEnumMemberName("profileActivation")] ProfileActivation,
    [EnumMember(Value = "heartRate"), JsonStringEnumMemberName("heartRate")] HeartRate,
    [EnumMember(Value = "stepCount"), JsonStringEnumMemberName("stepCount")] StepCount,
    [EnumMember(Value = "fluidIntake"), JsonStringEnumMemberName("fluidIntake")] FluidIntake,
    [EnumMember(Value = "bodyWeight"), JsonStringEnumMemberName("bodyWeight")] BodyWeight,
}

/// <summary>One stored record of a source.</summary>
public class LatestRecord
{
    public Guid Id { get; set; }

    /// <summary>When the record happened, in Unix milliseconds, by the clock of what sent it.</summary>
    public long Mills { get; set; }

    /// <summary>When Nocturne stored the record, in Unix milliseconds. A later change does not move it.</summary>
    public long ReceivedMills { get; set; }

    /// <summary>Why the app does not show the record, or null when it does.</summary>
    public RecordHiddenReason? HiddenBy { get; set; }

    /// <summary>
    /// The stored values, as the model of the record's type. The fields of the upload that have no place of their own
    /// are in <c>additionalProperties</c>. It is not the upload: a value Nocturne changed on arrival is in its new form.
    /// </summary>
    public object Record { get; set; } = null!;
}

/// <summary>The last stored records of one type.</summary>
public class LatestRecordsOfType
{
    public LatestRecordType Type { get; set; }

    /// <summary>The last stored first.</summary>
    public List<LatestRecord> Records { get; set; } = [];
}

/// <summary>What one source sent last.</summary>
public class LatestRecords
{
    /// <summary>
    /// The app's or connector's name, a token's label, or how the connections list describes a source with no
    /// connection. Null for a token with no label.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>The name the records of a source with no connection carry. Null for a connection.</summary>
    public string? ReportedAs { get; set; }

    /// <summary>What made the records, for a source with no connection.</summary>
    public DataSourceKind? Kind { get; set; }

    /// <summary>The types the source has records of. A type with none is left out.</summary>
    public List<LatestRecordsOfType> Types { get; set; } = [];

    /// <summary>The most records listed for one type.</summary>
    public int LimitPerType { get; set; }

    /// <summary>Days back from now in which a listed record was stored.</summary>
    public int WindowDays { get; set; }

    /// <summary>Whether the reader's access leaves out record types, so a missing type is not proof that none arrived.</summary>
    public bool TypesWithheld { get; set; }

    /// <summary>Whether the reader sees only records that happened in the last 24 hours, however late they arrived.</summary>
    public bool LimitedTo24Hours { get; set; }

    /// <summary>
    /// How many entries of the rejected uploads name this source, of any age. An upload does not say which
    /// connection sent it, so it is matched by the names of the connector, app and device. Null for a reader who may not open the rejected uploads.
    /// </summary>
    public int? RejectedUploads { get; set; }
}
