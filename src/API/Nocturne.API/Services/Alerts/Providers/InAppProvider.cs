using System.Diagnostics;
using System.Globalization;
using Nocturne.API.Authorization;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Alerts.Providers;

/// <summary>
/// Delivery channel that surfaces an alert as an in-app notification (bell/toast).
/// Persists through <see cref="IInAppNotificationService"/> so the notification
/// outlives the SignalR push and remains in the user's notification list until they
/// acknowledge, dismiss, or the excursion auto-archives on resolve.
/// </summary>
/// <remarks>
/// The notification's <c>type</c> is the discriminator <see cref="InAppNotificationType.AlertFiring"/> and
/// <c>sourceId</c> is the excursion id. <c>CreateNotificationAsync</c> does NOT dedupe by
/// (type, sourceId), so each escalation step appends a fresh row — the user sees one
/// notification per step. The pair is consumed by <c>AlertActionHandler</c> (action
/// archival on ack/dismiss) and by <c>ExcursionResolutionHandler</c>
/// (<c>ArchiveBySourceAsync</c> on close, which clears the most-recently-active row per
/// recipient).
/// </remarks>
internal sealed class InAppProvider(
    IInAppNotificationService notificationService,
    ILogger<InAppProvider> logger,
    SubjectGlucoseUnits? glucoseUnits = null)
{
    /// <summary>Every notification type an excursion or a notice can create.</summary>
    public static readonly IReadOnlyList<InAppNotificationType> AllNotificationTypes =
    [
        InAppNotificationType.AlertFiring,
        InAppNotificationType.AlertUnevaluable,
        InAppNotificationType.AlertHeld,
    ];

    /// <summary>The type of the notifications the excursion, or notice, of <paramref name="rule"/> created.</summary>
    public static InAppNotificationType NotificationTypeFor(ExcursionRuleSnapshot rule) =>
        rule.IsUnevaluableNotice ? InAppNotificationType.AlertUnevaluable
        : rule.IsHeldNotice ? InAppNotificationType.AlertHeld
        : InAppNotificationType.AlertFiring;

    private static InAppNotificationType NotificationTypeFor(AlertPayloadKind kind) => kind switch
    {
        AlertPayloadKind.Unevaluable or AlertPayloadKind.PartlyUnevaluable or AlertPayloadKind.RepeatUnevaluable
            or AlertPayloadKind.NoLevelZeroChannel or AlertPayloadKind.ForecastOff or AlertPayloadKind.OpenState => InAppNotificationType.AlertUnevaluable,
        AlertPayloadKind.Held or AlertPayloadKind.HeldClosed => InAppNotificationType.AlertHeld,
        _ => InAppNotificationType.AlertFiring,
    };

    private static string? OpenStateSubtitle(AlertOpenState? state) => (state switch
    {
        { Category: StateSpanCategory.Exercise, RuleCannotAlert: true } => NotificationLabel.AlertOpenExerciseSilentSubtitle,
        { Category: StateSpanCategory.Exercise } => NotificationLabel.AlertOpenExerciseSubtitle,
        { Category: StateSpanCategory.PumpConnectivity, RuleCannotAlert: true } => NotificationLabel.AlertOpenPumpConnectionSilentSubtitle,
        { Category: StateSpanCategory.PumpConnectivity } => NotificationLabel.AlertOpenPumpConnectionSubtitle,
        _ => (NotificationLabel?)null,
    })?.ToWireString();

    private static string? NoticeSubtitle(AlertPayload payload) => payload.Kind switch
    {
        AlertPayloadKind.Unevaluable => NotificationLabel.AlertUnevaluableSubtitle.ToWireString(),
        AlertPayloadKind.PartlyUnevaluable => NotificationLabel.AlertPartlyUnevaluableSubtitle.ToWireString(),
        AlertPayloadKind.RepeatUnevaluable => NotificationLabel.AlertRepeatUnevaluableSubtitle.ToWireString(),
        AlertPayloadKind.NoLevelZeroChannel => NotificationLabel.AlertNoLevelZeroChannelSubtitle.ToWireString(),
        AlertPayloadKind.Held => NotificationLabel.AlertHeldSubtitle.ToWireString(),
        AlertPayloadKind.HeldClosed => NotificationLabel.AlertHeldClosedSubtitle.ToWireString(),
        AlertPayloadKind.OpenState => OpenStateSubtitle(payload.OpenState),
        AlertPayloadKind.ForecastOff => NotificationLabel.AlertForecastOffSubtitle.ToWireString(),
        _ => null,
    };

    /// <summary>The metadata key the web app reads to name the setting a <see cref="AlertPayloadKind.ForecastOff"/> notice is about.</summary>
    internal const string MissingSettingMetadata = "missingSetting";

    /// <summary>The metadata key the web app reads to say what met an alert's conditions (<see cref="AlertMetPoints.ToJson"/>).</summary>
    internal const string MetByMetadata = "metBy";

    private static readonly HashSet<string> GlucoseOnly = [Scope.GlucoseRead];

    /// <summary>What a notice carries beyond its subtitle: the missing setting of a forecast notice, by its wire name.</summary>
    private static Dictionary<string, object>? NoticeMetadata(AlertPayload payload) =>
        payload.MissingSetting is { } missing
            ? new Dictionary<string, object> { [MissingSettingMetadata] = EnumWireNames<MissingTherapySetting>.Of(missing) }
            : null;

    /// <summary>
    /// What an alert carries beyond its subtitle: what met its conditions, as far as a reader of glucose may
    /// see it. A notification is read and broadcast with no check of a scope, and its subtitle shows
    /// glucose already.
    /// </summary>
    private static Dictionary<string, object>? AlertMetadata(AlertPayload payload) =>
        AlertMetPoints.ToJson(AlertMetByReadScopeGuard.Redact(payload.MetBy, GlucoseOnly)) is { } metBy
            ? new Dictionary<string, object> { [MetByMetadata] = metBy }
            : null;

    private static readonly List<NotificationActionDto> AlertActions = new()
    {
        new NotificationActionDto { ActionId = NotificationActionId.Ack.ToWireString(), Label = NotificationLabel.Acknowledge.ToWireString() },
        new NotificationActionDto { ActionId = NotificationActionId.Dismiss.ToWireString(), Label = NotificationLabel.Dismiss.ToWireString() },
    };

    /// <summary>
    /// Creates the notification for the subject <paramref name="destination"/> names. False when it
    /// names no subject: nothing is created, so there is no one the alert reached.
    /// </summary>
    public async Task<bool> SendAsync(string destination, AlertPayload payload, CancellationToken ct)
    {
        if (!Guid.TryParse(destination, out var subjectId))
        {
            logger.LogWarning("InApp delivery for instance {InstanceId} names no subject", payload.InstanceId);
            return false;
        }

        var userId = subjectId.ToString();

        var notice = payload.Kind.IsNotice();
        var urgency = payload.Severity.ToUrgency();

        await notificationService.CreateNotificationAsync(
            userId: userId,
            type: NotificationTypeFor(payload.Kind),
            title: payload.RuleName,
            category: NotificationCategory.Alert,
            urgency: urgency,
            subtitle: notice ? NoticeSubtitle(payload) : await BuildSubtitleAsync(subjectId, payload, ct),
            sourceId: payload.ExcursionId.ToString(),
            actions: notice ? null : AlertActions,
            metadata: notice ? NoticeMetadata(payload) : AlertMetadata(payload),
            cancellationToken: ct);

        logger.LogDebug(
            "InApp notification created for instance {InstanceId} (user {UserId}, urgency {Urgency})",
            payload.InstanceId, userId, urgency);
        return true;
    }

    /// <summary>
    /// The reading in the units its reader uses, rendered here because the web app and the phone show a
    /// subtitle as it is stored.
    /// </summary>
    private async Task<string?> BuildSubtitleAsync(Guid subjectId, AlertPayload payload, CancellationToken ct)
    {
        if (payload.GlucoseValue is not { } mgdl) return null;
        var value = payload.OutsideSensorRange?.ToShownText() ?? await GlucoseTextAsync(subjectId, mgdl, ct);
        return TrendArrow(payload.TrendRate) is { } arrow ? $"{value} {arrow}" : value;
    }

    /// <summary>
    /// A value in mmol/L names its unit, and so does one in mg/dL whose reader's units could not be read:
    /// the alert is sent all the same, and the number must not be taken for the other unit.
    /// </summary>
    private async Task<string> GlucoseTextAsync(Guid subjectId, decimal mgdl, CancellationToken ct)
    {
        var inMgdl = mgdl.ToString("0", CultureInfo.InvariantCulture);
        try
        {
            return glucoseUnits is not null && await glucoseUnits.UsesMmolAsync(subjectId, ct)
                ? $"{GlucoseUnits.FromMgdl((double)mgdl, GlucoseUnit.Mmol).ToString("0.0", CultureInfo.InvariantCulture)} mmol/L"
                : inMgdl;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "The glucose units of {UserId} could not be read; the alert is sent in mg/dL", subjectId);
            return $"{inMgdl} mg/dL";
        }
    }

    private static string? TrendArrow(decimal? trendRate) => trendRate is { } rate
        ? DirectionExtensions.FromRate(rate) switch
        {
            Direction.DoubleUp => "↑↑",
            Direction.SingleUp => "↑",
            Direction.FortyFiveUp => "↗",
            Direction.Flat => "→",
            Direction.FortyFiveDown => "↘",
            Direction.SingleDown => "↓",
            Direction.DoubleDown => "↓↓",
            _ => throw new UnreachableException(),
        }
        : null;
}
