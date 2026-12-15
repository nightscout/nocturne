using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Notifications;

/// <summary>
/// Outcome returned by an <see cref="INotificationActionHandler"/>. The orchestrator
/// (<see cref="IInAppNotificationService.ExecuteActionAsync"/>) owns the side effect of
/// archiving so handlers stay free of a back-reference to the notification service —
/// preventing a captive-dependency cycle when handlers are injected as
/// <c>IEnumerable&lt;INotificationActionHandler&gt;</c>.
/// </summary>
/// <param name="Handled">
/// Whether the action was understood and processed successfully. For <c>dismiss</c> and
/// <c>navigate</c>, not handled makes the orchestrator archive the notification itself, so a
/// handler declines either by returning <see cref="NotHandled"/>.
/// </param>
/// <param name="Archive">If non-null, the orchestrator archives the notification with this reason.</param>
/// <param name="RefusedScope">
/// The scope the caller lacks when the orchestrator refused the action without running anything.
/// </param>
public readonly record struct NotificationActionResult(
    bool Handled,
    NotificationArchiveReason? Archive = null,
    string? RefusedScope = null)
{
    public static NotificationActionResult NotHandled => new(false);
    public static NotificationActionResult RefusedFor(string scope) => new(false, RefusedScope: scope);
    public static NotificationActionResult HandledNoArchive => new(true);
    public static NotificationActionResult Completed => new(true, NotificationArchiveReason.Completed);
    public static NotificationActionResult Dismissed => new(true, NotificationArchiveReason.Dismissed);
}

/// <summary>
/// Handles notification-specific actions. Registered per notification type string.
/// </summary>
public interface INotificationActionHandler
{
    /// <summary>
    /// The notification type string this handler is responsible for (e.g., "SuggestedMealMatch")
    /// </summary>
    string NotificationType { get; }

    /// <summary>
    /// The scope a caller needs, beyond the gate on the action endpoint, for this handler to run
    /// <paramref name="actionId"/>, or null when it needs none. The orchestrator never hands a caller
    /// without it to <see cref="HandleAsync"/>: <c>dismiss</c> and <c>navigate</c> are then only
    /// archived, and any other action is refused for the scope.
    /// </summary>
    string? RequiredScope(string actionId);

    /// <param name="notificationId">The notification ID being acted on.</param>
    /// <param name="actionId">The specific action to execute (e.g., "accept", "dismiss").</param>
    /// <param name="userId">The user executing the action.</param>
    /// <param name="caller">
    /// The authority the orchestrator admitted the run with. A handler acts with it and reads no other.
    /// </param>
    /// <param name="sourceId">The source entity ID from the notification, if any.</param>
    /// <param name="metadata">Notification-specific metadata, if any.</param>
    Task<NotificationActionResult> HandleAsync(
        Guid notificationId,
        string actionId,
        string userId,
        AlertAcknowledgementAuthority caller,
        string? sourceId,
        Dictionary<string, object>? metadata,
        CancellationToken cancellationToken = default);
}
