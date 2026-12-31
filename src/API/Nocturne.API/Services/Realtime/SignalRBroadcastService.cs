using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Nocturne.API.Hubs;
using Nocturne.API.Services.Monitoring;
using Nocturne.API.Services.Notifications;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Realtime;

/// <summary>
/// Service for broadcasting real-time updates via SignalR, replacing the legacy socket.io server-side broadcasting.
/// All broadcasts are scoped to the current tenant's SignalR groups to enforce isolation.
/// </summary>
/// <remarks>
/// Every method logs its own failure at error and returns, so a caller does not wrap it in a try. A
/// broadcast announces a write that has already committed, so a hub or backplane outage, and a defect
/// in the broadcast itself, must not fail the caller that wrote.
/// </remarks>
/// <seealso cref="SignalRBroadcastService"/>
/// <seealso cref="DataHub"/>
/// <seealso cref="AlarmHub"/>
/// <seealso cref="ConfigHub"/>
/// <seealso cref="AlertHub"/>
public interface ISignalRBroadcastService
{
    /// <summary>
    /// Broadcast data update to authorized clients (replaces socket.io 'dataUpdate' event)
    /// </summary>
    Task BroadcastDataUpdateAsync(object data);

    /// <summary>
    /// Broadcast notification to alarm subscribers (replaces socket.io 'notification' event)
    /// </summary>
    Task BroadcastNotificationAsync(NotificationBase notification);

    /// <summary>
    /// Broadcast announcement to alarm subscribers (replaces socket.io 'announcement' event)
    /// </summary>
    Task BroadcastAnnouncementAsync(NotificationBase announcement);

    /// <summary>
    /// Broadcast an announcement someone wrote as a treatment, to the alarm subscribers of
    /// <see cref="RealtimeGroups.TreatmentAnnouncements"/>. Its own event, so the bridge can apply the same
    /// limit to its Socket.IO <c>/alarm</c> clients, which hear it as Nightscout's <c>announcement</c>.
    /// </summary>
    Task BroadcastTreatmentAnnouncementAsync(NotificationBase announcement);

    /// <summary>
    /// Broadcast alarm to alarm subscribers (replaces socket.io 'alarm' event)
    /// </summary>
    Task BroadcastAlarmAsync(NotificationBase alarm);

    /// <summary>
    /// Broadcast urgent alarm to alarm subscribers (replaces socket.io 'urgent_alarm' event)
    /// </summary>
    Task BroadcastUrgentAlarmAsync(NotificationBase urgentAlarm);

    /// <summary>
    /// Broadcast clear alarm to alarm subscribers (replaces socket.io 'clear_alarm' event). One that reaches
    /// only the <see cref="AlarmClearReach.WebOverlay"/> is an event of its own, <c>overlay_clear_alarm</c>,
    /// which the bridge relays to the web app alone.
    /// </summary>
    Task BroadcastClearAlarmAsync(NotificationBase clearAlarm, AlarmClearReach reach);

    /// <summary>
    /// Broadcast an alert engine alarm or all-clear to alarm subscribers, as one of the
    /// engine alarm events of <see cref="HubEvent"/>.
    /// </summary>
    Task BroadcastEngineAlarmAsync(HubEvent hubEvent, NotificationBase notify);

    // Storage events
    /// <summary>
    /// Broadcast storage create event (replaces socket.io 'create' event in storage namespace)
    /// </summary>
    Task BroadcastStorageCreateAsync(string collectionName, object data);

    /// <summary>
    /// Broadcast storage update event (replaces socket.io 'update' event in storage namespace)
    /// </summary>
    Task BroadcastStorageUpdateAsync(string collectionName, object data);

    /// <summary>
    /// Broadcast storage delete event (replaces socket.io 'delete' event in storage namespace)
    /// </summary>
    Task BroadcastStorageDeleteAsync(string collectionName, object data);

    /// <summary>
    /// Broadcast a tracker instance update to the tenant's authorized clients, as a
    /// <c>trackerUpdate</c> event.
    /// </summary>
    Task BroadcastTrackerUpdateAsync(TrackerRealtimeAction action, TrackerInstanceDto trackerInstance);

    /// <summary>
    /// Tell the tenant's authorized clients that a tracker definition was created, changed or
    /// deleted, as a <c>trackerDefinitionUpdate</c> event carrying its id.
    /// </summary>
    Task BroadcastTrackerDefinitionUpdateAsync(Guid definitionId);

    /// <summary>
    /// Broadcast configuration change event to subscribers via ConfigHub
    /// </summary>
    Task BroadcastConfigChangeAsync(ConfigurationChangeEvent change);

    /// <summary>
    /// Broadcast notification created event to a specific user. This and the other notification
    /// broadcasts send the notification without its actions: one push reaches every connection of the
    /// user, each with its own credential, and the bridge's copy reaches clients the hub cannot see, so
    /// none can be served the actions only its credential can run. A client reads them from the
    /// notification list, which serves each credential its own (<see cref="Notifications.NotificationActionAccess"/>).
    /// </summary>
    /// <param name="userId">The user ID to broadcast to</param>
    /// <param name="notification">The notification that was created</param>
    Task BroadcastNotificationCreatedAsync(string userId, InAppNotificationDto notification);

    /// <summary>
    /// Broadcast notification archived event to a specific user, without its actions
    /// (<see cref="BroadcastNotificationCreatedAsync"/>)
    /// </summary>
    /// <param name="userId">The user ID to broadcast to</param>
    /// <param name="notification">The notification that was archived</param>
    /// <param name="archiveReason">The reason the notification was archived</param>
    Task BroadcastNotificationArchivedAsync(string userId, InAppNotificationDto notification, NotificationArchiveReason archiveReason);

    /// <summary>
    /// Broadcast notification updated event to a specific user, without its actions
    /// (<see cref="BroadcastNotificationCreatedAsync"/>)
    /// </summary>
    /// <param name="userId">The user ID to broadcast to</param>
    /// <param name="notification">The notification that was updated</param>
    Task BroadcastNotificationUpdatedAsync(string userId, InAppNotificationDto notification);

    /// <summary>
    /// Broadcast an alert engine event to the tenant's alert subscribers group only. Resolutions and
    /// acknowledgements go through <see cref="BroadcastAlertResolvedAsync"/> and
    /// <see cref="BroadcastAlertAcknowledgedAsync"/>, which also reach Home Assistant.
    /// </summary>
    /// <param name="hubEvent">The event to broadcast</param>
    /// <param name="payload">The event payload</param>
    Task BroadcastAlertEventAsync(HubEvent hubEvent, object payload);

    /// <summary>
    /// Broadcast <c>alert_resolved</c> to the tenant's alert subscribers and Home Assistant instances.
    /// </summary>
    Task BroadcastAlertResolvedAsync(AlertResolvedEvent resolved);

    /// <summary>
    /// Send <c>alert_resolved</c> only to the named Home Assistant instances (OAuth client ids), for
    /// an event that reached those instances alone.
    /// </summary>
    Task BroadcastAlertResolvedToHomeAssistantAsync(AlertResolvedEvent resolved, IReadOnlyCollection<string> instances);

    /// <summary>
    /// Broadcast <c>alert_acknowledged</c> to the tenant's alert subscribers and Home Assistant instances.
    /// </summary>
    Task BroadcastAlertAcknowledgedAsync(AlertAcknowledgedEvent acknowledged);

    /// <summary>
    /// Broadcast a device actuation intent to the tenant's authenticated DataHub clients.
    /// Registered push-mode devices (e.g. the Companion) act on it when it targets their kind;
    /// other clients ignore it. Tenant-scoped and authenticated (not the anonymous AlertHub).
    /// </summary>
    /// <param name="intent">The actuation intent to deliver.</param>
    Task BroadcastDeviceActionAsync(DeviceActionIntent intent);

    /// <summary>
    /// Send a device actuation intent to one subject's DataHub connections only, for a change
    /// that concerns that member alone, such as muting an excursion for themselves.
    /// </summary>
    /// <param name="subjectId">The subject whose registered devices should reconcile.</param>
    /// <param name="intent">The actuation intent to deliver.</param>
    Task BroadcastDeviceActionToSubjectAsync(Guid subjectId, DeviceActionIntent intent);

    /// <summary>
    /// Mirror an in-app notification to the connections of the subject that owns it. A device
    /// surfaces it only if it owns the notification (matches <see cref="DeviceNotificationMirror.UserId"/>);
    /// web clients ignore it. An alert that fires does NOT use this path (it goes via device_action). The notification
    /// goes without its actions (<see cref="BroadcastNotificationCreatedAsync"/>).
    /// </summary>
    /// <param name="mirror">The user-tagged notification to mirror.</param>
    Task BroadcastDeviceNotificationAsync(DeviceNotificationMirror mirror);

    /// <summary>
    /// Broadcast sync progress event to subscribers via ConfigHub
    /// </summary>
    Task BroadcastSyncProgressAsync(SyncProgressEvent progress);

    /// <summary>
    /// Broadcast <c>glucose_reading</c> to the tenant's Home Assistant instances that may read glucose.
    /// </summary>
    Task BroadcastHomeAssistantGlucoseAsync(GlucoseReadingEvent reading);
}

/// <summary>
/// Concrete implementation of <see cref="ISignalRBroadcastService"/> that routes broadcasts
/// to tenant-scoped groups across five hubs: <see cref="DataHub"/> (data and storage events),
/// <see cref="AlarmHub"/> (notifications and alarms), <see cref="ConfigHub"/> (configuration
/// changes and sync progress), <see cref="AlertHub"/> (alert engine events), and
/// <see cref="HomeAssistantHub"/> (glucose relay and alert event relay to HA instances).
/// </summary>
/// <remarks>
/// Group names are always prefixed with the tenant ID via <see cref="TenantAwareHub.FormatTenantGroup"/>
/// to prevent cross-tenant data leakage.
/// </remarks>
/// <seealso cref="ISignalRBroadcastService"/>
/// <seealso cref="DataHub"/>
/// <seealso cref="AlarmHub"/>
/// <seealso cref="ConfigHub"/>
/// <seealso cref="AlertHub"/>
/// <seealso cref="HomeAssistantHub"/>
public class SignalRBroadcastService : ISignalRBroadcastService
{
    private readonly IHubContext<DataHub> _dataHubContext;
    private readonly IHubContext<AlarmHub> _alarmHubContext;
    private readonly IHubContext<ConfigHub> _configHubContext;
    private readonly IHubContext<AlertHub> _alertHubContext;
    private readonly IHubContext<HomeAssistantHub> _homeAssistantHubContext;
    private readonly IHubContext<OverviewHub> _overviewHubContext;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly OverlayAlarmState _overlayAlarms;
    private readonly IOptions<JsonHubProtocolOptions> _hubProtocolOptions;
    private readonly ILogger<SignalRBroadcastService> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="SignalRBroadcastService"/>.
    /// </summary>
    /// <param name="dataHubContext">Hub context for <see cref="DataHub"/> — data updates and storage events.</param>
    /// <param name="alarmHubContext">Hub context for <see cref="AlarmHub"/> — notifications, alarms, and announcements.</param>
    /// <param name="configHubContext">Hub context for <see cref="ConfigHub"/> — configuration changes and sync progress.</param>
    /// <param name="alertHubContext">Hub context for <see cref="AlertHub"/> — alert engine dispatch, resolution, and acknowledgement events.</param>
    /// <param name="homeAssistantHubContext">Hub context for <see cref="HomeAssistantHub"/> — glucose relay and alert event relay to Home Assistant instances.</param>
    /// <param name="overviewHubContext">Hub context for <see cref="OverviewHub"/> — cross-tenant overview pings.</param>
    /// <param name="tenantAccessor">Provides the current tenant context for scoping group names.</param>
    /// <param name="overlayAlarms">Records each alarm and all-clear the web alarm overlay is sent.</param>
    /// <param name="hubProtocolOptions">The serializer the hubs write payloads with — see <see cref="WithWireIdentifier"/>.</param>
    /// <param name="logger">The logger instance.</param>
    public SignalRBroadcastService(
        IHubContext<DataHub> dataHubContext,
        IHubContext<AlarmHub> alarmHubContext,
        IHubContext<ConfigHub> configHubContext,
        IHubContext<AlertHub> alertHubContext,
        IHubContext<HomeAssistantHub> homeAssistantHubContext,
        IHubContext<OverviewHub> overviewHubContext,
        ITenantAccessor tenantAccessor,
        OverlayAlarmState overlayAlarms,
        IOptions<JsonHubProtocolOptions> hubProtocolOptions,
        ILogger<SignalRBroadcastService> logger
    )
    {
        _dataHubContext = dataHubContext;
        _alarmHubContext = alarmHubContext;
        _configHubContext = configHubContext;
        _alertHubContext = alertHubContext;
        _homeAssistantHubContext = homeAssistantHubContext;
        _overviewHubContext = overviewHubContext;
        _tenantAccessor = tenantAccessor;
        _overlayAlarms = overlayAlarms;
        _hubProtocolOptions = hubProtocolOptions;
        _logger = logger;
    }

    /// <summary>
    /// Gets the current tenant ID (as a string) from the tenant accessor, or throws if not resolved.
    /// Uses the immutable TenantId (GUID) instead of the mutable Slug to prevent
    /// cache poisoning if a tenant's slug is changed.
    /// </summary>
    private string GetTenantId()
    {
        var tenantId = _tenantAccessor.Context?.TenantId.ToString()
            ?? throw new InvalidOperationException(
                "Cannot broadcast: tenant context is not resolved. " +
                "SignalRBroadcastService must be called from a request with an active tenant context.");
        return tenantId;
    }

    /// <summary>
    /// Creates a tenant-scoped group name, consistent with the hub-side TenantAwareHub.TenantGroup method.
    /// </summary>
    private string TenantGroup(string groupName)
        => TenantAwareHub.FormatTenantGroup(GetTenantId(), groupName);

    /// <summary>Isolates one broadcast, for the reason in the remarks of <see cref="ISignalRBroadcastService"/>.</summary>
    private async Task IsolatedAsync(Func<Task> broadcast, string failure, params object?[] args)
    {
        try
        {
            await broadcast();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, failure, args);
        }
    }

    /// <inheritdoc />
    public async Task BroadcastDataUpdateAsync(object data)
    {
        await IsolatedAsync(async () =>
        {
            var group = TenantGroup(RealtimeGroups.Authorized);
            _logger.LogInformation(
                "Broadcasting data update to {Group}: {DataType}",
                group,
                data.GetType().Name
            );
            await _dataHubContext
                .Clients.Group(group)
                .SendEventAsync(HubEvent.DataUpdate, new[] { data });
            _logger.LogInformation("Data update broadcast completed successfully");
        }, "Error broadcasting data update");

        // Tenant-tagged ping to cross-tenant overview subscribers. Same "{tenantId}:" group
        // scheme but on OverviewHub, so no collision with DataHub groups. Minimal payload:
        // clients refetch the overview endpoint.
        await IsolatedAsync(async () =>
        {
            var tenantId = GetTenantId();
            await _overviewHubContext
                .Clients.Group(TenantAwareHub.FormatTenantGroup(tenantId, OverviewHub.GroupName))
                .SendEventAsync(HubEvent.OverviewUpdate, new object[] { new { tenantId } });
        }, "Error broadcasting overview update");
    }

    /// <inheritdoc />
    public Task BroadcastNotificationAsync(NotificationBase notification) =>
        IsolatedAsync(async () =>
        {
            _logger.LogDebug("Broadcasting notification: {Title}", notification.Title);
            await _alarmHubContext
                .Clients.Group(TenantGroup("alarm-subscribers"))
                .SendEventAsync(HubEvent.Notification, new[] { notification });
        }, "Error broadcasting notification");

    /// <inheritdoc />
    public Task BroadcastAnnouncementAsync(NotificationBase announcement) =>
        IsolatedAsync(async () =>
        {
            _logger.LogDebug("Broadcasting announcement: {Title}", announcement.Title);
            await _alarmHubContext
                .Clients.Group(TenantGroup("alarm-subscribers"))
                .SendEventAsync(HubEvent.Announcement, new[] { announcement });
        }, "Error broadcasting announcement");

    /// <inheritdoc />
    public Task BroadcastTreatmentAnnouncementAsync(NotificationBase announcement) =>
        IsolatedAsync(
            () => _alarmHubContext
                .Clients.Group(TenantGroup(RealtimeGroups.TreatmentAnnouncements))
                .SendEventAsync(HubEvent.TreatmentAnnouncement, new[] { announcement }),
            "Error broadcasting treatment announcement");

    /// <inheritdoc />
    public Task BroadcastAlarmAsync(NotificationBase alarm) =>
        IsolatedAsync(async () =>
        {
            _logger.LogDebug("Broadcasting alarm: {Title}", alarm.Title);
            _overlayAlarms.Raised(_tenantAccessor.TenantId, alarm);
            await _alarmHubContext
                .Clients.Group(TenantGroup("alarm-subscribers"))
                .SendEventAsync(HubEvent.Alarm, new[] { alarm });
        }, "Error broadcasting alarm");

    /// <inheritdoc />
    public Task BroadcastUrgentAlarmAsync(NotificationBase urgentAlarm) =>
        IsolatedAsync(async () =>
        {
            _logger.LogDebug("Broadcasting urgent alarm: {Title}", urgentAlarm.Title);
            _overlayAlarms.Raised(_tenantAccessor.TenantId, urgentAlarm);
            await _alarmHubContext
                .Clients.Group(TenantGroup("alarm-subscribers"))
                .SendEventAsync(HubEvent.UrgentAlarm, new[] { urgentAlarm });
        }, "Error broadcasting urgent alarm");

    /// <inheritdoc />
    public Task BroadcastClearAlarmAsync(NotificationBase clearAlarm, AlarmClearReach reach) =>
        IsolatedAsync(async () =>
        {
            _logger.LogDebug("Broadcasting clear alarm: {Title}", clearAlarm.Title);
            _overlayAlarms.Cleared(_tenantAccessor.TenantId, clearAlarm);
            await _alarmHubContext
                .Clients.Group(TenantGroup("alarm-subscribers"))
                .SendEventAsync(reach == AlarmClearReach.Every ? HubEvent.ClearAlarm : HubEvent.OverlayClearAlarm, new[] { clearAlarm });
        }, "Error broadcasting clear alarm");

    /// <inheritdoc />
    public Task BroadcastEngineAlarmAsync(HubEvent hubEvent, NotificationBase notify) =>
        IsolatedAsync(
            () => _alarmHubContext
                .Clients.Group(TenantGroup("alarm-subscribers"))
                .SendEventAsync(hubEvent, new[] { notify }),
            "Error broadcasting {EventName}", hubEvent);

    /// <inheritdoc />
    public Task BroadcastStorageCreateAsync(string collectionName, object data) =>
        IsolatedAsync(
            () => _dataHubContext
                .Clients.Group(TenantGroup(collectionName))
                .SendEventAsync(HubEvent.Create, new[] { WithWireDocument(data) }),
            "Error broadcasting storage create event for collection {Collection}", collectionName);

    /// <inheritdoc />
    public Task BroadcastStorageUpdateAsync(string collectionName, object data) =>
        IsolatedAsync(async () =>
        {
            _logger.LogDebug(
                "Broadcasting storage update event for collection {Collection}",
                collectionName
            );
            await _dataHubContext
                .Clients.Group(TenantGroup(collectionName))
                .SendEventAsync(HubEvent.Update, new[] { WithWireDocument(data) });
        }, "Error broadcasting storage update event for collection {Collection}", collectionName);

    /// <inheritdoc />
    public Task BroadcastStorageDeleteAsync(string collectionName, object data) =>
        IsolatedAsync(async () =>
        {
            _logger.LogDebug(
                "Broadcasting storage delete event for collection {Collection}",
                collectionName
            );
            await _dataHubContext
                .Clients.Group(TenantGroup(collectionName))
                .SendEventAsync(HubEvent.Delete, new[] { WithWireIdentifier(data) });
        }, "Error broadcasting storage delete event for collection {Collection}", collectionName);

    /// <summary>
    /// Resolves a <see cref="StorageDocumentEvent"/> against the payload serializer this hub sends
    /// with. Any other payload passes through.
    /// </summary>
    private object WithWireDocument(object data) =>
        data is StorageDocumentEvent document
            ? document.OnWire(_hubProtocolOptions.Value.PayloadSerializerOptions)
            : data;

    /// <summary>
    /// Resolves a <see cref="StorageDeleteEvent"/> against the payload serializer this hub sends with,
    /// which is the only serializer whose output a client ever sees. Any other payload passes through.
    /// </summary>
    private object WithWireIdentifier(object data)
    {
        if (data is not StorageDeleteEvent delete)
            return data;

        var resolved = delete.OnWire(_hubProtocolOptions.Value.PayloadSerializerOptions);

        if (resolved.Identifier is null)
            _logger.LogWarning(
                "Storage delete for {Collection} carries no identifier; no client can resolve it",
                resolved.ColName
            );

        return resolved;
    }

    /// <inheritdoc />
    public Task BroadcastTrackerUpdateAsync(TrackerRealtimeAction action, TrackerInstanceDto trackerInstance) =>
        IsolatedAsync(async () =>
        {
            _logger.LogInformation(
                "Broadcasting tracker update event: {Action}",
                action
            );
            var payload = new { action, instance = trackerInstance };
            await _dataHubContext
                .Clients.Group(TenantGroup(RealtimeGroups.Trackers))
                .SendEventAsync(HubEvent.TrackerUpdate, new[] { payload });
            _logger.LogDebug("Tracker update broadcast completed for action {Action}", action);
        }, "Error broadcasting tracker update event");

    /// <inheritdoc />
    public Task BroadcastTrackerDefinitionUpdateAsync(Guid definitionId) =>
        IsolatedAsync(
            () => _dataHubContext
                .Clients.Group(TenantGroup(RealtimeGroups.Trackers))
                .SendEventAsync(HubEvent.TrackerDefinitionUpdate, new object[] { new { definitionId } }),
            "Error broadcasting tracker definition update event");

    /// <inheritdoc />
    public Task BroadcastConfigChangeAsync(ConfigurationChangeEvent change) =>
        IsolatedAsync(async () =>
        {
            _logger.LogInformation(
                "Broadcasting config change for {ConnectorName}: {ChangeType}",
                change.ConnectorName,
                change.ChangeType
            );

            // Broadcast to tenant-scoped connector-specific group
            var connectorGroup = $"config:{change.ConnectorName.ToLowerInvariant()}";
            await _configHubContext
                .Clients.Group(TenantGroup(connectorGroup))
                .SendEventAsync(HubEvent.ConfigChanged, new[] { change });

            // Also broadcast to tenant-scoped "all" subscribers
            await _configHubContext
                .Clients.Group(TenantGroup("config:all"))
                .SendEventAsync(HubEvent.ConfigChanged, new[] { change });

            _logger.LogDebug("Config change broadcast completed for {ConnectorName}", change.ConnectorName);
        }, "Error broadcasting config change for {ConnectorName}", change.ConnectorName);

    /// <inheritdoc />
    public Task BroadcastNotificationCreatedAsync(string userId, InAppNotificationDto notification) =>
        IsolatedAsync(async () =>
        {
            var pushed = notification.WithoutActions();
            _logger.LogDebug(
                "Broadcasting notification created to user {UserId}: {NotificationId}",
                userId,
                pushed.Id
            );

            // Broadcast to tenant-scoped user-specific group for multi-user scenarios
            var kind = NotificationReadScopes.KindOf(pushed.Type);
            var userGroup = RealtimeGroups.ForNotifications(userId, kind);
            await _dataHubContext
                .Clients.Group(TenantGroup(userGroup))
                .SendEventAsync(HubEvent.NotificationCreated, new object[] { pushed });

            // The bridge's copy, naming the recipient. See RealtimeGroups.Relay.
            await _dataHubContext
                .Clients.Group(TenantGroup(RealtimeGroups.Relay))
                .SendEventAsync(
                    HubEvent.NotificationCreated,
                    new object[] { pushed, RealtimeGroups.NormalizeSubjectId(userId), kind });

            _logger.LogDebug("Notification created broadcast completed for user {UserId}", userId);
        }, "Error broadcasting notification created to user {UserId}", userId);

    /// <inheritdoc />
    public Task BroadcastNotificationArchivedAsync(string userId, InAppNotificationDto notification, NotificationArchiveReason archiveReason) =>
        IsolatedAsync(async () =>
        {
            var pushed = notification.WithoutActions();
            _logger.LogDebug(
                "Broadcasting notification archived to user {UserId}: {NotificationId}, reason: {Reason}",
                userId,
                pushed.Id,
                archiveReason
            );

            var kind = NotificationReadScopes.KindOf(pushed.Type);
            var userGroup = RealtimeGroups.ForNotifications(userId, kind);
            var payload = new { notification = pushed, archiveReason };

            // Broadcast to tenant-scoped user-specific group for multi-user scenarios
            await _dataHubContext
                .Clients.Group(TenantGroup(userGroup))
                .SendEventAsync(HubEvent.NotificationArchived, new object[] { payload });

            // The bridge's copy, naming the recipient. See RealtimeGroups.Relay.
            await _dataHubContext
                .Clients.Group(TenantGroup(RealtimeGroups.Relay))
                .SendEventAsync(
                    HubEvent.NotificationArchived,
                    new object[] { payload, RealtimeGroups.NormalizeSubjectId(userId), kind });

            _logger.LogDebug("Notification archived broadcast completed for user {UserId}", userId);
        }, "Error broadcasting notification archived to user {UserId}", userId);

    /// <inheritdoc />
    public Task BroadcastNotificationUpdatedAsync(string userId, InAppNotificationDto notification) =>
        IsolatedAsync(async () =>
        {
            var pushed = notification.WithoutActions();
            _logger.LogDebug(
                "Broadcasting notification updated to user {UserId}: {NotificationId}",
                userId,
                pushed.Id
            );

            var kind = NotificationReadScopes.KindOf(pushed.Type);
            var userGroup = RealtimeGroups.ForNotifications(userId, kind);

            // Broadcast to tenant-scoped user-specific group for multi-user scenarios
            await _dataHubContext
                .Clients.Group(TenantGroup(userGroup))
                .SendEventAsync(HubEvent.NotificationUpdated, new object[] { pushed });

            // The bridge's copy, naming the recipient. See RealtimeGroups.Relay.
            await _dataHubContext
                .Clients.Group(TenantGroup(RealtimeGroups.Relay))
                .SendEventAsync(
                    HubEvent.NotificationUpdated,
                    new object[] { pushed, RealtimeGroups.NormalizeSubjectId(userId), kind });

            _logger.LogDebug("Notification updated broadcast completed for user {UserId}", userId);
        }, "Error broadcasting notification updated to user {UserId}", userId);

    /// <inheritdoc />
    public Task BroadcastAlertEventAsync(HubEvent hubEvent, object payload) =>
        IsolatedAsync(async () =>
        {
            _logger.LogDebug("Broadcasting alert event {EventName}", hubEvent);
            await _alertHubContext
                .Clients.Group(TenantGroup("alert-subscribers"))
                .SendEventAsync(hubEvent, new[] { payload });
        }, "Error broadcasting alert event {EventName}", hubEvent);

    /// <inheritdoc />
    public Task BroadcastAlertResolvedAsync(AlertResolvedEvent resolved) =>
        BroadcastAlertEventWithHomeAssistantAsync(HubEvent.AlertResolved, resolved);

    /// <inheritdoc />
    public Task BroadcastAlertResolvedToHomeAssistantAsync(
        AlertResolvedEvent resolved, IReadOnlyCollection<string> instances) =>
        instances.Count == 0
            ? Task.CompletedTask
            : IsolatedAsync(
                () => _homeAssistantHubContext
                    .Clients.Groups([.. instances.Select(instance => TenantGroup($"ha:{instance}"))])
                    .SendEventAsync(HubEvent.AlertResolved, new object[] { resolved }),
                "Error relaying alert_resolved to {Count} HA instances", instances.Count);

    /// <inheritdoc />
    public Task BroadcastAlertAcknowledgedAsync(AlertAcknowledgedEvent acknowledged) =>
        BroadcastAlertEventWithHomeAssistantAsync(HubEvent.AlertAcknowledged, acknowledged);

    // alert_dispatch does not come through here: an instance receives it once, on its ha:{instance}
    // group, from HomeAssistantProvider, which also records the delivery.
    private async Task BroadcastAlertEventWithHomeAssistantAsync(HubEvent hubEvent, object payload)
    {
        await BroadcastAlertEventAsync(hubEvent, payload);

        await IsolatedAsync(
            () => _homeAssistantHubContext
                .Clients.Group(TenantGroup("ha-alerts"))
                .SendEventAsync(hubEvent, new[] { payload }),
            "Error relaying alert event {EventName} to HA", hubEvent);
    }

    /// <inheritdoc />
    public Task BroadcastDeviceActionAsync(DeviceActionIntent intent) =>
        IsolatedAsync(async () =>
        {
            _logger.LogDebug(
                "Broadcasting device_action {Intent} for excursion {ExcursionId} (kind {Kind})",
                intent.Intent, intent.ExcursionId, intent.TargetKind);

            await _dataHubContext
                .Clients.Group(TenantGroup(RealtimeGroups.Authorized))
                .SendEventAsync(HubEvent.DeviceAction, new object[] { intent });
        }, "Error broadcasting device_action for excursion {ExcursionId}", intent.ExcursionId);

    /// <inheritdoc />
    public Task BroadcastDeviceActionToSubjectAsync(Guid subjectId, DeviceActionIntent intent) =>
        IsolatedAsync(
            () => _dataHubContext
                .Clients.Group(TenantGroup(RealtimeGroups.ForSubject(subjectId)))
                .SendEventAsync(HubEvent.DeviceAction, new object[] { intent }),
            "Error sending device_action for excursion {ExcursionId} to subject {SubjectId}",
            intent.ExcursionId, subjectId);

    /// <inheritdoc />
    public Task BroadcastDeviceNotificationAsync(DeviceNotificationMirror mirror) =>
        IsolatedAsync(async () =>
        {
            var pushed = new DeviceNotificationMirror
            {
                UserId = mirror.UserId,
                Notification = mirror.Notification.WithoutActions(),
            };
            _logger.LogDebug(
                "Broadcasting device_notification mirror for user {UserId}: {NotificationId}",
                mirror.UserId, mirror.Notification.Id);

            // The mirror names the subject it belongs to, so it goes to that subject's group rather
            // than the tenant. A device is expected to filter to its owner, but relying on the
            // client to do so made the mirror readable by every other connection in the tenant.
            await _dataHubContext
                .Clients.Group(TenantGroup(RealtimeGroups.ForNotifications(mirror.UserId, NotificationReadScopes.KindOf(pushed.Notification.Type))))
                .SendEventAsync(HubEvent.DeviceNotification, new object[] { pushed });

            await _dataHubContext
                .Clients.Group(TenantGroup(RealtimeGroups.Relay))
                .SendEventAsync(HubEvent.DeviceNotification, new object[] { pushed });
        }, "Error broadcasting device_notification for user {UserId}", mirror.UserId);

    /// <inheritdoc />
    public Task BroadcastHomeAssistantGlucoseAsync(GlucoseReadingEvent reading) =>
        IsolatedAsync(async () =>
        {
            _logger.LogDebug("Broadcasting glucose_reading to HA subscribers");
            await _homeAssistantHubContext
                .Clients.Group(TenantGroup("ha-glucose"))
                .SendEventAsync(HubEvent.GlucoseReading, new object[] { reading });
        }, "Error broadcasting glucose_reading to HA");

    /// <inheritdoc />
    public Task BroadcastSyncProgressAsync(SyncProgressEvent progress) =>
        IsolatedAsync(async () =>
        {
            _logger.LogDebug(
                "Broadcasting sync progress for {ConnectorId}: {Phase}",
                progress.ConnectorId,
                progress.Phase
            );

            await _configHubContext
                .Clients.Group(TenantGroup("config:all"))
                .SendEventAsync(HubEvent.SyncProgress, [progress]);
        }, "Error broadcasting sync progress for {ConnectorId}", progress.ConnectorId);
}
