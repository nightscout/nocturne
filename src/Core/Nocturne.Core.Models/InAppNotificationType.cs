using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>The type of an in-app notification.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<InAppNotificationType>))]
public enum InAppNotificationType
{
    /// <summary>An alert that fired.</summary>
    [EnumMember(Value = "alert.firing"), JsonStringEnumMemberName("alert.firing")]
    AlertFiring,

    /// <summary>
    /// The notice that a rule cannot be evaluated, or that none of its level-0 channels sends. It has no
    /// actions: there is no excursion to acknowledge.
    /// </summary>
    [EnumMember(Value = "alert.unevaluable"), JsonStringEnumMemberName("alert.unevaluable")]
    AlertUnevaluable,

    /// <summary>The notice that a rule's hold reached the engine's bound, without actions as <see cref="AlertUnevaluable"/>.</summary>
    [EnumMember(Value = "alert.held"), JsonStringEnumMemberName("alert.held")]
    AlertHeld,

    /// <summary>
    /// Tells an owner that a channel of an enabled rule does not send. It carries the channel's label,
    /// which can name a contact, and the member it reaches and the member who added it.
    /// </summary>
    [EnumMember(Value = "alerts.channelNotSending"), JsonStringEnumMemberName("alerts.channelNotSending")]
    AlertChannelNotSending,

    /// <summary>The notice that a team's staff wait for an owner's approval.</summary>
    [EnumMember(Value = "team.staff_waiting"), JsonStringEnumMemberName("team.staff_waiting")]
    TeamStaffWaiting,

    /// <summary>The notice that a team's staff newly reach the site.</summary>
    [EnumMember(Value = "team.staff_joined"), JsonStringEnumMemberName("team.staff_joined")]
    TeamStaffJoined,

    [EnumMember(Value = "team.renamed"), JsonStringEnumMemberName("team.renamed")]
    TeamRenamed,

    [EnumMember(Value = "system.update_available"), JsonStringEnumMemberName("system.update_available")]
    SystemUpdateAvailable,

    [EnumMember(Value = "system.release_installed"), JsonStringEnumMemberName("system.release_installed")]
    SystemReleaseInstalled,

    [EnumMember(Value = "system.instance_key_changed"), JsonStringEnumMemberName("system.instance_key_changed")]
    SystemInstanceKeyChanged,

    [EnumMember(Value = "system.instance_key_changed_platform"), JsonStringEnumMemberName("system.instance_key_changed_platform")]
    SystemInstanceKeyChangedPlatform,

    [EnumMember(Value = "system.key_ring_unencrypted"), JsonStringEnumMemberName("system.key_ring_unencrypted")]
    SystemKeyRingUnencrypted,

    [EnumMember(Value = "system.database_disk_low"), JsonStringEnumMemberName("system.database_disk_low")]
    SystemDatabaseDiskLow,

    /// <summary>The notice that Nocturne Relay, and every alert sent through it, stops soon. Sent to owners and platform admins.</summary>
    [EnumMember(Value = "system.relay_ending"), JsonStringEnumMemberName("system.relay_ending")]
    SystemRelayEnding,

    /// <summary>
    /// The message that Nocturne Relay stopped delivering alerts, or delivers them again. Sent to the
    /// members an alert falls back to in-app, else the owners.
    /// </summary>
    [EnumMember(Value = "system.relay_outage"), JsonStringEnumMemberName("system.relay_outage")]
    SystemRelayOutage,

    /// <summary>
    /// The notice that a fallback channel did not take a message of a relay outage, so an alert would not
    /// arrive there either. Sent to the owners; its metadata names the channel.
    /// </summary>
    [EnumMember(Value = "system.fallback_failed"), JsonStringEnumMemberName("system.fallback_failed")]
    SystemFallbackFailed,

    /// <summary>
    /// The notice that Nocturne Relay holds no link for a member's Discord account, so their Discord
    /// alerts fall back. Sent to that member; its metadata holds the code to type after <c>/connect</c>.
    /// </summary>
    [EnumMember(Value = "system.relay_discord_not_linked"), JsonStringEnumMemberName("system.relay_discord_not_linked")]
    SystemRelayDiscordNotLinked,

    [EnumMember(Value = "data.rejected_uploads"), JsonStringEnumMemberName("data.rejected_uploads")]
    DataRejectedUploads,

    [EnumMember(Value = "profile.raw_mmol_values"), JsonStringEnumMemberName("profile.raw_mmol_values")]
    ProfileRawMmolValues,

    /// <summary>A suggested match. Registered in <c>BuiltInNotificationTemplates</c>, which supplies its category, icon and source.</summary>
    [EnumMember(Value = "meal_matching.suggested_match"), JsonStringEnumMemberName("meal_matching.suggested_match")]
    MealMatchingSuggestedMatch,

    [EnumMember(Value = "glucose.compression_low_review"), JsonStringEnumMemberName("glucose.compression_low_review")]
    GlucoseCompressionLowReview,

    /// <summary>The operator's notices.</summary>
    [EnumMember(Value = "external.operator"), JsonStringEnumMemberName("external.operator")]
    ExternalOperator,

    /// <summary>An app's notices.</summary>
    [EnumMember(Value = "external.app"), JsonStringEnumMemberName("external.app")]
    ExternalApp,

    /// <summary>Tells a member who can decide it that a request was filed. The metadata names the requester and the subtitle is the requester's message.</summary>
    [EnumMember(Value = "membership.requested"), JsonStringEnumMemberName("membership.requested")]
    MembershipRequested,

    [EnumMember(Value = "membership.approved"), JsonStringEnumMemberName("membership.approved")]
    MembershipApproved,

    [EnumMember(Value = "membership.denied"), JsonStringEnumMemberName("membership.denied")]
    MembershipDenied,

    /// <summary>A share link that no longer resolves.</summary>
    [EnumMember(Value = "sharing.link_rotated"), JsonStringEnumMemberName("sharing.link_rotated")]
    SharingLinkRotated,

    [EnumMember(Value = "api-key-rotation"), JsonStringEnumMemberName("api-key-rotation")]
    ApiKeyRotation,

    /// <summary>An API key that still opens the site was stored in old records, where everyone who could read them could read it.</summary>
    [EnumMember(Value = "api-key-stored-in-records"), JsonStringEnumMemberName("api-key-stored-in-records")]
    ApiKeyStoredInRecords,

    /// <summary>Tells an owner that the site keeps refusing the key of an app: it is wrong, revoked or expired, or its member is paused.</summary>
    [EnumMember(Value = "api-key-refused"), JsonStringEnumMemberName("api-key-refused")]
    ApiKeyRefused,

    [EnumMember(Value = "alerts.deviceClockAhead"), JsonStringEnumMemberName("alerts.deviceClockAhead")]
    AlertsDeviceClockAhead,

    [EnumMember(Value = "connector.deviceClockDeviation"), JsonStringEnumMemberName("connector.deviceClockDeviation")]
    ConnectorDeviceClockDeviation,

    [EnumMember(Value = "connector.declaredZoneChanged"), JsonStringEnumMemberName("connector.declaredZoneChanged")]
    ConnectorDeclaredZoneChanged,

    /// <summary>Tells an owner that a connector gets no data until a person acts on its sign-in.</summary>
    [EnumMember(Value = "connector.sign_in_needed"), JsonStringEnumMemberName("connector.sign_in_needed")]
    ConnectorSignInNeeded,

    /// <summary>The notice that the source of a connector the site uses shuts down. Sent to owners.</summary>
    [EnumMember(Value = "connector.sourceEnding"), JsonStringEnumMemberName("connector.sourceEnding")]
    ConnectorSourceEnding,

    /// <summary>
    /// Tells an owner that a connector could not read a dose or the active basal program, so insulin on board or the
    /// basal rate is wrong.
    /// </summary>
    [EnumMember(Value = "connector.insulin_unread"), JsonStringEnumMemberName("connector.insulin_unread")]
    ConnectorInsulinUnread,

    /// <summary>The notice that a site gets finger sticks and no sensor readings, so glucose alerts do not work. Sent to owners.</summary>
    [EnumMember(Value = "connector.fingerSticksOnly"), JsonStringEnumMemberName("connector.fingerSticksOnly")]
    ConnectorFingerSticksOnly,
}

public static class InAppNotificationTypeExtensions
{
    public static string ToWireString(this InAppNotificationType type) => EnumWireNames<InAppNotificationType>.Of(type);
}
