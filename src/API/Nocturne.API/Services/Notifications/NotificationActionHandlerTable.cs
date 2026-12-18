using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Notifications;

/// <summary>
/// The registered <see cref="INotificationActionHandler"/> for each notification type, the one lookup
/// both <see cref="NotificationActionAccess"/> and <see cref="InAppNotificationService"/> admit and
/// dispatch by.
/// </summary>
public sealed class NotificationActionHandlerTable(IEnumerable<INotificationActionHandler> handlers)
{
    private readonly Dictionary<string, INotificationActionHandler> _byType =
        handlers.ToDictionary(h => h.NotificationType.ToWireString());

    /// <summary>The handler for a stored notification's wire type, or null when none is registered.</summary>
    public INotificationActionHandler? For(string notificationType) =>
        _byType.GetValueOrDefault(notificationType);
}
