using Nocturne.API.Helpers;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.API.Services.Auth.RefusedKeys;
using Nocturne.API.Services.Realtime;

namespace Nocturne.API.Services.Notifications;

/// <summary>
/// In-memory alarm and admin-notification service with 1:1 legacy JavaScript compatibility.
/// Implements functionality from <c>notifications.js</c> and <c>adminnotifies.js</c>. Alarm snoozes
/// live in <see cref="LegacyAlarmSnoozeStore"/>, admin notifications in
/// <see cref="LegacyNotificationStore"/> and the refused keys among them in <see cref="RefusedKeyLog"/>.
/// </summary>
/// <seealso cref="INotificationV1Service"/>
public class NotificationV1Service : INotificationV1Service
{
    private readonly ILogger<NotificationV1Service> _logger;
    private readonly ISignalRBroadcastService _signalRBroadcastService;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly LegacyAlarmSnoozeStore _snoozes;
    private readonly LegacyNotificationStore _notifications;
    private readonly RefusedKeyLog _refusedKeys;
    private readonly IDocumentProcessingService _documents;
    private readonly TimeProvider _time;

    public NotificationV1Service(
        ILogger<NotificationV1Service> logger,
        ISignalRBroadcastService signalRBroadcastService,
        ITenantAccessor tenantAccessor,
        LegacyAlarmSnoozeStore snoozes,
        LegacyNotificationStore notifications,
        RefusedKeyLog refusedKeys,
        IDocumentProcessingService documents,
        TimeProvider timeProvider
    )
    {
        _logger = logger;
        _signalRBroadcastService = signalRBroadcastService;
        _tenantAccessor = tenantAccessor;
        _snoozes = snoozes;
        _notifications = notifications;
        _refusedKeys = refusedKeys;
        _documents = documents;
        _time = timeProvider;
    }

    public Task<NotificationAckResponse> AckNotificationAsync(
        NotificationAckRequest request,
        CancellationToken cancellationToken = default
    ) => AckNotificationAsync(request, _time.GetUtcNow(), cancellationToken);

    private async Task<NotificationAckResponse> AckNotificationAsync(
        NotificationAckRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        try
        {
            _logger.LogDebug(
                "Processing notification acknowledgment for level {Level}, group {Group}",
                request.Level,
                LogText.Sanitize(request.Group)
            );

            var currentTime = now.ToUnixTimeMilliseconds();
            var silenceTime = request.Time ?? NotificationAckRequest.DefaultSilenceTimeMs;

            if (!_snoozes.TrySnooze(_tenantAccessor.TenantId, request.Level, request.Group, silenceTime, now))
            {
                var message =
                    $"Alarm has already been snoozed, don't snooze it again, level: {request.Level}, group: {request.Group}";
                _logger.LogWarning(
                    "Alarm has already been snoozed - level: {Level}, group: {Group}",
                    request.Level,
                    LogText.Sanitize(request.Group)
                );
                return new NotificationAckResponse
                {
                    Success = false,
                    Message = message,
                    Timestamp = currentTime,
                };
            }

            _logger.LogInformation(
                "Acknowledged alarm - level: {Level}, group: {Group}, silenceTime: {SilenceTime}ms",
                request.Level,
                LogText.Sanitize(request.Group),
                silenceTime
            );

            // Send clear alarm notification if requested (replaces legacy ctx.bus.emit('notification', notify))
            if (request.Clear is { } reach)
            {
                var clearNotification = new NotificationBase
                {
                    Clear = true,
                    Group = request.Group,
                    Level = request.Level,
                    Title = "All Clear",
                    Message = $"{request.Group} - {(request.Level == 2 ? "Urgent" : "Warning")} was ack'd",
                    Timestamp = currentTime,
                };

                await _signalRBroadcastService.BroadcastClearAlarmAsync(clearNotification, reach);
            }

            // If level 2 (URGENT), also acknowledge level 1 (WARN) - legacy behavior
            if (request.Level == 2)
            {
                await AckNotificationAsync(
                    new NotificationAckRequest
                    {
                        Level = 1,
                        Group = request.Group,
                        Time = request.Time,
                    },
                    now,
                    cancellationToken
                );
            }

            return new NotificationAckResponse
            {
                Success = true,
                Message = $"Acknowledged {request.Group} - Level {request.Level}",
                Timestamp = currentTime,
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error acknowledging notification for level {Level}, group {Group}",
                request.Level,
                LogText.Sanitize(request.Group)
            );
            return new NotificationAckResponse
            {
                Success = false,
                Message = "Internal error processing acknowledgment",
                Timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds(),
            };
        }
    }

    public Task<AdminNotifiesResponse> GetAdminNotifiesAsync(
        bool readsTexts,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var notifications = _notifications.ListAdminNotifications(_tenantAccessor.TenantId);
            if (_refusedKeys.GetLegacyListed(_tenantAccessor.TenantId) is { } refused)
                notifications.Add(RefusedKeyText.LegacyNotification(refused));

            _logger.LogDebug(
                "Returning {Count} notifications, details visible: {ReadsTexts}",
                notifications.Count,
                readsTexts
            );

            return Task.FromResult(new AdminNotifiesResponse
            {
                Status = 200,
                Message = new AdminNotifiesMessage
                {
                    Notifies = readsTexts ? notifications : [],
                    NotifyCount = notifications.Count,
                },
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving admin notifications");
            return Task.FromResult(new AdminNotifiesResponse
            {
                Status = 500,
                Message = new AdminNotifiesMessage
                {
                    Notifies = new List<AdminNotification>(),
                    NotifyCount = 0,
                },
            });
        }
    }

    public Task<NotificationAckResponse> AddAdminNotificationAsync(
        AdminNotification notification,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            if (notification == null)
            {
                return Task.FromResult(
                    new NotificationAckResponse
                    {
                        Success = false,
                        Message = "Notification cannot be null",
                        Timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds(),
                    }
                );
            }

            // The admin page of Nightscout shows both texts as markup.
            notification.Title = _documents.SanitizeHtml(notification.Title);
            notification.Message = _documents.SanitizeHtml(notification.Message);

            // Implement legacy adminnotifies.addNotify() behavior
            notification.Title = string.IsNullOrEmpty(notification.Title)
                ? "None"
                : notification.Title;
            notification.Message = string.IsNullOrEmpty(notification.Message)
                ? "None"
                : notification.Message;

            var count = _notifications.AddAdminNotification(_tenantAccessor.TenantId, notification);
            _logger.LogDebug(
                "Recorded admin notification: {Message}, count: {Count}",
                notification.Message,
                count
            );

            return Task.FromResult(
                new NotificationAckResponse
                {
                    Success = true,
                    Message = "Admin notification added successfully",
                    Timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds(),
                }
            );
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error adding admin notification");
            return Task.FromResult(
                new NotificationAckResponse
                {
                    Success = false,
                    Message = "Internal error adding admin notification",
                    Timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds(),
                }
            );
        }
    }

    public Task ClearAllAdminNotificationsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Clear all notifications
            _notifications.ClearAdminNotifications(_tenantAccessor.TenantId);
            _refusedKeys.ClearFromLegacyList(_tenantAccessor.TenantId);

            _logger.LogInformation("Cleared all admin notifications");
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error clearing all admin notifications");
            return Task.CompletedTask;
        }
    }
}
