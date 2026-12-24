using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>
/// The names clients outside this repository hold as literals: the error codes, grant types and hints the
/// OAuth RFCs fix, and the hub events installed apps listen for. A renamed one breaks them without a sign.
/// </summary>
[Trait("Category", "Unit")]
public class ClientWireNamesTests
{
    private static readonly Dictionary<OAuthErrorCode, string> OAuthErrorCodes = new()
    {
        [OAuthErrorCode.InvalidRequest] = "invalid_request",
        [OAuthErrorCode.InvalidClient] = "invalid_client",
        [OAuthErrorCode.InvalidGrant] = "invalid_grant",
        [OAuthErrorCode.UnauthorizedClient] = "unauthorized_client",
        [OAuthErrorCode.UnsupportedGrantType] = "unsupported_grant_type",
        [OAuthErrorCode.UnsupportedResponseType] = "unsupported_response_type",
        [OAuthErrorCode.InvalidScope] = "invalid_scope",
        [OAuthErrorCode.AccessDenied] = "access_denied",
        [OAuthErrorCode.ServerError] = "server_error",
        [OAuthErrorCode.TemporarilyUnavailable] = "temporarily_unavailable",
        [OAuthErrorCode.AuthorizationPending] = "authorization_pending",
        [OAuthErrorCode.SlowDown] = "slow_down",
        [OAuthErrorCode.ExpiredToken] = "expired_token",
        [OAuthErrorCode.InvalidRedirectUri] = "invalid_redirect_uri",
        [OAuthErrorCode.InvalidClientMetadata] = "invalid_client_metadata",
        [OAuthErrorCode.NotFound] = "not_found",
    };

    private static readonly Dictionary<OAuthTokenGrantType, string> OAuthTokenGrantTypes = new()
    {
        [OAuthTokenGrantType.AuthorizationCode] = "authorization_code",
        [OAuthTokenGrantType.RefreshToken] = "refresh_token",
        [OAuthTokenGrantType.DeviceCode] = "urn:ietf:params:oauth:grant-type:device_code",
    };

    private static readonly Dictionary<OAuthTokenTypeHint, string> OAuthTokenTypeHints = new()
    {
        [OAuthTokenTypeHint.AccessToken] = "access_token",
        [OAuthTokenTypeHint.RefreshToken] = "refresh_token",
    };

    private static readonly Dictionary<HubEvent, string> HubEvents = new()
    {
        [HubEvent.DataUpdate] = "dataUpdate",
        [HubEvent.RetroUpdate] = "retroUpdate",
        [HubEvent.Create] = "create",
        [HubEvent.Update] = "update",
        [HubEvent.Delete] = "delete",
        [HubEvent.TrackerUpdate] = "trackerUpdate",
        [HubEvent.TrackerDefinitionUpdate] = "trackerDefinitionUpdate",
        [HubEvent.NotificationCreated] = "notificationCreated",
        [HubEvent.NotificationUpdated] = "notificationUpdated",
        [HubEvent.NotificationArchived] = "notificationArchived",
        [HubEvent.DeviceAction] = "device_action",
        [HubEvent.DeviceNotification] = "device_notification",
        [HubEvent.Notification] = "notification",
        [HubEvent.Announcement] = "announcement",
        [HubEvent.TreatmentAnnouncement] = "treatment_announcement",
        [HubEvent.Alarm] = "alarm",
        [HubEvent.UrgentAlarm] = "urgent_alarm",
        [HubEvent.ClearAlarm] = "clear_alarm",
        [HubEvent.OverlayClearAlarm] = "overlay_clear_alarm",
        [HubEvent.AckConfirm] = "ackConfirm",
        [HubEvent.AlarmAck] = "alarmAck",
        [HubEvent.EngineAlarm] = "engine_alarm",
        [HubEvent.EngineUrgentAlarm] = "engine_urgent_alarm",
        [HubEvent.EngineClearAlarm] = "engine_clear_alarm",
        [HubEvent.ConfigChanged] = "configChanged",
        [HubEvent.SyncProgress] = "syncProgress",
        [HubEvent.OverviewUpdate] = "overviewUpdate",
        [HubEvent.AlertDispatch] = "alert_dispatch",
        [HubEvent.AlertResolved] = "alert_resolved",
        [HubEvent.AlertAcknowledged] = "alert_acknowledged",
        [HubEvent.AlertSnoozed] = "alert_snoozed",
        [HubEvent.AlertSilenced] = "alert_silenced",
        [HubEvent.AlertReleased] = "alert_released",
        [HubEvent.AlertTestFire] = "alert_test_fire",
        [HubEvent.GlucoseReading] = "glucose_reading",
    };

    [Fact]
    public void Every_error_code_keeps_its_name() => KeepsItsNames(OAuthErrorCodes);

    [Fact]
    public void Every_grant_type_keeps_its_name() => KeepsItsNames(OAuthTokenGrantTypes);

    [Fact]
    public void Every_token_type_hint_keeps_its_name() => KeepsItsNames(OAuthTokenTypeHints);

    [Fact]
    public void Every_hub_event_keeps_its_name() => KeepsItsNames(HubEvents);

    private static void KeepsItsNames<T>(Dictionary<T, string> names)
        where T : struct, Enum
    {
        names.Keys.Should().BeEquivalentTo(Enum.GetValues<T>());
        foreach (var (value, name) in names)
        {
            EnumWireNames<T>.Of(value).Should().Be(name);
            EnumWireNames<T>.Parse(name).Should().Be(value);
            JsonSerializer.Serialize(value).Should().Be($"\"{name}\"");
        }
    }
}
