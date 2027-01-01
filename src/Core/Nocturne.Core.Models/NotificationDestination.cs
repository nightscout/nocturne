using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>
/// What an in-app notification action opens in the client instead of running on the server. A client
/// maps each value to its own page or dialog, and each is served to anyone who can see the notification.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<NotificationDestination>))]
public enum NotificationDestination
{
    /// <summary>The review of the suggested meal match.</summary>
    [EnumMember(Value = "meal_match_review"), JsonStringEnumMemberName("meal_match_review")]
    MealMatchReview,

    [EnumMember(Value = "release_notes"), JsonStringEnumMemberName("release_notes")]
    ReleaseNotes,

    [EnumMember(Value = "compression_lows"), JsonStringEnumMemberName("compression_lows")]
    CompressionLows,

    [EnumMember(Value = "rejected_uploads"), JsonStringEnumMemberName("rejected_uploads")]
    RejectedUploads,

    [EnumMember(Value = "therapy_profile"), JsonStringEnumMemberName("therapy_profile")]
    TherapyProfile,

    [EnumMember(Value = "connectors"), JsonStringEnumMemberName("connectors")]
    Connectors,

    /// <summary>The connector the metadata names under <see cref="NotificationDestinations.ConnectorIdKey"/>.</summary>
    [EnumMember(Value = "connector"), JsonStringEnumMemberName("connector")]
    Connector,

    [EnumMember(Value = "alerts"), JsonStringEnumMemberName("alerts")]
    Alerts,

    [EnumMember(Value = "platform_settings"), JsonStringEnumMemberName("platform_settings")]
    PlatformSettings,

    [EnumMember(Value = "api_keys"), JsonStringEnumMemberName("api_keys")]
    ApiKeys,

    /// <summary>The alert rule the metadata names under <see cref="NotificationDestinations.AlertRuleIdKey"/>.</summary>
    [EnumMember(Value = "alert_rule"), JsonStringEnumMemberName("alert_rule")]
    AlertRule,

    /// <summary>The team the metadata names under <see cref="NotificationDestinations.TeamIdKey"/>.</summary>
    [EnumMember(Value = "team"), JsonStringEnumMemberName("team")]
    Team,

    /// <summary>The link of a notice from outside Nocturne, which the metadata holds.</summary>
    [EnumMember(Value = "external_link"), JsonStringEnumMemberName("external_link")]
    ExternalLink,
}

/// <summary>
/// The one declaration of where each notification action goes. The server serves the answer on the action
/// (<see cref="NotificationActionDto.Destination"/>) and every client follows it.
/// </summary>
public static class NotificationDestinations
{
    public const string AlertRuleIdKey = "alertRuleId";

    public const string TeamIdKey = "teamId";

    public const string ConnectorIdKey = "connectorId";

    /// <summary>What <paramref name="action"/> opens on a notification of <paramref name="type"/>, or null when the server runs it.</summary>
    public static NotificationDestination? Of(string type, NotificationActionId? action) =>
        (EnumWireNames<InAppNotificationType>.Parse(type), action) switch
        {
            (_, NotificationActionId.ReleaseNotes) => NotificationDestination.ReleaseNotes,
            (InAppNotificationType.MealMatchingSuggestedMatch, NotificationActionId.Review) => NotificationDestination.MealMatchReview,
            (InAppNotificationType.GlucoseCompressionLowReview, NotificationActionId.Review) => NotificationDestination.CompressionLows,
            (InAppNotificationType.DataRejectedUploads, NotificationActionId.Review) => NotificationDestination.RejectedUploads,
            (InAppNotificationType.ConnectorSignInNeeded, NotificationActionId.OpenConnectors) => NotificationDestination.Connectors,
            (InAppNotificationType.ConnectorInsulinUnread, NotificationActionId.OpenConnectors) => NotificationDestination.Connectors,
            (InAppNotificationType.ProfileRawMmolValues, NotificationActionId.Review) => NotificationDestination.TherapyProfile,
            (InAppNotificationType.ApiKeyRotation or InAppNotificationType.ApiKeyStoredInRecords or InAppNotificationType.ApiKeyRefused, NotificationActionId.ManageKeys)
                => NotificationDestination.ApiKeys,
            (InAppNotificationType.ConnectorSourceEnding or InAppNotificationType.ConnectorFingerSticksOnly, NotificationActionId.OpenConnectors)
                => NotificationDestination.Connector,
            (InAppNotificationType.AlertChannelNotSending, NotificationActionId.OpenRule) => NotificationDestination.AlertRule,
            (InAppNotificationType.TeamStaffWaiting or InAppNotificationType.TeamStaffJoined, NotificationActionId.OpenTeam)
                => NotificationDestination.Team,
            (InAppNotificationType.ExternalOperator or InAppNotificationType.ExternalApp, NotificationActionId.Navigate)
                => NotificationDestination.ExternalLink,
            (InAppNotificationType.SystemInstanceKeyChanged or InAppNotificationType.SystemInstanceKeyChangedPlatform, var open) => open switch
            {
                NotificationActionId.OpenConnectors => NotificationDestination.Connectors,
                NotificationActionId.OpenAlerts => NotificationDestination.Alerts,
                NotificationActionId.OpenPlatformSettings => NotificationDestination.PlatformSettings,
                _ => null,
            },
            _ => null,
        };
}
