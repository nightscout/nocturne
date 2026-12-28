using System.Text.Json.Serialization;

namespace Nocturne.Core.Models.V4;

/// <summary>Why a named profile cannot be deleted, or <see cref="None"/> when it can.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProfileDeletionRefusal>))]
public enum ProfileDeletionRefusal
{
    /// <summary>The delete is allowed.</summary>
    None,

    /// <summary>No profile has that name, compared case-sensitively.</summary>
    NotFound,

    /// <summary>The only profile stored. Without it the calculations have no settings to read.</summary>
    OnlyProfile,

    /// <summary>
    /// The default profile now: the one the calculations read when no profile switch is active. The
    /// person chooses another default first, so that the delete does not choose one.
    /// </summary>
    DefaultProfile,

    /// <summary>
    /// Not the default now, but the default of a profile document that starts later and follows the chosen
    /// default, as the newest does. The person chooses another default first, which also moves that one.
    /// </summary>
    DefaultLater,

    /// <summary>
    /// The default of a profile document that starts later and is not the newest. Another choice of default
    /// does not change it, so the profile stays until that document has ended.
    /// </summary>
    DefaultPlanned,
}

/// <summary>What can be done with a stored profile now.</summary>
/// <param name="ProfileName">The profile's exact name.</param>
/// <param name="DeleteRefusal">Why a delete of it is refused, which is also what the delete itself answers.</param>
/// <param name="DefaultFrom">When it becomes the default, for <see cref="ProfileDeletionRefusal.DefaultLater"/>; else null.</param>
/// <param name="DefaultUntil">
/// When the last document that keeps it from being deleted ends, for <see cref="ProfileDeletionRefusal.DefaultPlanned"/>; else null.
/// </param>
/// <param name="CanMakeDefault">
/// Whether choosing it as the default changes anything: it is not the default now, or a profile document
/// that starts later has another default.
/// </param>
public record ProfileStanding(
    string ProfileName,
    ProfileDeletionRefusal DeleteRefusal,
    DateTime? DefaultFrom,
    DateTime? DefaultUntil,
    bool CanMakeDefault);
