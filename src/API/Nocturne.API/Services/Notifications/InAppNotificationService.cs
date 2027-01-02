using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.API.Services.Realtime;

namespace Nocturne.API.Services.Notifications;

/// <summary>
/// Service implementation for managing in-app notifications. Persists notifications via
/// <see cref="IInAppNotificationRepository"/>, broadcasts changes over SignalR via
/// <see cref="ISignalRBroadcastService"/>, applies type-specific defaults from
/// <see cref="INotificationTemplateRegistry"/>, and delegates action handling to registered
/// <see cref="INotificationActionHandler"/> implementations.
/// </summary>
/// <seealso cref="IInAppNotificationService"/>
public class InAppNotificationService : IInAppNotificationService
{
    private readonly IInAppNotificationRepository _repository;
    private readonly ISignalRBroadcastService _broadcastService;
    private readonly INotificationTemplateRegistry _templateRegistry;
    private readonly INotificationBell _bell;
    private readonly DeviceNotificationText _deviceText;
    private readonly NotificationActionHandlerTable _actionHandlers;
    private readonly ILogger<InAppNotificationService> _logger;

    /// <summary>
    /// Most active notifications one source may hold for a user at once. A create that would
    /// exceed it archives the source's oldest active notifications as
    /// <see cref="NotificationArchiveReason.Superseded"/>.
    /// </summary>
    public const int MaxActiveNotificationsPerSource = 10;

    /// <summary>
    /// Initializes a new instance of the <see cref="InAppNotificationService"/> class.
    /// </summary>
    /// <param name="repository">The notification repository</param>
    /// <param name="broadcastService">The SignalR broadcast service</param>
    /// <param name="templateRegistry">The notification template registry for type defaults</param>
    /// <param name="bell">Which types each recipient's bell shows</param>
    /// <param name="deviceText">The text of a notification mirrored to a device</param>
    /// <param name="actionHandlers">Registered notification action handlers</param>
    /// <param name="logger">The logger</param>
    public InAppNotificationService(
        IInAppNotificationRepository repository,
        ISignalRBroadcastService broadcastService,
        INotificationTemplateRegistry templateRegistry,
        INotificationBell bell,
        DeviceNotificationText deviceText,
        NotificationActionHandlerTable actionHandlers,
        ILogger<InAppNotificationService> logger
    )
    {
        _repository = repository;
        _broadcastService = broadcastService;
        _templateRegistry = templateRegistry;
        _bell = bell;
        _deviceText = deviceText;
        _actionHandlers = actionHandlers;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<List<InAppNotificationDto>> GetActiveNotificationsAsync(
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        var notifications = await _repository.GetActiveAsync(userId, cancellationToken);
        var shownInBell = await _bell.ForRecipientAsync(userId, cancellationToken);
        return [.. notifications.Select(n => ToDto(n, shownInBell(n.Type)))];
    }

    /// <inheritdoc />
    public async Task<InAppNotificationDto> CreateNotificationAsync(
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
    )
    {
        NotificationSubjectNaming.RequireTypeNamesNoOne(type);
        var wireType = type.ToWireString();
        var template = _templateRegistry.GetTemplate(type);

        var resolvedCategory = category
            ?? template?.Category
            ?? throw new ArgumentException($"No category provided and no template registered for type '{wireType}'", nameof(type));
        var resolvedUrgency = urgency ?? template?.DefaultUrgency ?? NotificationUrgency.Info;
        var resolvedIcon = icon ?? template?.Icon;
        var resolvedSource = source ?? template?.Source;
        var resolvedActions = actions ?? template?.DefaultActions;
        var resolvedConditions = resolutionConditions ?? template?.DefaultResolutionConditions;

        if (resolvedSource != null)
        {
            await SupersedeOldestOverCapAsync(userId, resolvedSource, cancellationToken);
        }

        var notification = new InAppNotification
        {
            UserId = userId,
            Type = wireType,
            Category = resolvedCategory,
            Urgency = resolvedUrgency,
            Icon = resolvedIcon,
            Source = resolvedSource,
            Title = title,
            Subtitle = subtitle,
            SourceId = sourceId,
            Actions = resolvedActions ?? [],
            ResolutionConditions = resolvedConditions,
            Metadata = metadata
        };

        var created = await _repository.CreateAsync(notification, cancellationToken);
        return await AnnounceAsync(userId, type, created, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> CreateNotificationUnlessActiveAsync(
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
    )
    {
        var wireType = type.ToWireString();
        if ((await _repository.FindBySourceAsync(userId, wireType, sourceId, cancellationToken)).Count > 0)
            return false;

        var template = _templateRegistry.GetTemplate(type);
        var resolvedCategory = category
            ?? template?.Category
            ?? throw new ArgumentException($"No category provided and no template registered for type '{wireType}'", nameof(type));
        var resolvedSource = source ?? template?.Source;
        if (resolvedSource != null)
        {
            await SupersedeOldestOverCapAsync(userId, resolvedSource, cancellationToken);
        }

        var created = await _repository.CreateUnlessActiveAsync(new InAppNotification
        {
            UserId = userId,
            Type = wireType,
            Category = resolvedCategory,
            Urgency = template?.DefaultUrgency ?? NotificationUrgency.Info,
            Icon = template?.Icon,
            Source = resolvedSource,
            Title = title,
            Subtitle = subtitle,
            SourceId = sourceId,
            Actions = template?.DefaultActions ?? [],
            ResolutionConditions = WithExpiry(template?.DefaultResolutionConditions, expiresAt),
            Metadata = metadata
        }, cancellationToken);
        if (created is null)
            return false;

        await AnnounceAsync(userId, type, created, cancellationToken);
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> ReplaceMetadataBySourceAsync(
        string userId,
        InAppNotificationType type,
        string sourceId,
        Dictionary<string, object> metadata,
        DateTime? expiresAt = null,
        CancellationToken cancellationToken = default
    )
    {
        var updated = await _repository.ReplaceMetadataBySourceAsync(
            userId, type.ToWireString(), sourceId, metadata, expiresAt, cancellationToken);
        if (updated is null)
            return false;

        await BroadcastUpdatedAsync(updated, await _bell.ShowsAsync(userId, updated.Type, cancellationToken));
        return true;
    }

    private static ResolutionConditions? WithExpiry(ResolutionConditions? conditions, DateTime? expiresAt) =>
        expiresAt is null
            ? conditions
            : new ResolutionConditions
            {
                ExpiresAt = expiresAt,
                SourceDeletedType = conditions?.SourceDeletedType,
                Glucose = conditions?.Glucose,
            };

    private async Task<InAppNotificationDto> AnnounceAsync(
        string userId,
        InAppNotificationType type,
        InAppNotification created,
        CancellationToken cancellationToken)
    {
        var dto = ToDto(created, await _bell.ShowsAsync(userId, created.Type, cancellationToken));

        _logger.LogInformation(
            "Created in-app notification {NotificationId} of type {Type} for user {UserId}",
            dto.Id,
            created.Type,
            userId
        );

        await _broadcastService.BroadcastNotificationCreatedAsync(userId, dto);

        var onDevice = await _deviceText.WordAsync(dto, cancellationToken);
        if (DeviceNotificationMirror.Qualifies(onDevice, _templateRegistry.GetTemplate(type)?.MirroredToDevices ?? true))
        {
            await _broadcastService.BroadcastDeviceNotificationAsync(
                new DeviceNotificationMirror { UserId = userId, Notification = onDevice });
        }

        return dto;
    }

    /// <summary>
    /// Archives a source's oldest active notifications so that one more create leaves the source
    /// at <see cref="MaxActiveNotificationsPerSource"/>.
    /// </summary>
    private async Task SupersedeOldestOverCapAsync(
        string userId,
        string source,
        CancellationToken cancellationToken
    )
    {
        var active = await _repository.GetActiveBySourceAsync(userId, source, cancellationToken);
        var overflow = active.Count - (MaxActiveNotificationsPerSource - 1);

        for (var i = 0; i < overflow; i++)
        {
            await ArchiveNotificationAsync(
                active[i].Id,
                NotificationArchiveReason.Superseded,
                userId,
                cancellationToken
            );
        }
    }

    /// <inheritdoc />
    public async Task<bool> ArchiveNotificationAsync(
        Guid notificationId,
        NotificationArchiveReason reason,
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        var notification = await _repository.GetByIdAsync(notificationId, cancellationToken);

        if (notification == null)
        {
            _logger.LogWarning(
                "Attempted to archive non-existent notification {NotificationId}",
                notificationId
            );
            return false;
        }

        if (notification.UserId != userId)
        {
            _logger.LogWarning(
                "User {UserId} attempted to archive notification {NotificationId} belonging to another user",
                userId,
                notificationId
            );
            return false;
        }

        var archived = await _repository.ArchiveAsync(notificationId, reason, cancellationToken);

        if (archived == null)
        {
            _logger.LogWarning(
                "Attempted to archive non-existent notification {NotificationId}",
                notificationId
            );
            return false;
        }

        _logger.LogInformation(
            "Archived notification {NotificationId} with reason {Reason}",
            notificationId,
            reason
        );

        await _broadcastService.BroadcastNotificationArchivedAsync(
            archived.UserId, archived.ToDto(shownInBell: false, raisedOnDevice: false), reason);

        return true;
    }

    /// <inheritdoc />
    public async Task<bool> MarkAsReadAsync(
        Guid notificationId,
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        var notification = await _repository.GetByIdAsync(notificationId, cancellationToken);

        if (notification == null || notification.UserId != userId)
        {
            return false;
        }

        if (notification.ReadAt != null)
        {
            return true;
        }

        var updated = await _repository.MarkAsReadAsync(notificationId, cancellationToken);
        if (updated == null)
        {
            return false;
        }

        await BroadcastUpdatedAsync(updated, await _bell.ShowsAsync(userId, updated.Type, cancellationToken));
        return true;
    }

    /// <inheritdoc />
    public async Task<int> MarkAllAsReadAsync(
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        var hidden = await _bell.HiddenTypesAsync(userId, cancellationToken);
        var updated = await _repository.MarkAllAsReadAsync(
            userId,
            hidden,
            cancellationToken);
        const bool everyMarkedRowIsShown = true;
        foreach (var notification in updated)
        {
            await BroadcastUpdatedAsync(notification, everyMarkedRowIsShown);
        }

        _logger.LogInformation(
            "Marked {Count} notifications read for user {UserId}",
            updated.Count,
            userId
        );

        return updated.Count;
    }

    private Task BroadcastUpdatedAsync(InAppNotification notification, bool shownInBell) =>
        _broadcastService.BroadcastNotificationUpdatedAsync(notification.UserId, ToDto(notification, shownInBell));

    private InAppNotificationDto ToDto(InAppNotification notification, bool shownInBell) =>
        notification.ToDto(shownInBell, _templateRegistry.GetStoredTemplate(notification.Type)?.RaisedOnDevice ?? false);

    /// <inheritdoc />
    public async Task<NotificationActionResult> ExecuteActionAsync(
        Guid notificationId,
        string actionId,
        string userId,
        AlertAcknowledgementAuthority caller,
        CancellationToken cancellationToken = default
    )
    {
        var notification = await _repository.GetByIdAsync(notificationId, cancellationToken);

        if (notification == null)
        {
            _logger.LogWarning(
                "Attempted to execute action on non-existent notification {NotificationId}",
                notificationId
            );
            return NotificationActionResult.NotHandled;
        }

        // Verify the notification belongs to the user
        if (notification.UserId != userId)
        {
            _logger.LogWarning(
                "User {UserId} attempted to execute action on notification {NotificationId} belonging to another user",
                userId,
                notificationId
            );
            return NotificationActionResult.NotHandled;
        }

        var handler = _actionHandlers.For(notification.Type);
        var admission = NotificationActionAccess.Admit(caller, notification.Type, actionId, handler);
        switch (admission.Grant)
        {
            case NotificationActionGrant.Refused:
                _logger.LogWarning(
                    "User {UserId} without {Scope} attempted action {ActionId} on {Type} notification {NotificationId}",
                    userId,
                    admission.RefusedScope,
                    actionId,
                    notification.Type,
                    notificationId
                );
                return NotificationActionResult.RefusedFor(admission.RefusedScope!);

            case NotificationActionGrant.Archive:
                return await ArchiveForActionAsync(notificationId, admission.ArchiveReason!.Value, userId, cancellationToken);
        }

        _logger.LogDebug(
            "Executing action {ActionId} on notification {NotificationId}",
            actionId,
            notificationId
        );

        var builtInArchive = actionId.ParseNotificationActionId().BuiltInArchive();

        if (handler is not null)
        {
            var result = await handler.HandleAsync(
                notificationId,
                actionId,
                userId,
                caller,
                notification.SourceId,
                notification.Metadata,
                cancellationToken
            );

            if (result.Handled || builtInArchive is null)
            {
                if (result.Archive is { } reason)
                {
                    await ArchiveNotificationAsync(notificationId, reason, userId, cancellationToken);
                }

                return result;
            }

            _logger.LogInformation(
                "Handler for type {Type} declined {ActionId}, archiving notification {NotificationId}",
                notification.Type,
                actionId,
                notificationId
            );
        }

        return await ArchiveForActionAsync(
            notificationId, builtInArchive ?? NotificationArchiveReason.Completed, userId, cancellationToken);
    }

    private async Task<NotificationActionResult> ArchiveForActionAsync(
        Guid notificationId, NotificationArchiveReason reason, string userId, CancellationToken cancellationToken)
    {
        var archived = await ArchiveNotificationAsync(notificationId, reason, userId, cancellationToken);
        return new NotificationActionResult(archived, archived ? reason : null);
    }

    /// <inheritdoc />
    public async Task<bool> ArchiveBySourceAsync(
        string userId,
        InAppNotificationType type,
        string sourceId,
        NotificationArchiveReason reason,
        CancellationToken cancellationToken = default
    )
    {
        var wireType = type.ToWireString();
        var notifications = await _repository.FindBySourceAsync(
            userId,
            wireType,
            sourceId,
            cancellationToken
        );

        if (notifications.Count == 0)
        {
            _logger.LogDebug(
                "No active notification found for user {UserId}, type {Type}, source {SourceId}",
                userId,
                wireType,
                sourceId
            );
            return false;
        }

        var archived = false;
        foreach (var notification in notifications)
            archived |= await ArchiveNotificationAsync(notification.Id, reason, userId, cancellationToken);
        return archived;
    }
}
