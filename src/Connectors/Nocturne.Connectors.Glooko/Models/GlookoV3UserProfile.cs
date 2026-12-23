using System.Text.Json.Serialization;

namespace Nocturne.Connectors.Glooko.Models;

/// <summary>
///     Response from /api/v3/session/users endpoint
/// </summary>
public class GlookoV3UsersResponse
{
    [JsonPropertyName("currentUser")] public GlookoV3User? CurrentUser { get; set; }

    [JsonPropertyName("currentPatient")] public GlookoV3User? CurrentPatient { get; set; }

    /// <summary>
    ///     The person the connector imports: their Glooko code, meter units and time zone belong together, so all
    ///     three are read from here.
    /// </summary>
    [JsonIgnore]
    public GlookoV3User? Account => CurrentUser ?? CurrentPatient;

    /// <summary>
    ///     Whether the answer names a patient who is not the signed-in user. The Glooko code decides when both have
    ///     one, as it is what data is requested by, then the id, which assumes that both ids are of one kind. An answer
    ///     that gives neither for one of them does not show two people.
    /// </summary>
    /// <remarks>
    ///     No captured answer shows the two apart, so it is not known whose data such a sign-in should import:
    ///     <c>currentPatient</c> may be only the person viewed last. A V3 session stores nothing until that is known.
    ///     The V2 sign-in names no patient, so nothing is compared there: it imports the signed-in user.
    /// </remarks>
    [JsonIgnore]
    public bool PatientIsAnotherPerson =>
        CurrentUser is { } user && CurrentPatient is { } patient
        && (Differ(user.GlookoCode, patient.GlookoCode) ?? Differ(user.Id, patient.Id) ?? false);

    private static bool? Differ(string? user, string? patient) =>
        string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(patient)
            ? null
            : !string.Equals(user.Trim(), patient.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
///     Glooko user profile with settings
/// </summary>
public class GlookoV3User
{
    [JsonPropertyName("id")] public string? Id { get; set; }

    [JsonPropertyName("firstName")] public string? FirstName { get; set; }

    [JsonPropertyName("lastName")] public string? LastName { get; set; }

    [JsonPropertyName("email")] public string? Email { get; set; }

    [JsonPropertyName("glookoCode")] public string? GlookoCode { get; set; }

    /// <summary>
    ///     Meter units preference: "mgdl" or "mmoll". Null when Glooko does not give it, never a default: a mmol/L
    ///     reading taken as mg/dL would be stored as a severe low.
    /// </summary>
    [JsonPropertyName("meterUnits")]
    public string? MeterUnits { get; set; }

    /// <summary>
    ///     User's timezone (note: Glooko stores times as "fake UTC" already adjusted)
    /// </summary>
    [JsonPropertyName("timezone")]
    public string? Timezone { get; set; }

    /// <summary>
    ///     Whether user has a closed-loop device connected
    /// </summary>
    [JsonPropertyName("hasClosedLoopDevice")]
    public bool HasClosedLoopDevice { get; set; }

    [JsonPropertyName("preference")] public GlookoV3Preference? Preference { get; set; }

    [JsonPropertyName("lastSyncTimestamps")]
    public GlookoV3LastSyncTimestamps? LastSyncTimestamps { get; set; }
}

/// <summary>
///     User preferences including units and target ranges
/// </summary>
public class GlookoV3Preference
{
    /// <summary>
    ///     Meter units preference: "mgdl" or "mmoll". Null when Glooko does not give it, never a default: a mmol/L
    ///     reading taken as mg/dL would be stored as a severe low.
    /// </summary>
    [JsonPropertyName("meterUnits")]
    public string? MeterUnits { get; set; }

    /// <summary>
    ///     Normal glucose min (internal scaled units)
    /// </summary>
    [JsonPropertyName("normalGlucoseMin")]
    public int? NormalGlucoseMin { get; set; }

    /// <summary>
    ///     Before meal normal glucose max (internal scaled units)
    /// </summary>
    [JsonPropertyName("beforeMealNormalGlucoseMax")]
    public int? BeforeMealNormalGlucoseMax { get; set; }

    /// <summary>
    ///     After meal normal glucose max (internal scaled units)
    /// </summary>
    [JsonPropertyName("afterMealNormalGlucoseMax")]
    public int? AfterMealNormalGlucoseMax { get; set; }

    [JsonPropertyName("language")] public string? Language { get; set; }
}

/// <summary>
///     Last sync timestamps by device type
/// </summary>
public class GlookoV3LastSyncTimestamps
{
    [JsonPropertyName("meter")] public string? Meter { get; set; }

    [JsonPropertyName("pump")] public string? Pump { get; set; }

    [JsonPropertyName("cgmDevice")] public string? CgmDevice { get; set; }

    [JsonPropertyName("insulinPen")] public string? InsulinPen { get; set; }

    [JsonPropertyName("lastSyncTimestamp")]
    public string? LastSyncTimestamp { get; set; }
}