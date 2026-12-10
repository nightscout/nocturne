using Microsoft.AspNetCore.Authorization;
using Nocturne.API.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts.Providers;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Monitoring;

/// <summary>
/// In-app notifications for the signed-in user. Create, list and run actions on notifications.
/// Mark them as read or dismiss them.
/// </summary>
/// <remarks>
/// <para>
/// Creating a notification requires <see cref="Scope.AlertsReadWrite"/>: an in-app
/// notification is a delivery channel for an alert, so minting one puts an alert in front of a
/// user. The per-action <c>[Authorize]</c> alone is satisfied by any credential carrying a subject,
/// including a read-only follower token holding nothing but <c>glucose.read</c>.
/// </para>
/// <para>
/// <see cref="ExecuteAction"/> additionally accepts <see cref="Scope.DeviceNotify"/>, for the
/// same reason <see cref="AlertsController.AcknowledgeExcursion"/> does, but only for an
/// <c>alert.firing</c> notification or a <c>dismiss</c>; see that action's remarks.
/// </para>
/// <para>
/// <see cref="MarkAsRead"/>, <see cref="MarkAllAsRead"/> and <see cref="DismissNotification"/>
/// carry no scope gate. They write only the caller's own bookkeeping — <c>read_at</c>, and the
/// archive flags — on a row the service confines to the caller's subject, and they change no alert
/// state: archiving an <c>alert.firing</c> notification does not acknowledge or silence the
/// excursion behind it. Gating them on <c>alerts.readwrite</c> left every role that receives alerts
/// without holding that scope with a bell badge it could never clear.
/// </para>
/// <para>
/// Every action here resolves the caller through <see cref="HttpContextExtensions.GetSubjectIdString"/>
/// and returns 401 when it is absent, so a guest session — which authenticates with
/// <c>SubjectId = null</c> — reaches none of them.
/// </para>
/// </remarks>
/// <seealso cref="IInAppNotificationService"/>
[ApiController]
[Tags("Monitoring")]
[Route("api/v4/notifications")]
public class NotificationsController : ControllerBase
{
    private readonly IInAppNotificationService _notificationService;
    private readonly INotificationBell _bell;
    private readonly ILogger<NotificationsController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="NotificationsController"/> class.
    /// </summary>
    /// <param name="notificationService">The notification service</param>
    /// <param name="bell">Which types the caller's bell shows</param>
    /// <param name="logger">The logger</param>
    public NotificationsController(
        IInAppNotificationService notificationService,
        INotificationBell bell,
        ILogger<NotificationsController> logger
    )
    {
        _notificationService = notificationService;
        _bell = bell;
        _logger = logger;
    }

    /// <summary>
    /// Create a notification programmatically (for integrations and services)
    /// </summary>
    [HttpPost]
    [Authorize]
    [RequireScope(Scope.AlertsReadWrite)]
    [ProducesResponseType(typeof(InAppNotificationDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> CreateNotification(
        [FromBody] CreateNotificationRequest request,
        CancellationToken cancellationToken)
    {
        var userId = HttpContext.GetSubjectIdString();

        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized();
        }

        try
        {
            var notification = await _notificationService.CreateNotificationAsync(
                userId,
                request.Type,
                request.Title,
                category: request.Category,
                urgency: request.Urgency,
                icon: request.Icon,
                source: request.Source,
                subtitle: request.Subtitle,
                sourceId: request.SourceId,
                actions: request.Actions,
                resolutionConditions: request.ResolutionConditions,
                metadata: request.Metadata,
                cancellationToken: cancellationToken);

            return Created($"/api/v4/notifications/{notification.Id}", notification);
        }
        catch (ArgumentException ex)
        {
            return this.BadRequestProblem(ex.Message);
        }
    }

    /// <inheritdoc cref="IInAppNotificationService.GetActiveNotificationsAsync"/>
    [HttpGet]
    [RemoteQuery]
    [Authorize]
    [ProducesResponseType(typeof(List<InAppNotificationDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<List<InAppNotificationDto>>> GetNotifications()
    {
        var userId = HttpContext.GetSubjectIdString();

        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized();
        }

        var notifications = await _notificationService.GetActiveNotificationsAsync(
            userId,
            HttpContext.RequestAborted
        );

        return Ok(notifications);
    }

    /// <summary>
    /// Every notification type, with whether the caller's bell in this site shows it and, for a type that
    /// always shows, why.
    /// </summary>
    [HttpGet("bell-settings")]
    [RemoteQuery]
    [Authorize]
    [ProducesResponseType(typeof(IReadOnlyList<NotificationBellSetting>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<IReadOnlyList<NotificationBellSetting>>> GetBellSettings()
    {
        if (HttpContext.GetSubjectId() is not { } subjectId)
        {
            return Unauthorized();
        }

        return Ok(await _bell.GetSettingsAsync(subjectId, HttpContext.RequestAborted));
    }

    /// <summary>
    /// Turns one notification type on or off in the caller's own bell in this site. Notifications of a type
    /// turned off are still raised and listed on the notifications page. A type that always shows is refused.
    /// </summary>
    [HttpPut("bell-settings")]
    [DenyDemoSubject]
    [RequireInteractiveSession]
    [RemoteCommand(Invalidates = ["GetBellSettings", "GetNotifications"])]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult> SetBellSetting([FromBody] SetNotificationBellRequest request)
    {
        if (HttpContext.GetSubjectId() is not { } subjectId)
        {
            return Unauthorized();
        }

        if (!await _bell.SetShownInBellAsync(subjectId, request.Type, request.ShownInBell, HttpContext.RequestAborted))
        {
            return this.BadRequestProblem($"Notifications of type '{request.Type.ToWireString()}' always show in the bell.");
        }

        return NoContent();
    }

    /// <inheritdoc cref="IInAppNotificationService.ExecuteActionAsync"/>
    /// <summary>
    /// Run an action on one of the caller's own notifications; another user's notification is
    /// refused. Also accepts <c>device.notify</c>, which every member holding a permission has, but
    /// with it alone a caller may run any action on an <c>alert.firing</c> notification and only
    /// <c>dismiss</c> on another type; other actions on other types need <c>alerts.readwrite</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Accepts <see cref="Scope.DeviceNotify"/> as well as
    /// <see cref="Scope.AlertsReadWrite"/>, because this is the second path to the excursion
    /// acknowledgement <see cref="AlertsController.AcknowledgeExcursion"/> serves: the Acknowledge
    /// action on an <c>alert.firing</c> in-app notification dispatches through
    /// <see cref="IInAppNotificationService.ExecuteActionAsync"/> to
    /// <c>AlertActionHandler</c>, which calls
    /// <see cref="Core.Contracts.Alerts.IAlertAcknowledgementService.AcknowledgeExcursionAsync"/>,
    /// which decides between acknowledging for everyone and muting for the caller. The resolver
    /// grants <c>device.notify</c> to any member holding at least one permission, so every member
    /// can at least mute an alert that reaches them.
    /// </para>
    /// <para>
    /// <see cref="IInAppNotificationService.ExecuteActionAsync"/> is a generic dispatcher, not an
    /// acknowledgement endpoint: it hands the action to whichever
    /// <see cref="INotificationActionHandler"/> is registered for the notification's type, and those
    /// handlers mutate their own domains, each gated as its own controller gates it (the meal-match
    /// <c>dismiss</c> and <c>accept</c>, as
    /// <see cref="Services.NotificationActionHandlers.MealMatchActionHandler"/> states). So a caller
    /// holding only <c>device.notify</c> reaches the dispatcher for
    /// <see cref="InAppNotificationType.AlertFiring"/> alone. Its <c>dismiss</c> on any type never
    /// reaches the dispatcher: it is the archive <see cref="DismissNotification"/> runs with no
    /// scope, so it changes the caller's own bookkeeping and no handler's domain.
    /// </para>
    /// <para>
    /// Ownership is enforced downstream rather than by the scope: the service rejects the call
    /// unless <c>notification.UserId</c> equals the caller's subject, so the wider gate reaches only
    /// the caller's own notifications.
    /// </para>
    /// </remarks>
    [HttpPost("{id:guid}/actions/{actionId}")]
    [RemoteCommand(Invalidates = ["GetNotifications", "MealMatching_GetSuggestions", "Nutrition_GetMeals"])]
    [Authorize]
    [RequireScope(Scope.AlertsReadWrite, Scope.DeviceNotify)]
    [ScopeDecidedBy(typeof(InAppNotificationType), nameof(InAppNotificationType.AlertFiring))]
    [ScopeDecidedBy(typeof(InAppProvider), nameof(InAppProvider.DismissActionId))]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> ExecuteAction(Guid id, string actionId)
    {
        var userId = HttpContext.GetSubjectIdString();

        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized();
        }

        if (!HttpContext.HasScope(Scope.AlertsReadWrite))
        {
            if (string.Equals(actionId, InAppProvider.DismissActionId, StringComparison.OrdinalIgnoreCase))
            {
                var archived = await _notificationService.ArchiveNotificationAsync(
                    id,
                    NotificationArchiveReason.Dismissed,
                    userId,
                    HttpContext.RequestAborted
                );

                return archived ? NoContent() : NotFound();
            }

            var type = await _notificationService.GetNotificationTypeAsync(
                id,
                userId,
                HttpContext.RequestAborted
            );

            if (type == null)
            {
                return NotFound();
            }

            if (!string.Equals(type, InAppNotificationType.AlertFiring.ToWireString(), StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "User {UserId} holding only device.notify attempted action {ActionId} on {Type} notification {NotificationId}",
                    userId,
                    actionId,
                    type,
                    id
                );
                return this.ForbiddenForScope(Scope.AlertsReadWrite);
            }
        }

        _logger.LogDebug(
            "User {UserId} executing action {ActionId} on notification {NotificationId}",
            userId,
            actionId,
            id
        );

        var result = await _notificationService.ExecuteActionAsync(
            id,
            actionId,
            userId,
            HttpContext.RequestAborted
        );

        if (result.RefusedScope is { } refusedScope)
        {
            return this.ForbiddenForScope(refusedScope);
        }

        if (!result.Handled)
        {
            return NotFound();
        }

        return NoContent();
    }

    /// <inheritdoc cref="IInAppNotificationService.MarkAllAsReadAsync"/>
    [HttpPost("read-all")]
    [RemoteCommand(Invalidates = ["GetNotifications"])]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult> MarkAllAsRead()
    {
        var userId = HttpContext.GetSubjectIdString();

        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized();
        }

        await _notificationService.MarkAllAsReadAsync(userId, HttpContext.RequestAborted);

        return NoContent();
    }

    /// <inheritdoc cref="IInAppNotificationService.MarkAsReadAsync"/>
    [HttpPost("{id:guid}/read")]
    [RemoteCommand(Invalidates = ["GetNotifications"])]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> MarkAsRead(Guid id)
    {
        var userId = HttpContext.GetSubjectIdString();

        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized();
        }

        var success = await _notificationService.MarkAsReadAsync(
            id,
            userId,
            HttpContext.RequestAborted
        );

        if (!success)
        {
            return NotFound();
        }

        return NoContent();
    }

    /// <inheritdoc cref="IInAppNotificationService.ArchiveNotificationAsync"/>
    [HttpDelete("{id:guid}")]
    [RemoteCommand(Invalidates = ["GetNotifications"])]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DismissNotification(Guid id)
    {
        var userId = HttpContext.GetSubjectIdString();

        if (string.IsNullOrEmpty(userId))
        {
            return Unauthorized();
        }

        _logger.LogDebug(
            "User {UserId} dismissing notification {NotificationId}",
            userId,
            id
        );

        var success = await _notificationService.ArchiveNotificationAsync(
            id,
            NotificationArchiveReason.Dismissed,
            userId,
            HttpContext.RequestAborted
        );

        if (!success)
        {
            return NotFound();
        }

        return NoContent();
    }
}
