using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Notifications;

/// <summary>
/// Service for managing in-app notifications displayed to users
/// </summary>
public interface IInAppNotificationService
{
    /// <summary>
    /// Get all active (non-archived) notifications for a user
    /// </summary>
    Task<List<InAppNotificationDto>> GetActiveNotificationsAsync(
        string userId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Creates a notification. Each of <paramref name="category"/>, <paramref name="urgency"/>,
    /// <paramref name="icon"/>, <paramref name="source"/>, <paramref name="actions"/> and
    /// <paramref name="resolutionConditions"/> that is null takes the default of the template of
    /// <paramref name="type"/>. <paramref name="sourceId"/> names the entity the notification is about, for
    /// grouping and resolution.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// <paramref name="type"/> names a person (<see cref="NotificationSubjectNaming"/>), which
    /// <see cref="CreateNotificationUnlessActiveAsync"/> files.
    /// </exception>
    Task<InAppNotificationDto> CreateNotificationAsync(
        string userId,
        InAppNotificationType type,
        string title,
        NotificationCategory? category = null,
        NotificationUrgency? urgency = null,
        string? icon = null,
        string? source = null,
        string? subtitle = null,
        string? sourceId = null,
        List<NotificationActionDto>? actions = null,
        ResolutionConditions? resolutionConditions = null,
        Dictionary<string, object>? metadata = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Creates a notification unless the user already has an active one of
    /// <paramref name="type"/> and <paramref name="sourceId"/>; concurrent callers create one.
    /// <paramref name="expiresAt"/> closes it at that time, beside what its template resolves it on.
    /// </summary>
    /// <returns>Whether a notification was created: not when one stood, nor when a person it names is gone.</returns>
    Task<bool> CreateNotificationUnlessActiveAsync(
        string userId,
        InAppNotificationType type,
        string title,
        string sourceId,
        NotificationCategory? category = null,
        string? source = null,
        string? subtitle = null,
        Dictionary<string, object>? metadata = null,
        DateTime? expiresAt = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Replaces the metadata of the user's active notification of <paramref name="type"/> and
    /// <paramref name="sourceId"/>, moves its expiry when <paramref name="expiresAt"/> is given, and sends
    /// the update to the user's open tabs without announcing it again.
    /// </summary>
    /// <returns>Whether an active notification was found.</returns>
    Task<bool> ReplaceMetadataBySourceAsync(
        string userId,
        InAppNotificationType type,
        string sourceId,
        Dictionary<string, object> metadata,
        DateTime? expiresAt = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Archive a notification with a reason, confined to a notification the given user owns
    /// </summary>
    /// <returns>True if archived successfully, false if not found or owned by another user</returns>
    Task<bool> ArchiveNotificationAsync(
        Guid notificationId,
        NotificationArchiveReason reason,
        string userId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Runs an action on a notification the user owns, once <paramref name="caller"/> is admitted to
    /// it on the notification's type, including the scope the type's handler declares in
    /// <see cref="INotificationActionHandler.RequiredScope"/>. A refused caller runs nothing. An
    /// admitted caller whose run is only the archive gets the archive. Otherwise the handler
    /// registered for the type gets the action first, including <c>dismiss</c> and <c>navigate</c>,
    /// and those two archive the notification themselves when the type has no handler or its
    /// handler does not handle them.
    /// </summary>
    /// <returns>
    /// <see cref="NotificationActionResult.Handled"/> when the action ran,
    /// <see cref="NotificationActionResult.RefusedScope"/> when <paramref name="caller"/> was refused,
    /// and <see cref="NotificationActionResult.NotHandled"/> when the notification is missing or not
    /// the user's, or no handler took the action.
    /// </returns>
    Task<NotificationActionResult> ExecuteActionAsync(
        Guid notificationId,
        string actionId,
        string userId,
        AlertAcknowledgementAuthority caller,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Mark a single notification read for the given user
    /// </summary>
    /// <returns>True if the notification was found and belongs to the user, false otherwise</returns>
    Task<bool> MarkAsReadAsync(
        Guid notificationId,
        string userId,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Mark all of a user's active, unread notifications read that the user's bell shows. Those of a type the bell hides stay unread.
    /// </summary>
    /// <returns>The number of notifications that were marked read</returns>
    Task<int> MarkAllAsReadAsync(
        string userId,
        CancellationToken cancellationToken = default
    );

    /// <summary>Archives every active notification of the user with this type and source identifier.</summary>
    /// <returns>True if a notification was found and archived, false otherwise</returns>
    Task<bool> ArchiveBySourceAsync(
        string userId,
        InAppNotificationType type,
        string sourceId,
        NotificationArchiveReason reason,
        CancellationToken cancellationToken = default
    );
}
