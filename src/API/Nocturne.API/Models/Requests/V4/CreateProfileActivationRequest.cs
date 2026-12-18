using System.ComponentModel.DataAnnotations;

namespace Nocturne.API.Models.Requests.V4;

/// <summary>A profile switch a person records in Nocturne, starting now.</summary>
/// <seealso cref="Validators.V4.CreateProfileActivationRequestValidator"/>
/// <seealso cref="Services.ProfileActivations.NativeProfileSwitches"/>
public class CreateProfileActivationRequest
{
    public const int MinPercentage = 30;
    public const int MaxPercentage = 250;
    public const int MaxTimeshiftHours = 23;
    public const int MaxDurationMinutes = 7 * 24 * 60;

    /// <summary>A profile in the profile store, by exact name.</summary>
    public string BaseProfileName { get; set; } = string.Empty;

    [Range(MinPercentage, MaxPercentage)]
    public int Percentage { get; set; } = 100;

    [Range(-MaxTimeshiftHours, MaxTimeshiftHours)]
    public int TimeshiftHours { get; set; }

    /// <summary>The length in minutes; null or zero for a permanent switch.</summary>
    [Range(0, MaxDurationMinutes)]
    public int? DurationMinutes { get; set; }

    public string? Notes { get; set; }
}
