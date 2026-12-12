using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>
/// The id of a built-in in-app notification action: the value of
/// <see cref="NotificationActionDto.ActionId"/> and of the <c>actionId</c> a client sends to run it.
/// </summary>
/// <remarks>
/// <see cref="NotificationActionDto.ActionId"/> stays a string, because a stored notification or a
/// template can carry an id that is not a member; a handler that meets one reads it as unknown.
/// </remarks>
[JsonConverter(typeof(JsonStringEnumConverter<NotificationActionId>))]
public enum NotificationActionId
{
    /// <summary>Acknowledges the alert the notification raised.</summary>
    [EnumMember(Value = "ack"), JsonStringEnumMemberName("ack")]
    Ack,

    /// <summary>Archives the notification as dismissed.</summary>
    [EnumMember(Value = "dismiss"), JsonStringEnumMemberName("dismiss")]
    Dismiss,

    /// <summary>Archives an external notification as completed after its link is opened.</summary>
    [EnumMember(Value = "navigate"), JsonStringEnumMemberName("navigate")]
    Navigate,

    /// <summary>Accepts a suggested meal match.</summary>
    [EnumMember(Value = "accept"), JsonStringEnumMemberName("accept")]
    Accept,

    /// <summary>Opens what the notification asks the person to review; the web app decides where.</summary>
    [EnumMember(Value = "review"), JsonStringEnumMemberName("review")]
    Review,

    [EnumMember(Value = "manage-keys"), JsonStringEnumMemberName("manage-keys")]
    ManageKeys,

    [EnumMember(Value = "open_connectors"), JsonStringEnumMemberName("open_connectors")]
    OpenConnectors,

    [EnumMember(Value = "open_alerts"), JsonStringEnumMemberName("open_alerts")]
    OpenAlerts,

    [EnumMember(Value = "open_platform_settings"), JsonStringEnumMemberName("open_platform_settings")]
    OpenPlatformSettings,

    [EnumMember(Value = "release_notes"), JsonStringEnumMemberName("release_notes")]
    ReleaseNotes,

    /// <summary>
    /// The link to the alert rule of an <see cref="InAppNotificationType.AlertChannelNotSending"/>
    /// notification. The notification does not carry it; the web app adds it from the rule id in
    /// the metadata.
    /// </summary>
    [EnumMember(Value = "open_rule"), JsonStringEnumMemberName("open_rule")]
    OpenRule,

    /// <summary>
    /// The link to the team of a team notification. The notification does not carry it; the web
    /// app adds it from the team id in the metadata.
    /// </summary>
    [EnumMember(Value = "open_team"), JsonStringEnumMemberName("open_team")]
    OpenTeam,

    /// <summary>
    /// Opens the settings page of the connector a reconnect notification names. The web app answers it
    /// from the connector id in the source id; the server does not run it.
    /// </summary>
    [EnumMember(Value = "open"), JsonStringEnumMemberName("open")]
    Open,
}

public static class NotificationActionIdExtensions
{
    public static string ToWireString(this NotificationActionId id) => EnumWireNames<NotificationActionId>.Of(id);

    /// <summary>The built-in action an incoming id names, or null when it names none.</summary>
    public static NotificationActionId? ParseNotificationActionId(this string? actionId) =>
        EnumWireNames<NotificationActionId>.Parse(actionId, ignoreCase: true);

    /// <summary>
    /// Whether the action only opens a page or dialog in the client and writes nothing on the server,
    /// so a client shows it to anyone who can see the notification. The server still answers a run of
    /// one as it answers any other action.
    /// </summary>
    public static bool OnlyOpensPage(this NotificationActionId id) =>
        id is NotificationActionId.Review
            or NotificationActionId.ReleaseNotes
            or NotificationActionId.OpenConnectors
            or NotificationActionId.OpenAlerts
            or NotificationActionId.OpenPlatformSettings
            or NotificationActionId.OpenRule
            or NotificationActionId.OpenTeam;

    /// <summary>
    /// How the server archives a notification for an action when no handler takes it: the archive is
    /// the whole of <c>dismiss</c> and <c>navigate</c>, and null for any other action.
    /// </summary>
    public static NotificationArchiveReason? BuiltInArchive(this NotificationActionId? id) => id switch
    {
        NotificationActionId.Dismiss => NotificationArchiveReason.Dismissed,
        NotificationActionId.Navigate => NotificationArchiveReason.Completed,
        _ => null,
    };
}
