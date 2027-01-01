using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Notifications;

/// <summary>
/// Service interface for V1 notification operations with 1:1 legacy JavaScript compatibility
/// Handles notification acknowledgments and admin notifications
/// Based on the legacy notifications.js and adminnotifies.js implementations
/// </summary>
public interface INotificationV1Service
{
    /// <summary>
    /// Acknowledges a notification alarm to silence it
    /// Implements the legacy notifications.ack() functionality
    /// </summary>
    Task<NotificationAckResponse> AckNotificationAsync(
        NotificationAckRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Gets the count of the admin notifications, and the notifications themselves only when
    /// <paramref name="readsTexts"/>, as the legacy adminnotifies.getNotifies() did for an admin. The refused
    /// keys of the site are one of them while their notice is open.
    /// </summary>
    Task<AdminNotifiesResponse> GetAdminNotifiesAsync(
        bool readsTexts,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Adds a new admin notification or increments count if it already exists
    /// Implements the legacy adminnotifies.addNotify() functionality
    /// </summary>
    /// <returns>Success response</returns>
    Task<NotificationAckResponse> AddAdminNotificationAsync(
        AdminNotification notification,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Clears all admin notifications. The notice of refused keys comes back at the first refusal after 8 hours.
    /// Implements the legacy adminnotifies.cleanAll() functionality
    /// </summary>
    Task ClearAllAdminNotificationsAsync(CancellationToken cancellationToken = default);

}
