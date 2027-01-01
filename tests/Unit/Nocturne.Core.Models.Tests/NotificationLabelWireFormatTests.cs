using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class NotificationLabelWireFormatTests
{
    private static readonly string[] FiledKeys =
    [
        "compression_low_detected", "compression_low_detected_subtitle", "review", "release_notes",
        "update_available", "instance_key_changed", "instance_key_changed_platform", "key_ring_unencrypted",
        "key_ring_unencrypted_subtitle", "database_disk_low", "database_disk_low_subtitle", "open_connectors", "open_connector",
        "mylife_cloud_ending", "mylife_cloud_ending_subtitle", "finger_sticks_only", "finger_sticks_only_subtitle",
        "open_alerts", "alert_unevaluable_subtitle", "alert_partly_unevaluable_subtitle",
        "alert_repeat_unevaluable_subtitle", "alert_no_level_zero_channel_subtitle",
        "alert_held_subtitle", "alert_held_closed_subtitle", "alert_forecast_off_subtitle", "alert_open_exercise_subtitle", "alert_open_exercise_silent_subtitle",
        "alert_open_pump_connection_subtitle", "alert_open_pump_connection_silent_subtitle", "alert_channel_stopped",
        "alert_channel_stopped_subtitle", "alert_channel_no_recipient", "alert_channel_no_recipient_subtitle",
        "open_platform_settings", "release_installed", "relay_ending", "relay_down", "relay_restored", "fallback_failed", "relay_discord_not_linked", "team_renamed", "team_staff_joined",
        "team_staff_waiting", "share_link_rotated", "share_link_rotated_subtitle", "share_link_reset",
        "share_link_reset_subtitle", "device_clock_deviation", "device_clock_deviation_subtitle",
        "device_clock_ahead", "device_clock_ahead_subtitle", "declared_zone_changed",
        "declared_zone_changed_subtitle", "rejected_uploads", "rejected_uploads_subtitle",
        "connector_sign_in_needed", "connector_sign_in_needed_subtitle",
        "doses_unread", "doses_unread_subtitle", "basal_program_unread", "basal_program_unread_subtitle",
        "raw_mmol_profile_values", "raw_mmol_profile_values_subtitle", "key_refused", "key_refused_subtitle",
        "api_key_in_records", "api_key_in_records_subtitle",
        "api_key_in_records_member_subtitle", "api_key_in_records_full_access_subtitle",
        "api_key_in_records_member_full_access_subtitle", "dismiss", "acknowledge",
        "mute_for_me", "accept", "manage_keys", "rotate_api_key", "rotate_api_key_subtitle", "membership_approved", "membership_denied",
        "membership_requested", "meal_match_suggested", "meal_match_suggested_subtitle",
        "alert_resolved_after_subtitle", "edit_alert", "open_team",
    ];

    private static readonly string[] FiledTypes =
    [
        "alert.firing", "alert.unevaluable", "alert.held", "alerts.channelNotSending", "team.staff_waiting",
        "team.staff_joined", "team.renamed", "system.update_available", "system.release_installed", "system.relay_ending", "system.relay_outage", "system.fallback_failed", "system.relay_discord_not_linked",
        "system.instance_key_changed", "system.instance_key_changed_platform", "system.key_ring_unencrypted", "system.database_disk_low",
        "data.rejected_uploads",
        "profile.raw_mmol_values", "meal_matching.suggested_match", "glucose.compression_low_review",
        "external.operator", "external.app", "membership.requested",
        "membership.approved", "membership.denied", "sharing.link_rotated", "api-key-rotation", "api-key-stored-in-records", "api-key-refused",
        "alerts.deviceClockAhead", "connector.deviceClockDeviation", "connector.declaredZoneChanged", "connector.sourceEnding",
        "connector.insulin_unread", "connector.fingerSticksOnly", "connector.sign_in_needed",
    ];

    [Fact]
    public void The_labels_are_exactly_the_keys_old_rows_carry()
    {
        Enum.GetValues<NotificationLabel>().Select(l => l.ToWireString())
            .Should().BeEquivalentTo(FiledKeys);
    }

    [Fact]
    public void A_label_reads_the_same_on_the_wire_as_in_a_stored_row()
    {
        foreach (var label in Enum.GetValues<NotificationLabel>())
            JsonSerializer.Serialize(label).Should().Be($"\"{label.ToWireString()}\"");
    }

    [Fact]
    public void The_types_are_the_strings_old_rows_carry()
    {
        Enum.GetValues<InAppNotificationType>().Select(t => t.ToWireString())
            .Should().BeEquivalentTo(FiledTypes);

        foreach (var type in Enum.GetValues<InAppNotificationType>())
            JsonSerializer.Serialize(type).Should().Be($"\"{type.ToWireString()}\"");
    }

    [Fact]
    public void No_two_types_share_a_wire_string()
    {
        Enum.GetValues<InAppNotificationType>().Select(t => t.ToWireString())
            .Should().OnlyHaveUniqueItems();
    }
}
