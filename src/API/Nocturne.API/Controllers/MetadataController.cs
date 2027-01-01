using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Models.OAuth;
using Nocturne.API.Services.Platform.InstanceKey;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Wrapped;

namespace Nocturne.API.Controllers;

/// <summary>
/// Metadata controller that exposes type definitions for NSwag and the frontend client generation pipeline.
/// </summary>
/// <remarks>
/// Most of these endpoints exist only to pull types into the generated client that no other endpoint
/// reaches, and answer with a constant, usually an enum's values. Widget definitions serve real data:
/// the widget catalogue.
///
/// The class hides itself from the interactive API explorer with
/// <see cref="ApiExplorerSettingsAttribute"/>, so an endpoint whose types must reach the generated
/// client has to override that with <c>IgnoreApi = false</c> to reach the OpenAPI document at all.
/// All endpoints are permitted during initial setup (<see cref="AllowDuringSetupAttribute"/>).
/// </remarks>
[ApiController]
[ApiExplorerSettings(IgnoreApi = true)]
[Route("api/[controller]")]
[Tags("Metadata")]
[AllowDuringSetup]
[AllowAnonymous]
public class MetadataController : ControllerBase
{
    /// <summary>
    /// Get widget definitions metadata
    /// This endpoint provides all available dashboard widget definitions for frontend configuration
    /// </summary>
    /// <returns>Widget definitions metadata</returns>
    [HttpGet("widget-definitions")]
    [RemoteQuery]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(WidgetDefinitionsMetadata), 200)]
    public ActionResult<WidgetDefinitionsMetadata> GetWidgetDefinitions()
    {
        return Ok(
            new WidgetDefinitionsMetadata
            {
                Definitions = [.. WidgetCatalog.All],
                Description = "Available dashboard widget definitions for configuration",
            }
        );
    }

    /// <summary>
    /// The values a chart or clock element setting may take, which the clock editor, the dashboard and
    /// the appearance settings offer and the checks of a saved preference or clock face accept.
    /// </summary>
    [HttpGet("chart-options")]
    [RemoteQuery]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(ChartOptionsDto), 200)]
    public ActionResult<ChartOptionsDto> GetChartOptions() => Ok(new ChartOptionsDto());

    /// <summary>
    /// Exists solely so NSwag generates the TypeScript enums of the chart's prediction display,
    /// color and area modes, which the web reads instead of a served list.
    /// </summary>
    [HttpGet("chart-modes")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(ChartModesMetadata), 200)]
    public ActionResult<ChartModesMetadata> GetChartModes() => Ok(new ChartModesMetadata());

    /// <summary>
    /// The energy unit of every region format, for a person who follows their region. Also carries the
    /// constrained display preferences (units, formats, themes, palettes and regions), so NSwag generates
    /// the TypeScript enums that the web reads instead of a list of its own.
    /// </summary>
    [HttpGet("display-preference-options")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(DisplayPreferenceOptionsMetadata), 200)]
    public ActionResult<DisplayPreferenceOptionsMetadata> GetDisplayPreferenceOptions() =>
        Ok(new DisplayPreferenceOptionsMetadata());

    /// <summary>Exists solely for NSwag: see <see cref="AlarmVibrationPatternsMetadata"/>.</summary>
    [HttpGet("alarm-vibration-patterns")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(AlarmVibrationPatternsMetadata), 200)]
    public ActionResult<AlarmVibrationPatternsMetadata> GetAlarmVibrationPatterns() =>
        Ok(new AlarmVibrationPatternsMetadata());

    /// <summary>
    /// Get the alert condition tree shape. Exists solely so NSwag generates TypeScript
    /// interfaces for <see cref="ConditionNode"/> and every condition payload record
    /// — they're stored as opaque JSON on the rule entity and not otherwise reachable
    /// through a controller signature.
    /// </summary>
    [HttpGet("alert-condition-types")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(AlertConditionTypesMetadata), 200)]
    public ActionResult<AlertConditionTypesMetadata> GetAlertConditionTypes()
    {
        return Ok(new AlertConditionTypesMetadata
        {
            Sample = new ConditionNode("threshold"),
            TempBasalMetrics = Enum.GetValues<TempBasalMetric>(),
            TransmitterBatteryMetrics = Enum.GetValues<TransmitterBatteryMetric>(),
            ValidationIssue = new RustValidationIssue("condition", "composite", "list_empty", "conditions"),
            Description = "Polymorphic ConditionNode shape used by alert rules.",
        });
    }

    /// <summary>
    /// Get authentication error codes metadata
    /// This endpoint ensures NSwag generates TypeScript types for AuthErrorCode
    /// </summary>
    /// <returns>Auth error codes metadata</returns>
    [HttpGet("auth-error-codes")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(AuthErrorCodesMetadata), 200)]
    public ActionResult<AuthErrorCodesMetadata> GetAuthErrorCodes()
    {
        return Ok(
            new AuthErrorCodesMetadata
            {
                AvailableCodes = Enum.GetValues<AuthErrorCode>(),
                Description = "Authentication error codes returned by the auth flow",
            }
        );
    }

    /// <summary>
    /// Exists solely so NSwag generates the enums an OAuth client compares with: the token endpoint's
    /// error codes, its grant types and the token type hints.
    /// </summary>
    [HttpGet("oauth-vocabulary")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(OAuthVocabularyMetadata), 200)]
    public ActionResult<OAuthVocabularyMetadata> GetOAuthVocabulary() => Ok(new OAuthVocabularyMetadata());

    /// <summary>Exists solely so NSwag generates <see cref="HubEvent"/>, which every SignalR client listens by.</summary>
    [HttpGet("hub-events")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(HubEventsMetadata), 200)]
    public ActionResult<HubEventsMetadata> GetHubEvents() => Ok(new HubEventsMetadata());

    /// <summary>
    /// Exists solely so NSwag generates the TypeScript enums of the <c>reason</c> parameter, which the
    /// login and setup pages compare it to.
    /// </summary>
    [HttpGet("sign-in-refusals")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(SignInRefusalsMetadata), 200)]
    public ActionResult<SignInRefusalsMetadata> GetSignInRefusals() => Ok(new SignInRefusalsMetadata());

    /// <summary>
    /// Get tracker realtime actions metadata
    /// This endpoint ensures NSwag generates TypeScript types for TrackerRealtimeAction, the
    /// <c>action</c> of every <c>trackerUpdate</c> event, which the web app validates against
    /// </summary>
    /// <returns>Tracker realtime actions metadata</returns>
    [HttpGet("tracker-realtime-actions")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(TrackerRealtimeActionsMetadata), 200)]
    public ActionResult<TrackerRealtimeActionsMetadata> GetTrackerRealtimeActions()
    {
        return Ok(
            new TrackerRealtimeActionsMetadata
            {
                AvailableActions = Enum.GetValues<TrackerRealtimeAction>(),
                Description = "Actions a trackerUpdate realtime event can carry",
            }
        );
    }

    /// <summary>
    /// The ceilings the V4 API puts on a read, so a client can keep its requests inside them.
    /// </summary>
    /// <returns>The V4 read limits</returns>
    [HttpGet("v4-api-limits")]
    [RemoteQuery]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(V4ApiLimitsMetadata), 200)]
    public ActionResult<V4ApiLimitsMetadata> GetV4ApiLimits()
    {
        return Ok(new V4ApiLimitsMetadata { MaxDateSpanDays = V4ApiLimits.MaxDateSpanDays });
    }

    /// <summary>
    /// Exposes the phases a connector sync reports in the <c>phase</c> of every <c>syncProgress</c>
    /// event, which the web app validates against
    /// </summary>
    /// <returns>Sync phase metadata</returns>
    [HttpGet("sync-phases")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(SyncPhasesMetadata), 200)]
    public ActionResult<SyncPhasesMetadata> GetSyncPhases()
    {
        return Ok(
            new SyncPhasesMetadata
            {
                AvailablePhases = Enum.GetValues<SyncPhase>(),
                Description = "Phases a syncProgress realtime event can carry",
            }
        );
    }

    /// <summary>
    /// Get the Home Assistant hub's message shapes. Exists so the OpenAPI document, and every SDK
    /// generated from it, carries the payload of each message <c>/hubs/home-assistant</c> sends.
    /// </summary>
    [HttpGet("home-assistant-hub-messages")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(HomeAssistantHubMessagesMetadata), 200)]
    public ActionResult<HomeAssistantHubMessagesMetadata> GetHomeAssistantHubMessages()
    {
        return Ok(
            new HomeAssistantHubMessagesMetadata
            {
                AcknowledgeOutcomes = Enum.GetValues<AlertAcknowledgementOutcome>(),
                Description = "Payloads of the messages the Home Assistant hub sends, keyed by message name",
            }
        );
    }

    /// <summary>
    /// Get the bodies the API posts to the web app's chat routes. Exists so the generated client
    /// carries <see cref="ChatAlertDispatch"/> and <see cref="ChatRelayNoticeDispatch"/>, which the chat bot parses.
    /// </summary>
    [HttpGet("chat-alert-dispatch")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(ChatAlertDispatchMetadata), 200)]
    public ActionResult<ChatAlertDispatchMetadata> GetChatAlertDispatch() => Ok(new ChatAlertDispatchMetadata());

    /// <summary>
    /// Get TOTP setup failure codes metadata
    /// This endpoint ensures NSwag generates TypeScript types for TotpSetupFailure, which the
    /// verify-setup endpoint returns as the <c>detail</c> of its 400 and the web app turns into copy
    /// </summary>
    /// <returns>TOTP setup failure codes metadata</returns>
    [HttpGet("totp-setup-failures")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(TotpSetupFailuresMetadata), 200)]
    public ActionResult<TotpSetupFailuresMetadata> GetTotpSetupFailures()
    {
        return Ok(
            new TotpSetupFailuresMetadata
            {
                AvailableFailures = Enum.GetValues<TotpSetupFailure>(),
                Description = "Reasons a TOTP setup attempt can be refused",
            }
        );
    }

    /// <summary>
    /// Get the shapes the instance key change notice carries in its metadata. Exists so the
    /// generated client has <see cref="UndecryptableAlertChannel"/>, which the notice lists.
    /// </summary>
    [HttpGet("instance-key-notice")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(InstanceKeyNoticeMetadata), 200)]
    public ActionResult<InstanceKeyNoticeMetadata> GetInstanceKeyNotice()
    {
        return Ok(
            new InstanceKeyNoticeMetadata
            {
                Description = "Shapes in the metadata of the instance key change notice",
            }
        );
    }

    /// <summary>
    /// Get permission atoms metadata
    /// This endpoint ensures NSwag generates a TypeScript enum for PermissionAtom, which the
    /// permission selector is checked against
    /// </summary>
    /// <returns>Permission atoms metadata</returns>
    [HttpGet("permission-atoms")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(PermissionAtomsMetadata), 200)]
    public ActionResult<PermissionAtomsMetadata> GetPermissionAtoms()
    {
        return Ok(
            new PermissionAtomsMetadata
            {
                AvailableAtoms = Enum.GetValues<PermissionAtom>(),
                Description = "Atoms a tenant role, invite or member permission may confer",
            }
        );
    }

    /// <summary>
    /// Get the notification label keys, in-app notification types and built-in action ids
    /// This endpoint ensures NSwag generates TypeScript enums for NotificationLabel,
    /// InAppNotificationType, NotificationActionId and RefusedKeyKind, which the web app's label map and
    /// notification components are checked against
    /// </summary>
    /// <returns>Notification labels metadata</returns>
    [HttpGet("notification-labels")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(NotificationLabelsMetadata), 200)]
    public ActionResult<NotificationLabelsMetadata> GetNotificationLabels()
    {
        return Ok(
            new NotificationLabelsMetadata
            {
                AvailableLabels = Enum.GetValues<NotificationLabel>(),
                Types = Enum.GetValues<InAppNotificationType>(),
                ActionIds = Enum.GetValues<NotificationActionId>(),
                RefusedKeyKinds = Enum.GetValues<RefusedKeyKind>(),
                Description = "Keys the backend files as a notification's title, subtitle or action label, the type of every in-app notification, and the id of every built-in action",
            }
        );
    }

    /// <summary>
    /// The problem codes the public year-in-review link endpoints answer with, so the web app translates them from
    /// the generated <see cref="WrappedLinkProblem"/> rather than a copy.
    /// </summary>
    [HttpGet("wrapped-link-problems")]
    [ApiExplorerSettings(IgnoreApi = false)]
    [ProducesResponseType(typeof(WrappedLinkProblemsMetadata), 200)]
    public ActionResult<WrappedLinkProblemsMetadata> GetWrappedLinkProblems() =>
        Ok(new WrappedLinkProblemsMetadata { AvailableProblems = Enum.GetValues<WrappedLinkProblem>() });
}

/// <summary>The problem codes of the public year-in-review link endpoints.</summary>
public class WrappedLinkProblemsMetadata
{
    public WrappedLinkProblem[] AvailableProblems { get; set; } = [];
}

/// <summary>
/// Metadata about available widget definitions
/// </summary>
public class WidgetDefinitionsMetadata
{
    /// <summary>
    /// Array of all widget definitions with full metadata
    /// </summary>
    public WidgetDefinition[] Definitions { get; set; } = [];

    /// <summary>
    /// Description of the widget definitions
    /// </summary>
    public string Description { get; set; } = string.Empty;
}

/// <summary>
/// Forces NSwag to emit TypeScript interfaces for <see cref="ConditionNode"/> and
/// every condition payload record — they're stored as opaque JSON on the rule entity
/// and otherwise never appear in a controller signature.
/// </summary>
public class AlertConditionTypesMetadata
{
    /// <summary>A sample <see cref="ConditionNode"/>; pulls every sub-record into the OpenAPI schema.</summary>
    public ConditionNode? Sample { get; set; }

    /// <summary>All <see cref="TempBasalMetric"/> values.</summary>
    public TempBasalMetric[] TempBasalMetrics { get; set; } = [];

    /// <summary>All <see cref="TransmitterBatteryMetric"/> values.</summary>
    public TransmitterBatteryMetric[] TransmitterBatteryMetrics { get; set; } = [];

    /// <summary>A sample <see cref="RustValidationIssue"/>; pulls the type into the generated client.</summary>
    public RustValidationIssue? ValidationIssue { get; set; }

    public string Description { get; set; } = string.Empty;
}

/// <summary>
/// Metadata about authentication error codes for NSwag generation
/// </summary>
public class AuthErrorCodesMetadata
{
    /// <summary>
    /// Array of all available authentication error codes
    /// </summary>
    public AuthErrorCode[] AvailableCodes { get; set; } = [];

    /// <summary>
    /// Description of the auth error codes
    /// </summary>
    public string Description { get; set; } = string.Empty;
}

/// <summary>The names an OAuth client sends to the token endpoint and reads from its errors.</summary>
public class OAuthVocabularyMetadata
{
    public OAuthErrorCode[] ErrorCodes { get; set; } = Enum.GetValues<OAuthErrorCode>();

    public OAuthTokenGrantType[] GrantTypes { get; set; } = Enum.GetValues<OAuthTokenGrantType>();

    public OAuthTokenTypeHint[] TokenTypeHints { get; set; } = Enum.GetValues<OAuthTokenTypeHint>();
}

/// <summary>The client method names the SignalR hubs send.</summary>
public class HubEventsMetadata
{
    public HubEvent[] Events { get; set; } = Enum.GetValues<HubEvent>();
}

/// <summary>The names the <c>reason</c> parameter of a refused sign-in's redirect can hold.</summary>
public class SignInRefusalsMetadata
{
    public SignInRefusal[] Refusals { get; set; } = Enum.GetValues<SignInRefusal>();

    /// <summary>The names only setup's page is sent, beside <see cref="Refusals"/>.</summary>
    public SetupSignInFailure[] SetupFailures { get; set; } = Enum.GetValues<SetupSignInFailure>();
}

/// <summary>
/// The messages <see cref="Hubs.HomeAssistantHub"/> sends, one property per message, named for it.
/// Each property is null in the response; it exists for its type.
/// </summary>
public class HomeAssistantHubMessagesMetadata
{
    /// <summary>
    /// <c>glucose_reading</c>, to an instance whose credential may read glucose: a live sensor glucose
    /// write on the canonical stream.
    /// </summary>
    public GlucoseReadingEvent? GlucoseReading { get; set; }

    /// <summary>
    /// <c>alert_dispatch</c>, to the instance an alert is addressed to: an alert fired, or a delivery
    /// that failed while the instance was offline, replayed on <c>Subscribe</c>.
    /// </summary>
    public AlertPayload? AlertDispatch { get; set; }

    /// <summary><c>alert_resolved</c>, to every instance of the tenant: an excursion closed.</summary>
    public AlertResolvedEvent? AlertResolved { get; set; }

    /// <summary>
    /// <c>alert_acknowledged</c>, to every instance of the tenant: excursions were acknowledged for everyone.
    /// </summary>
    public AlertAcknowledgedEvent? AlertAcknowledged { get; set; }

    /// <summary>All values the hub's <c>Acknowledge</c> method can return.</summary>
    public AlertAcknowledgementOutcome[] AcknowledgeOutcomes { get; set; } = [];

    /// <summary>
    /// Description of the messages
    /// </summary>
    public string Description { get; set; } = string.Empty;
}

/// <summary>The bodies of an alert and a relay notice to the chat bot. Both are null in the response; they exist for their types.</summary>
public class ChatAlertDispatchMetadata
{
    public ChatAlertDispatch? Dispatch { get; set; }

    public ChatRelayNoticeDispatch? RelayNotice { get; set; }
}

/// <summary>
/// Metadata about TOTP setup failure codes for NSwag generation
/// </summary>
public class TotpSetupFailuresMetadata
{
    /// <summary>
    /// Array of all reasons a TOTP setup attempt can be refused
    /// </summary>
    public TotpSetupFailure[] AvailableFailures { get; set; } = [];

    /// <summary>
    /// Description of the TOTP setup failure codes
    /// </summary>
    public string Description { get; set; } = string.Empty;
}

/// <summary>
/// Metadata about permission atoms for NSwag generation
/// </summary>
public class PermissionAtomsMetadata
{
    /// <summary>
    /// Array of all atoms a tenant role, invite or member permission may confer
    /// </summary>
    public PermissionAtom[] AvailableAtoms { get; set; } = [];

    /// <summary>
    /// Description of the permission atoms
    /// </summary>
    public string Description { get; set; } = string.Empty;
}

/// <summary>
/// Metadata about notification labels for NSwag generation
/// </summary>
public class NotificationLabelsMetadata
{
    /// <summary>
    /// Array of every key the backend files as a notification's title, subtitle or action label
    /// </summary>
    public NotificationLabel[] AvailableLabels { get; set; } = [];

    /// <summary>
    /// Every kind of key a notice of refused keys can name
    /// </summary>
    public RefusedKeyKind[] RefusedKeyKinds { get; set; } = [];

    /// <summary>
    /// Every in-app notification type
    /// </summary>
    public InAppNotificationType[] Types { get; set; } = [];

    /// <summary>
    /// Every built-in notification action id
    /// </summary>
    public NotificationActionId[] ActionIds { get; set; } = [];

    /// <summary>
    /// Description of the notification labels
    /// </summary>
    public string Description { get; set; } = string.Empty;
}

/// <summary>
/// Metadata about tracker realtime actions for NSwag generation
/// </summary>
public class TrackerRealtimeActionsMetadata
{
    /// <summary>
    /// Array of all actions a tracker update event can carry
    /// </summary>
    public TrackerRealtimeAction[] AvailableActions { get; set; } = [];

    /// <summary>
    /// Description of the tracker realtime actions
    /// </summary>
    public string Description { get; set; } = string.Empty;
}

/// <summary>
/// The ceilings the V4 API puts on a read
/// </summary>
public class V4ApiLimitsMetadata
{
    /// <inheritdoc cref="V4ApiLimits.MaxDateSpanDays"/>
    public int MaxDateSpanDays { get; set; }
}

/// <summary>
/// Metadata about connector sync phases for NSwag generation
/// </summary>
public class SyncPhasesMetadata
{
    /// <summary>
    /// Array of all phases a sync progress event can carry
    /// </summary>
    public SyncPhase[] AvailablePhases { get; set; } = [];

    /// <summary>
    /// Description of the sync phases
    /// </summary>
    public string Description { get; set; } = string.Empty;
}

/// <summary>
/// The metadata shapes of the <c>system.instance_key_changed</c> notice.
/// </summary>
public class InstanceKeyNoticeMetadata
{
    /// <summary>One entry of the notice's <c>AlertChannels</c> list.</summary>
    public UndecryptableAlertChannel? AlertChannel { get; set; }

    public string Description { get; set; } = string.Empty;
}
