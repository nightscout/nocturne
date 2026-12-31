using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.Connectors;

/// <summary>
/// What a connector reads from its source in one step, which the web app names. A member is the data type of
/// the same name, or a batch that several types share.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ConnectorRead>))]
public enum ConnectorRead
{
    Glucose,
    ManualBG,
    Calibrations,
    Boluses,
    BasalInjections,
    CarbIntake,
    BGChecks,
    BolusCalculations,
    Notes,
    DeviceEvents,
    StateSpans,
    TempBasals,
    Profiles,
    DeviceStatus,
    Activity,
    Food,
    Steps,
    HeartRate,
    BodyWeight,
    Sleep,
    Hydration,
    PatientInsulins,
    PatientDevices,
    DeviceAlarms,

    /// <summary>Every type of treatment, from a source that serves them as one collection.</summary>
    Treatments,
}

/// <summary>The read whose failure gave a sync its <see cref="ConnectorSyncReason"/>.</summary>
/// <param name="Read">What was read.</param>
/// <param name="Status">The status number of the answer; null when none came, or when it could not be read.</param>
public sealed record ConnectorFailedRead(ConnectorRead Read, int? Status = null)
{
    /// <summary>Whether a sync that failed for <paramref name="reason"/> can have failed at a read.</summary>
    public static bool Explains(ConnectorSyncReason? reason) =>
        reason is ConnectorSyncReason.Failed
            or ConnectorSyncReason.FetchFailed
            or ConnectorSyncReason.AccessRefused
            or ConnectorSyncReason.RateLimited
            or ConnectorSyncReason.SourceUnreachable
            or ConnectorSyncReason.SourceUnavailable
            or ConnectorSyncReason.AnswerUnreadable;
}
