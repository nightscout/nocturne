using Nocturne.Core.Models.SetupHub;

namespace Nocturne.Core.Models.V4;

/// <summary>
/// Where a stored therapy profile comes from, read off its newest settings row, and so whether a person
/// can change its values in Nocturne.
/// </summary>
public sealed record ProfileOrigin
{
    /// <summary>
    /// How long after its last update an uploaded profile keeps a hand-entered one from becoming the default.
    /// </summary>
    public static readonly TimeSpan RecentUpdateWindow = TimeSpan.FromDays(30);

    public required string ProfileName { get; init; }

    /// <inheritdoc cref="ProfileDisplayName.Of"/>
    public string DisplayName => ProfileDisplayName.Of(ProfileName);

    /// <summary><see cref="TherapySource.None"/> only for a name no settings row is stored under.</summary>
    public required TherapySource Source { get; init; }

    /// <summary>The app that sent the profile, when it says; null for one entered by hand.</summary>
    public string? SourceName { get; init; }

    /// <summary>
    /// When an uploaded profile last had an update; null for one entered by hand.
    /// </summary>
    public DateTime? LastUpdate { get; init; }

    /// <summary>Whether <see cref="LastUpdate"/> lies within <see cref="RecentUpdateWindow"/>.</summary>
    public bool UpdatedRecently { get; init; }

    /// <summary>
    /// Whether the version in force was entered by hand: always for an editable profile, and for an app's while the
    /// app dates its own version earlier.
    /// </summary>
    public bool ValuesEnteredHere { get; init; }

    /// <summary>Whether a person can change the values here: only of a profile entered by hand.</summary>
    public bool IsEditable => Source == TherapySource.Entered;
}
