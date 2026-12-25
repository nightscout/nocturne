using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.V4;

/// <summary>What the CGM a person named the primary is doing now.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PrimaryCgmState>))]
public enum PrimaryCgmState
{
    /// <summary>No CGM is named the primary.</summary>
    None,

    /// <summary>It has a recent reading with a value, which alerts and the current glucose read.</summary>
    Sending,

    /// <summary>It has no recent reading with a value, so alerts and the current glucose read the newest reading of any CGM.</summary>
    NotSending,

    /// <summary>
    /// It ended or was deleted, so everything works as with none named. A person has not said yet which CGM follows it.
    /// </summary>
    NotInUse,
}

/// <summary>The CGM named the primary, and those that can be.</summary>
public class PrimaryCgmStatus
{
    public PrimaryCgmState State { get; set; }

    /// <summary>The <see cref="PatientDevice"/> named the primary, also while it is not in use; null with none named.</summary>
    public Guid? PatientDeviceId { get; set; }

    /// <summary><see cref="PatientDeviceExtensions.DisplayName"/> of the named device; null with none named.</summary>
    public string? Name { get; set; }

    /// <summary>The CGMs in use today, in priority order: the ones that can be named the primary.</summary>
    public IReadOnlyList<Guid> CgmsInUse { get; set; } = [];
}
