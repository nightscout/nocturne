using Nocturne.Core.Models.SetupHub;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// The profile activations at one moment, as the profile page shows them: what applies, what an AID
/// system reports, and the switch a person recorded in Nocturne.
/// </summary>
public sealed class ProfileActivationStatus
{
    /// <summary>The activation that applies; null when the profile store's default does.</summary>
    public ProfileActivationDto? Active { get; set; }

    /// <summary>The effective activation an AID system reports its pump runs, when one is in force.</summary>
    public ProfileActivationDto? Reported { get; set; }

    /// <summary>The newest switch recorded in Nocturne that is running, whether or not it applies.</summary>
    public ProfileActivationDto? Recorded { get; set; }

    /// <summary>
    /// Whether a switch recorded in Nocturne applies now: false while an AID system reports what its
    /// pump runs.
    /// </summary>
    public bool RecordedSwitchesApply { get; set; }

    /// <summary>
    /// Whether the stored profile <see cref="Recorded"/> names has schedules other than the ones it was
    /// recorded with. The switch keeps running those; switching again takes up the current ones.
    /// </summary>
    public bool RecordedProfileChanged { get; set; }

    /// <summary>
    /// The stored profile the calculations read now, save for schedules an active switch carries itself, which
    /// take precedence. Never null, so a client that finds none is asking a server from before this was served.
    /// </summary>
    public ProfileInUse ProfileInUse { get; set; } = new();
}

/// <summary>The stored profile read at one moment, and who manages it.</summary>
public sealed class ProfileInUse
{
    /// <summary>The profile's name; "Default" when no profile is stored.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Where the profile comes from: <see cref="TherapySource.Entered"/> when a person sets its values here,
    /// and <see cref="TherapySource.None"/> when no profile is stored.
    /// </summary>
    public TherapySource Source { get; set; }

    /// <summary>The source that wrote the profile, when it recorded one.</summary>
    public string? DataSource { get; set; }

    /// <inheritdoc cref="TherapySettings.EnteredBy"/>
    public string? EnteredBy { get; set; }
}
