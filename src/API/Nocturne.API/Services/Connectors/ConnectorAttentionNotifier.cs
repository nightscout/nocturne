using System.Globalization;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Turns a connector's <see cref="SyncResult.Attention"/> into the tenant owner's in-app
/// notification, and takes it down again once the connector no longer asks. One notification
/// per connector and kind at a time: a sync every fifteen minutes must not file a fresh one each
/// cycle, and a sign-in that succeeds must clear what the failures filed.
/// </summary>
public interface IConnectorAttentionNotifier
{
    /// <summary>
    /// Reconciles the owner's notifications for <paramref name="connectorId"/> with
    /// <paramref name="attention"/>: files the one it asks for if not already up, and archives
    /// any of the other kind. Null archives both. Best-effort: a tenant with no owner, or a
    /// notification store that cannot be written, must not fail the sync that raised it. Runs in
    /// the caller's scope, which must already be resolved to <paramref name="tenantId"/>.
    /// </summary>
    Task ApplyAsync(Guid tenantId, string connectorId, string connectorDisplayName, ConnectorAttention? attention, CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class ConnectorAttentionNotifier(
    ITenantOwnerResolver ownerResolver,
    IInAppNotificationService notifications,
    ILogger<ConnectorAttentionNotifier> logger)
    : IConnectorAttentionNotifier
{
    private static readonly string ReconnectRequiredType = InAppNotificationType.ConnectorReconnectRequired.ToWireString();
    private static readonly string ReconnectSoonType = InAppNotificationType.ConnectorReconnectSoon.ToWireString();

    /// <summary>The action the notification offers; the web app answers it by opening the connector's settings.</summary>
    public const string OpenActionId = "open";

    /// <inheritdoc />
    public async Task ApplyAsync(Guid tenantId, string connectorId, string connectorDisplayName, ConnectorAttention? attention, CancellationToken cancellationToken = default)
    {
        try
        {
            var ownerSubjectId = await ownerResolver.GetOwnerSubjectIdAsync(tenantId, cancellationToken);
            if (ownerSubjectId is null)
            {
                if (attention is not null)
                    logger.LogWarning("Tenant {TenantId} has no owner to tell that {Connector} needs a new sign-in", tenantId, connectorId);
                return;
            }

            var active = await notifications.GetActiveNotificationsAsync(ownerSubjectId, cancellationToken);

            var wanted = attention?.Kind switch
            {
                ConnectorAttentionKind.ReconnectRequired => ReconnectRequiredType,
                ConnectorAttentionKind.ReconnectSoon => ReconnectSoonType,
                _ => null,
            };

            foreach (var type in new[] { ReconnectRequiredType, ReconnectSoonType })
            {
                var standing = active.Any(n => n.Type == type && string.Equals(n.SourceId, connectorId, StringComparison.OrdinalIgnoreCase));

                if (type == wanted && !standing)
                    await FileAsync(notifications, ownerSubjectId, connectorId, connectorDisplayName, attention!, cancellationToken);
                else if (type != wanted && standing)
                    await notifications.ArchiveBySourceAsync(ownerSubjectId, type, connectorId, NotificationArchiveReason.Completed, cancellationToken);
            }
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            logger.LogError(ex, "Could not reconcile the reconnect notification for {Connector} on tenant {TenantId}", connectorId, tenantId);
        }
    }

    private static Task FileAsync(
        IInAppNotificationService notifications, string ownerSubjectId,
        string connectorId, string connectorDisplayName, ConnectorAttention attention, CancellationToken ct)
    {
        var soon = attention.Kind == ConnectorAttentionKind.ReconnectSoon;

        // Title and action label are i18n keys the web app resolves (notification-labels.ts); the
        // subtitle names the connector and, when known, the day the sign-in stops working.
        var subtitle = attention.Deadline is { } deadline
            ? string.Create(CultureInfo.InvariantCulture, $"{connectorDisplayName} · {deadline:yyyy-MM-dd}")
            : connectorDisplayName;

        return notifications.CreateNotificationAsync(
            userId: ownerSubjectId,
            type: soon
                ? InAppNotificationType.ConnectorReconnectSoon.ToWireString()
                : InAppNotificationType.ConnectorReconnectRequired.ToWireString(),
            title: soon
                ? NotificationLabel.ConnectorReconnectSoon.ToWireString()
                : NotificationLabel.ConnectorReconnectRequired.ToWireString(),
            subtitle: subtitle,
            sourceId: connectorId,
            actions: [new NotificationActionDto { ActionId = OpenActionId, Label = NotificationLabel.ConnectorOpenSettings.ToWireString(), Icon = "settings-2" }],
            resolutionConditions: attention.Deadline is { } d && soon
                ? new ResolutionConditions { ExpiresAt = d }
                : null,
            metadata: new Dictionary<string, object>
            {
                ["connectorId"] = connectorId,
                ["connectorName"] = connectorDisplayName,
                ["deadline"] = attention.Deadline?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
            },
            cancellationToken: ct);
    }
}
