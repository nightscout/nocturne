using System.ComponentModel.DataAnnotations;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Models.Requests.V4;

/// <summary>
/// A profile switch an AID uploader made, sent with the key it syncs on: a switch to a stored profile
/// at <see cref="Timestamp"/>.
/// </summary>
/// <remarks>
/// Sending the same <see cref="DataSource"/> and <see cref="SyncIdentifier"/> again updates the
/// switch in place, unless it ended before the hours the credential is limited to.
/// </remarks>
/// <seealso cref="Validators.V4.UpsertProfileActivationRequestValidator"/>
/// <seealso cref="Services.ProfileActivations.UploadedProfileSwitches"/>
public class UpsertProfileActivationRequest : IBulkUpsertRequest
{
    /// <summary>When the switch was made.</summary>
    public DateTimeOffset Timestamp { get; set; }

    public int? UtcOffset { get; set; }

    public string? Device { get; set; }

    /// <summary>
    /// The registered <see cref="PatientDevice"/> the switch ran on. When omitted, the server attributes
    /// it as it attributes other pump records, keeping a link it already made. Send the empty GUID to
    /// state that it ran on no registered device.
    /// </summary>
    public Guid? PatientDeviceId { get; set; }

    public string? App { get; set; }

    /// <summary>The uploader; with <see cref="SyncIdentifier"/>, the key the switch syncs on.</summary>
    public string? DataSource { get; set; }

    /// <summary>The switch's identifier within <see cref="DataSource"/>.</summary>
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// <see cref="ProfileActivationPhase.Requested"/> when the switch is asked of the pump, or
    /// <see cref="ProfileActivationPhase.Effective"/> when it is what the uploader runs, as a closed
    /// loop that applies its switches itself reports them. An uploader that reports effective switches
    /// is read only from them from its first one on, and a switch recorded in Nocturne does not apply
    /// while one is in force (<see cref="Services.ProfileActivations.ProfileActivationSelection"/>).
    /// Requested when omitted.
    /// </summary>
    public ProfileActivationPhase Phase { get; set; } = ProfileActivationPhase.Requested;

    /// <summary>The stored profile switched to, by exact name.</summary>
    public string BaseProfileName { get; set; } = string.Empty;

    [Range(CreateProfileActivationRequest.MinPercentage, CreateProfileActivationRequest.MaxPercentage)]
    public int Percentage { get; set; } = 100;

    [Range(-CreateProfileActivationRequest.MaxTimeshiftHours, CreateProfileActivationRequest.MaxTimeshiftHours)]
    public int TimeshiftHours { get; set; }

    /// <summary>The length in minutes; null or zero for a permanent switch.</summary>
    [Range(0, CreateProfileActivationRequest.MaxDurationMinutes)]
    public int? DurationMinutes { get; set; }

    /// <summary>Who or what made the switch.</summary>
    public string? EnteredBy { get; set; }

    public string? Notes { get; set; }
}
