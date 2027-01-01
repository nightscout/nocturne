using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace Nocturne.Core.Models;

/// <summary>
/// A title, subtitle or action label of an in-app notification that the backend names and the web
/// app words. The backend has no copy layer, so it stores the wire value and the web app maps it
/// to text; a value that is not a member renders as it is. A label worded with values takes them from
/// the notification's metadata (<see cref="NotificationParameters"/>).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<NotificationLabel>))]
public enum NotificationLabel
{
    [EnumMember(Value = "compression_low_detected"), JsonStringEnumMemberName("compression_low_detected")]
    CompressionLowDetected,

    [EnumMember(Value = "compression_low_detected_subtitle"), JsonStringEnumMemberName("compression_low_detected_subtitle")]
    CompressionLowDetectedSubtitle,

    [EnumMember(Value = "review"), JsonStringEnumMemberName("review")]
    Review,

    [EnumMember(Value = "release_notes"), JsonStringEnumMemberName("release_notes")]
    ReleaseNotes,

    [EnumMember(Value = "update_available"), JsonStringEnumMemberName("update_available")]
    UpdateAvailable,

    [EnumMember(Value = "instance_key_changed"), JsonStringEnumMemberName("instance_key_changed")]
    InstanceKeyChanged,

    [EnumMember(Value = "instance_key_changed_platform"), JsonStringEnumMemberName("instance_key_changed_platform")]
    InstanceKeyChangedPlatform,

    [EnumMember(Value = "key_ring_unencrypted"), JsonStringEnumMemberName("key_ring_unencrypted")]
    KeyRingUnencrypted,

    [EnumMember(Value = "key_ring_unencrypted_subtitle"), JsonStringEnumMemberName("key_ring_unencrypted_subtitle")]
    KeyRingUnencryptedSubtitle,

    [EnumMember(Value = "database_disk_low"), JsonStringEnumMemberName("database_disk_low")]
    DatabaseDiskLow,

    [EnumMember(Value = "database_disk_low_subtitle"), JsonStringEnumMemberName("database_disk_low_subtitle")]
    DatabaseDiskLowSubtitle,

    [EnumMember(Value = "relay_ending"), JsonStringEnumMemberName("relay_ending")]
    RelayEnding,

    [EnumMember(Value = "relay_down"), JsonStringEnumMemberName("relay_down")]
    RelayDown,

    [EnumMember(Value = "relay_restored"), JsonStringEnumMemberName("relay_restored")]
    RelayRestored,

    [EnumMember(Value = "fallback_failed"), JsonStringEnumMemberName("fallback_failed")]
    FallbackFailed,

    [EnumMember(Value = "relay_discord_not_linked"), JsonStringEnumMemberName("relay_discord_not_linked")]
    RelayDiscordNotLinked,

    [EnumMember(Value = "open_connectors"), JsonStringEnumMemberName("open_connectors")]
    OpenConnectors,

    [EnumMember(Value = "open_connector"), JsonStringEnumMemberName("open_connector")]
    OpenConnector,

    [EnumMember(Value = "mylife_cloud_ending"), JsonStringEnumMemberName("mylife_cloud_ending")]
    MyLifeCloudEnding,

    [EnumMember(Value = "mylife_cloud_ending_subtitle"), JsonStringEnumMemberName("mylife_cloud_ending_subtitle")]
    MyLifeCloudEndingSubtitle,

    [EnumMember(Value = "finger_sticks_only"), JsonStringEnumMemberName("finger_sticks_only")]
    FingerSticksOnly,

    [EnumMember(Value = "finger_sticks_only_subtitle"), JsonStringEnumMemberName("finger_sticks_only_subtitle")]
    FingerSticksOnlySubtitle,

    [EnumMember(Value = "open_alerts"), JsonStringEnumMemberName("open_alerts")]
    OpenAlerts,

    [EnumMember(Value = "alert_unevaluable_subtitle"), JsonStringEnumMemberName("alert_unevaluable_subtitle")]
    AlertUnevaluableSubtitle,

    [EnumMember(Value = "alert_partly_unevaluable_subtitle"), JsonStringEnumMemberName("alert_partly_unevaluable_subtitle")]
    AlertPartlyUnevaluableSubtitle,

    [EnumMember(Value = "alert_repeat_unevaluable_subtitle"), JsonStringEnumMemberName("alert_repeat_unevaluable_subtitle")]
    AlertRepeatUnevaluableSubtitle,

    [EnumMember(Value = "alert_no_level_zero_channel_subtitle"), JsonStringEnumMemberName("alert_no_level_zero_channel_subtitle")]
    AlertNoLevelZeroChannelSubtitle,

    [EnumMember(Value = "alert_held_subtitle"), JsonStringEnumMemberName("alert_held_subtitle")]
    AlertHeldSubtitle,

    [EnumMember(Value = "alert_held_closed_subtitle"), JsonStringEnumMemberName("alert_held_closed_subtitle")]
    AlertHeldClosedSubtitle,

    /// <summary>
    /// The subtitle of the notice that a rule reads the forecast and there is none, which the web app
    /// words with the missing setting the notification's <c>missingSetting</c> metadata names.
    /// </summary>
    [EnumMember(Value = "alert_forecast_off_subtitle"), JsonStringEnumMemberName("alert_forecast_off_subtitle")]
    AlertForecastOffSubtitle,

    [EnumMember(Value = "alert_open_exercise_subtitle"), JsonStringEnumMemberName("alert_open_exercise_subtitle")]
    AlertOpenExerciseSubtitle,

    [EnumMember(Value = "alert_open_exercise_silent_subtitle"), JsonStringEnumMemberName("alert_open_exercise_silent_subtitle")]
    AlertOpenExerciseSilentSubtitle,

    [EnumMember(Value = "alert_open_pump_connection_subtitle"), JsonStringEnumMemberName("alert_open_pump_connection_subtitle")]
    AlertOpenPumpConnectionSubtitle,

    [EnumMember(Value = "alert_open_pump_connection_silent_subtitle"), JsonStringEnumMemberName("alert_open_pump_connection_silent_subtitle")]
    AlertOpenPumpConnectionSilentSubtitle,

    [EnumMember(Value = "alert_channel_stopped"), JsonStringEnumMemberName("alert_channel_stopped")]
    AlertChannelStopped,

    [EnumMember(Value = "alert_channel_stopped_subtitle"), JsonStringEnumMemberName("alert_channel_stopped_subtitle")]
    AlertChannelStoppedSubtitle,

    [EnumMember(Value = "alert_channel_no_recipient"), JsonStringEnumMemberName("alert_channel_no_recipient")]
    AlertChannelNoRecipient,

    [EnumMember(Value = "alert_channel_no_recipient_subtitle"), JsonStringEnumMemberName("alert_channel_no_recipient_subtitle")]
    AlertChannelNoRecipientSubtitle,

    [EnumMember(Value = "open_platform_settings"), JsonStringEnumMemberName("open_platform_settings")]
    OpenPlatformSettings,

    [EnumMember(Value = "release_installed"), JsonStringEnumMemberName("release_installed")]
    ReleaseInstalled,

    /// <summary>The title of the notice of a rename, which the web app words with the old and new team names.</summary>
    [EnumMember(Value = "team_renamed"), JsonStringEnumMemberName("team_renamed")]
    TeamRenamed,

    [EnumMember(Value = "team_staff_joined"), JsonStringEnumMemberName("team_staff_joined")]
    TeamStaffJoined,

    [EnumMember(Value = "team_staff_waiting"), JsonStringEnumMemberName("team_staff_waiting")]
    TeamStaffWaiting,

    [EnumMember(Value = "share_link_rotated"), JsonStringEnumMemberName("share_link_rotated")]
    ShareLinkRotated,

    [EnumMember(Value = "share_link_rotated_subtitle"), JsonStringEnumMemberName("share_link_rotated_subtitle")]
    ShareLinkRotatedSubtitle,

    /// <summary>Rows filed before the key was renamed to <see cref="ShareLinkRotated"/> still carry this value.</summary>
    [EnumMember(Value = "share_link_reset"), JsonStringEnumMemberName("share_link_reset")]
    ShareLinkReset,

    /// <summary>Rows filed before the key was renamed to <see cref="ShareLinkRotatedSubtitle"/> still carry this value.</summary>
    [EnumMember(Value = "share_link_reset_subtitle"), JsonStringEnumMemberName("share_link_reset_subtitle")]
    ShareLinkResetSubtitle,

    [EnumMember(Value = "device_clock_deviation"), JsonStringEnumMemberName("device_clock_deviation")]
    DeviceClockDeviation,

    [EnumMember(Value = "device_clock_deviation_subtitle"), JsonStringEnumMemberName("device_clock_deviation_subtitle")]
    DeviceClockDeviationSubtitle,

    [EnumMember(Value = "device_clock_ahead"), JsonStringEnumMemberName("device_clock_ahead")]
    DeviceClockAhead,

    [EnumMember(Value = "device_clock_ahead_subtitle"), JsonStringEnumMemberName("device_clock_ahead_subtitle")]
    DeviceClockAheadSubtitle,

    [EnumMember(Value = "declared_zone_changed"), JsonStringEnumMemberName("declared_zone_changed")]
    DeclaredZoneChanged,

    [EnumMember(Value = "declared_zone_changed_subtitle"), JsonStringEnumMemberName("declared_zone_changed_subtitle")]
    DeclaredZoneChangedSubtitle,

    [EnumMember(Value = "rejected_uploads"), JsonStringEnumMemberName("rejected_uploads")]
    RejectedUploads,

    [EnumMember(Value = "rejected_uploads_subtitle"), JsonStringEnumMemberName("rejected_uploads_subtitle")]
    RejectedUploadsSubtitle,

    [EnumMember(Value = "connector_sign_in_needed"), JsonStringEnumMemberName("connector_sign_in_needed")]
    ConnectorSignInNeeded,

    [EnumMember(Value = "connector_sign_in_needed_subtitle"), JsonStringEnumMemberName("connector_sign_in_needed_subtitle")]
    ConnectorSignInNeededSubtitle,

    [EnumMember(Value = "doses_unread"), JsonStringEnumMemberName("doses_unread")]
    DosesUnread,

    [EnumMember(Value = "doses_unread_subtitle"), JsonStringEnumMemberName("doses_unread_subtitle")]
    DosesUnreadSubtitle,

    [EnumMember(Value = "basal_program_unread"), JsonStringEnumMemberName("basal_program_unread")]
    BasalProgramUnread,

    [EnumMember(Value = "basal_program_unread_subtitle"), JsonStringEnumMemberName("basal_program_unread_subtitle")]
    BasalProgramUnreadSubtitle,

    [EnumMember(Value = "raw_mmol_profile_values"), JsonStringEnumMemberName("raw_mmol_profile_values")]
    RawMmolProfileValues,

    [EnumMember(Value = "raw_mmol_profile_values_subtitle"), JsonStringEnumMemberName("raw_mmol_profile_values_subtitle")]
    RawMmolProfileValuesSubtitle,

    [EnumMember(Value = "key_refused"), JsonStringEnumMemberName("key_refused")]
    KeyRefused,

    /// <summary>
    /// The subtitle of the notice of refused keys, which the web app words with
    /// <see cref="NotificationParameters.RefusedCount"/>, <see cref="NotificationParameters.RefusedKeys"/>,
    /// <see cref="NotificationParameters.RefusedPausedMember"/> and <see cref="NotificationParameters.RefusedOnlyPausedMembers"/>.
    /// </summary>
    [EnumMember(Value = "key_refused_subtitle"), JsonStringEnumMemberName("key_refused_subtitle")]
    KeyRefusedSubtitle,

    [EnumMember(Value = "dismiss"), JsonStringEnumMemberName("dismiss")]
    Dismiss,

    /// <summary>The label served on an <c>ack</c> action that acknowledges the alert for everyone.</summary>
    [EnumMember(Value = "acknowledge"), JsonStringEnumMemberName("acknowledge")]
    Acknowledge,

    /// <summary>The label served on an <c>ack</c> action that mutes the alert for the caller only.</summary>
    [EnumMember(Value = "mute_for_me"), JsonStringEnumMemberName("mute_for_me")]
    MuteForMe,

    [EnumMember(Value = "accept"), JsonStringEnumMemberName("accept")]
    Accept,

    [EnumMember(Value = "manage_keys"), JsonStringEnumMemberName("manage_keys")]
    ManageKeys,

    [EnumMember(Value = "api_key_in_records"), JsonStringEnumMemberName("api_key_in_records")]
    ApiKeyInRecords,

    /// <summary>For an owner who can replace the key, which the web app words with its name.</summary>
    [EnumMember(Value = "api_key_in_records_subtitle"), JsonStringEnumMemberName("api_key_in_records_subtitle")]
    ApiKeyInRecordsSubtitle,

    /// <summary>For the key of another member, who alone can replace it. It does not name them: see <see cref="NotificationSubjectNaming"/>.</summary>
    [EnumMember(Value = "api_key_in_records_member_subtitle"), JsonStringEnumMemberName("api_key_in_records_member_subtitle")]
    ApiKeyInRecordsMemberSubtitle,

    /// <summary>
    /// <see cref="ApiKeyInRecordsSubtitle"/> for a key with full access. Only such a key can make API tokens and
    /// read those of the site, which outlive it, whether an app sends the key as an API secret or as a token.
    /// </summary>
    [EnumMember(Value = "api_key_in_records_full_access_subtitle"), JsonStringEnumMemberName("api_key_in_records_full_access_subtitle")]
    ApiKeyInRecordsFullAccessSubtitle,

    /// <summary><see cref="ApiKeyInRecordsMemberSubtitle"/> for a key with full access.</summary>
    [EnumMember(Value = "api_key_in_records_member_full_access_subtitle"), JsonStringEnumMemberName("api_key_in_records_member_full_access_subtitle")]
    ApiKeyInRecordsMemberFullAccessSubtitle,

    [EnumMember(Value = "rotate_api_key"), JsonStringEnumMemberName("rotate_api_key")]
    RotateApiKey,

    [EnumMember(Value = "rotate_api_key_subtitle"), JsonStringEnumMemberName("rotate_api_key_subtitle")]
    RotateApiKeySubtitle,

    [EnumMember(Value = "membership_approved"), JsonStringEnumMemberName("membership_approved")]
    MembershipApproved,

    [EnumMember(Value = "membership_denied"), JsonStringEnumMemberName("membership_denied")]
    MembershipDenied,

    [EnumMember(Value = "membership_requested"), JsonStringEnumMemberName("membership_requested")]
    MembershipRequested,

    [EnumMember(Value = "meal_match_suggested"), JsonStringEnumMemberName("meal_match_suggested")]
    MealMatchSuggested,

    [EnumMember(Value = "meal_match_suggested_subtitle"), JsonStringEnumMemberName("meal_match_suggested_subtitle")]
    MealMatchSuggestedSubtitle,

    [EnumMember(Value = "alert_resolved_after_subtitle"), JsonStringEnumMemberName("alert_resolved_after_subtitle")]
    AlertResolvedAfterSubtitle,

    [EnumMember(Value = "edit_alert"), JsonStringEnumMemberName("edit_alert")]
    EditAlert,

    [EnumMember(Value = "open_team"), JsonStringEnumMemberName("open_team")]
    OpenTeam,
}

public static class NotificationLabelExtensions
{
    /// <summary>The string stored in a notification's title, subtitle or action label.</summary>
    public static string ToWireString(this NotificationLabel label) => EnumWireNames<NotificationLabel>.Of(label);
}
