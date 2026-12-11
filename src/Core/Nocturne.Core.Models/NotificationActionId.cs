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
}
