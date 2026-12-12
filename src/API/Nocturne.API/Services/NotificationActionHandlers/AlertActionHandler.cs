using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.NotificationActionHandlers;

/// <summary>
/// Handles user actions on <c>alert.firing</c> in-app notifications produced by
/// <see cref="InAppProvider"/>. <c>ack</c> calls
/// <see cref="IAlertAcknowledgementService.AcknowledgeExcursionAsync"/> for the underlying
/// excursion (sourceId) with the request's own authority, so it acknowledges for everyone or mutes
/// for the caller exactly as the HTTP endpoint does, then signals archive-as-completed.
/// <c>dismiss</c> archives only. It does not silence the alert; the next escalation step's
/// delivery creates a fresh notification (CreateNotificationAsync does not dedupe by sourceId).
/// </summary>
/// <remarks>
/// Authorisation: <see cref="IInAppNotificationService.ExecuteActionAsync"/>
/// verifies <c>notification.UserId == userId</c> before dispatching here, so a forwarded
/// notificationId from another user is rejected upstream. Tenant scope for the ack call
/// comes from the request-scoped <see cref="ITenantAccessor"/>, never from the
/// notification payload.
/// </remarks>
/// <seealso cref="INotificationActionHandler"/>
/// <seealso cref="InAppProvider"/>
internal sealed class AlertActionHandler(
    IAlertAcknowledgementService acknowledgementService,
    ITenantAccessor tenantAccessor,
    IHttpContextAccessor httpContextAccessor,
    ILogger<AlertActionHandler> logger
) : INotificationActionHandler
{
    public string NotificationType => InAppNotificationType.AlertFiring.ToWireString();

    public string? RequiredScope(string actionId) => null;

    public async Task<NotificationActionResult> HandleAsync(
        Guid notificationId,
        string actionId,
        string userId,
        string? sourceId,
        Dictionary<string, object>? metadata,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(sourceId, out var excursionId))
        {
            logger.LogWarning(
                "Notification {NotificationId} has invalid sourceId '{SourceId}'; cannot resolve excursion",
                notificationId, sourceId);
            return NotificationActionResult.NotHandled;
        }

        switch (actionId.ParseNotificationActionId())
        {
            case NotificationActionId.Ack:
                if (!tenantAccessor.IsResolved || httpContextAccessor.HttpContext is not { } httpContext)
                {
                    logger.LogWarning(
                        "Cannot acknowledge excursion {ExcursionId}: no tenant or request context",
                        excursionId);
                    return NotificationActionResult.NotHandled;
                }

                await acknowledgementService.AcknowledgeExcursionAsync(
                    tenantAccessor.TenantId,
                    excursionId,
                    $"user:{userId}",
                    httpContext.GetAlertAcknowledgementAuthority(),
                    broadcast: true,
                    cancellationToken);

                return NotificationActionResult.Completed;

            case NotificationActionId.Dismiss:
                return NotificationActionResult.Dismissed;

            default:
                logger.LogWarning(
                    "Unknown action {ActionId} for alert.firing notification {NotificationId}",
                    actionId, notificationId);
                return NotificationActionResult.NotHandled;
        }
    }
}
