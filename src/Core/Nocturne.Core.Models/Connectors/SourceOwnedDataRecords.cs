using Nocturne.Core.Models.Services;

namespace Nocturne.Core.Models.Connectors;

/// <summary>
/// The data types the source-owned data module counts and deletes under. Each is the name of a
/// <c>SyncDataType</c> member, which Core cannot reference.
/// </summary>
public static class SourceDataTypes
{
    public const string Glucose = "Glucose";
    public const string ManualBG = "ManualBG";
    public const string Calibrations = "Calibrations";
    public const string Boluses = "Boluses";
    public const string CarbIntake = "CarbIntake";
    public const string BGChecks = "BGChecks";
    public const string BolusCalculations = "BolusCalculations";
    public const string Notes = "Notes";
    public const string DeviceEvents = "DeviceEvents";
    public const string DeviceAlarms = "DeviceAlarms";
    public const string StateSpans = "StateSpans";
    public const string TempBasals = "TempBasals";
    public const string BasalInjections = "BasalInjections";
    public const string Profiles = "Profiles";
    public const string DeviceStatus = "DeviceStatus";
    public const string Steps = "Steps";
    public const string HeartRate = "HeartRate";
    public const string BodyWeight = "BodyWeight";
    public const string Hydration = "Hydration";
    public const string Food = "Food";
}

/// <summary>
/// One table's rows inside a discovery window that share a source key, <c>DataSource ?? Device</c>
/// (a state span's <c>Source</c>).
/// </summary>
/// <param name="DataType">A <see cref="SourceDataTypes"/> name.</param>
/// <param name="Handle">Which handle <paramref name="Key"/> is, or null when the table cannot tell.</param>
public sealed record SourceBucket(
    string DataType,
    string? Key,
    long Count,
    int CountLast24Hours,
    DateTime Latest,
    DateTime? Oldest,
    SourceHandle? Handle);

/// <summary>
/// One table's rows inside a discovery window that share a writer and both origin handles.
/// </summary>
/// <param name="DataType">A <see cref="SourceDataTypes"/> name.</param>
/// <param name="WriterGrantId">The credential that inserted the rows, or null when none is recorded.</param>
/// <param name="Device">
/// The device string the uploader reported. A state span records one undifferentiated origin, which
/// arrives here with <paramref name="DataSource"/> null.
/// </param>
public sealed record WriterBucket(
    string DataType,
    Guid? WriterGrantId,
    string? DataSource,
    string? Device,
    long Count,
    int CountLast24Hours,
    DateTime Latest,
    DateTime Oldest);

/// <summary>The label a person gave the token that sends the readings of one <c>Device</c>.</summary>
public sealed record DeviceTokenLabel(string Device, string Label);

/// <summary>Sensor glucose inside a discovery window from one <c>Device</c>.</summary>
/// <param name="DataSource">The greatest data source among its rows, or null when none carries one.</param>
public sealed record GlucoseDeviceStats(
    string Device,
    string? DataSource,
    long Count,
    int CountLast24Hours,
    DateTime Latest,
    DateTime Oldest);

/// <summary>The latest APS snapshot inside a discovery window from one <c>Device</c>.</summary>
/// <param name="DataSource">The greatest data source among its rows, or null when none carries one.</param>
/// <param name="AidAlgorithm">The algorithm its newest snapshot was attributed to, as stored.</param>
public sealed record ApsDeviceLastSeen(string Device, string? DataSource, DateTime Latest, string? AidAlgorithm = null);

/// <summary>One data type's rows of a source.</summary>
/// <param name="DataType">A <see cref="SourceDataTypes"/> name.</param>
/// <param name="Latest">Null when nothing is stored, or only food planned for later.</param>
/// <param name="Oldest">Null when the read does not report it, or nothing is stored.</param>
public sealed record SourceTypeStats(
    string DataType,
    long Count,
    int CountLast24Hours,
    DateTime? Latest = null,
    DateTime? Oldest = null)
{
    /// <summary>These rows and <paramref name="more"/> of the same type.</summary>
    public SourceTypeStats Plus(SourceTypeStats more) => this with
    {
        Count = Count + more.Count,
        CountLast24Hours = CountLast24Hours + more.CountLast24Hours,
        Latest = more.Latest is { } latest && !(Latest >= latest) ? latest : Latest,
        Oldest = more.Oldest is { } oldest && !(Oldest <= oldest) ? oldest : Oldest,
    };
}

/// <summary>What a soft delete of a source's rows removed.</summary>
/// <param name="DeletedCounts">
/// Records deleted, by <see cref="SourceDataTypes"/> name, counted as a source's summary counts them, non-zero only.
/// </param>
public sealed record SourcePurgeResult(IReadOnlyDictionary<string, long> DeletedCounts);
