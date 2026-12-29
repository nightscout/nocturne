using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Nocturne.Core.Models;
using Nocturne.API.Extensions;
using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Hubs;

/// <summary>
/// SignalR hub for real-time data updates, replacing socket.io main data connection
/// </summary>
// The handshake is anonymous because clients authenticate in-band, after negotiate: a client that
// can only present its credential once the connection is up would otherwise be refused before it
// could. The hub endpoint is internet-reachable (the cloud gateway publishes /hubs/**), so
// authorization happens per method in HubAuthorizationFilter, not at the handshake.
[AllowAnonymous]
public class DataHub : TenantAwareHub
{
    private readonly ILogger<DataHub> _logger;
    private readonly IHubTokenAuthorizer _tokenAuthorizer;
    private readonly ClientDeviceConnections _deviceConnections;

    private const string DeviceGrantItemKey = "device_grant_id";

    /// <summary>
    /// One uploader's 48 hours at a 5-minute cadence (576 statuses) with slack. The read is newest
    /// first, so with several uploaders the oldest part of the window is cut.
    /// </summary>
    private const int RetroDeviceStatusLimit = 600;

    public DataHub(
        ILogger<DataHub> logger, IHubTokenAuthorizer tokenAuthorizer, ClientDeviceConnections deviceConnections)
    {
        _logger = logger;
        _tokenAuthorizer = tokenAuthorizer;
        _deviceConnections = deviceConnections;
    }

    /// <summary>
    /// Client authorization method (replaces socket.io 'authorize' event). Joins the tenant-scoped
    /// authorized group, which receives the tenant's live data broadcasts, and records the
    /// connection's credential for every subsequent hub method.
    /// </summary>
    /// <param name="authData">Authorization data containing client info, secret, token, and history</param>
    /// <returns>Authorization result</returns>
    [HubAuthenticationMethod]
    [HubTenantGroup]
    public async Task<object> Authorize(AuthorizeRequest authData)
    {
        try
        {
            _logger.LogInformation(
                "Client {ConnectionId} requesting authorization",
                Context.ConnectionId
            );

            // A connection that presented a credential on the HTTP upgrade is already authenticated
            // and scoped; otherwise authenticate from the in-band payload.
            var authorization = HubAuthorizationState.Resolve(Context);

            if (authorization is null && !string.IsNullOrEmpty(authData.Token))
            {
                // OAuth JWT (validated + tenant-pinned + scope-checked) or legacy opaque access
                // token. Glucose read is the gate: the authorized group receives the tenant's live
                // data broadcasts.
                authorization = await _tokenAuthorizer.AuthorizeTokenAsync(
                    authData.Token,
                    TenantContext?.TenantId,
                    Scope.GlucoseRead
                );
            }
            else if (authorization is null && !string.IsNullOrEmpty(authData.Secret))
            {
                authorization = _tokenAuthorizer.AuthorizeInstanceKey(
                    authData.Secret,
                    TenantContext?.TenantId
                );
            }

            if (authorization is null || !authorization.Satisfies(Scope.GlucoseRead))
            {
                _logger.LogWarning(
                    "Client {ConnectionId} authorization failed",
                    Context.ConnectionId
                );
                return new
                {
                    read = false,
                    write = false,
                    success = false,
                };
            }

            HubAuthorizationState.Grant(Context, authorization);

            // The tenant-wide groups carry more than the glucose read this method gates on —
            // device action intents, arbitrary dataUpdate payloads — so only a
            // credential that belongs to the tenant joins them. [HubTenantGroup] declares that
            // requirement; HubAuthorizationFilter cannot enforce it on an authentication entry
            // point, because the credential arrives in this invocation, so the check is here. A
            // guest is not refused outright: it still authorizes, and joins nothing tenant-wide,
            // reaching the categories it was shared through Subscribe.
            if (authorization.CanJoinTenantRelay)
            {
                await Groups.AddToGroupAsync(
                    Context.ConnectionId, TenantGroup(RealtimeGroups.Authorized));

                if (authorization.MayReceiveTrackers)
                {
                    await Groups.AddToGroupAsync(
                        Context.ConnectionId, TenantGroup(RealtimeGroups.Trackers));
                }

                if (authorization.Source?.GrantId is { } grantId)
                {
                    Context.Items[DeviceGrantItemKey] = grantId;
                    _deviceConnections.Add(authorization.TenantId, grantId, Context.ConnectionId);

                    // A connection can end while this runs, and OnDisconnectedAsync then had nothing to remove.
                    if (Context.ConnectionAborted.IsCancellationRequested)
                        _deviceConnections.Remove(authorization.TenantId, grantId, Context.ConnectionId);
                }

                // Per-subject payloads (in-app notifications, device notification mirrors) go to the
                // owning subject's group, so one member's notifications never reach another's client.
                if (authorization.OwnSubjectId is { } subjectId)
                {
                    await Groups.AddToGroupAsync(
                        Context.ConnectionId, TenantGroup(RealtimeGroups.ForSubject(subjectId)));
                    foreach (var kind in authorization.NotificationKinds)
                    {
                        await Groups.AddToGroupAsync(
                            Context.ConnectionId,
                            TenantGroup(RealtimeGroups.ForNotifications(subjectId.ToString(), kind)));
                    }
                }

                // The bridge consumes no payload itself; it relays every subject's to its own
                // clients, so it takes the tenant-wide copy of the per-subject broadcasts.
                if (authorization.IsInfrastructure)
                {
                    await Groups.AddToGroupAsync(
                        Context.ConnectionId, TenantGroup(RealtimeGroups.Relay));
                }

                var httpContext = Context.GetHttpContext();
                if (httpContext?.IsSuperuser() == true)
                {
                    await Groups.AddToGroupAsync(
                        Context.ConnectionId, TenantGroup(RealtimeGroups.Admin));
                    _logger.LogDebug(
                        "Client {ConnectionId} added to admin group",
                        Context.ConnectionId
                    );
                }
            }

            _logger.LogInformation(
                "Client {ConnectionId} authorized successfully ({Kind})",
                Context.ConnectionId,
                authorization.Kind
            );

            return new
            {
                read = true,
                write = authorization.Satisfies(Scope.GlucoseReadWrite),
                success = true,
            };
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogError(
                ex,
                "Error during authorization for client {ConnectionId}",
                Context.ConnectionId
            );
            return new
            {
                read = false,
                write = false,
                success = false,
                error = "Authorization failed",
            };
        }
    }

    /// <summary>
    /// Request retro data load (replaces socket.io 'loadRetro' event). Each collection in the
    /// response is gated on its own read scope, so a narrowly-scoped credential receives only the
    /// categories it holds.
    /// </summary>
    /// <param name="request">Retro load request containing loadedMills timestamp</param>
    [HubScope(Scope.GlucoseRead)]
    public async Task LoadRetro(RetroLoadRequest request)
    {
        try
        {
            _logger.LogInformation(
                "Client {ConnectionId} requesting retro data load from {LoadedMills}",
                Context.ConnectionId,
                request.LoadedMills
            );

            // Get services from DI container
            var serviceProvider = Context.GetHttpContext()?.RequestServices;
            var entryService = serviceProvider?.GetService<IEntryService>();
            var treatmentService = serviceProvider?.GetService<ITreatmentService>();
            var deviceStatusService = serviceProvider?.GetService<IDeviceStatusService>();

            if (entryService == null || treatmentService == null || deviceStatusService == null)
            {
                _logger.LogWarning("Required services not available for retro data loading");
                await Clients.Caller.SendEventAsync(
                    HubEvent.RetroUpdate,
                    [new
                    {
                        error = "Services unavailable",
                        timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    }]
                );
                return;
            }

            // Calculate time range for retro data (typically last 24-48 hours from loadedMills)
            var endTime = request.LoadedMills;
            var startTime = endTime - (48 * 60 * 60 * 1000); // 48 hours before

            var window = $"{{\"mills\": {{\"$gte\": {startTime}, \"$lt\": {endTime}}}}}";

            var authorization = HubAuthorizationState.Resolve(Context)!;

            // Load retro data from multiple collections. The glucose gate is the method's declared
            // scope; treatments and device status answer to their own.
            var entries = await entryService.GetEntriesAsync(
                find: window,
                count: 1000
            );

            IEnumerable<Core.Models.Treatment> treatments = [];
            if (authorization.Satisfies(Scope.TreatmentsRead))
            {
                treatments = await treatmentService.GetTreatmentsAsync(
                    find: window,
                    count: 1000
                );
            }

            IEnumerable<Core.Models.DeviceStatus> deviceStatuses = [];
            if (authorization.Satisfies(Scope.DevicesRead))
            {
                deviceStatuses = await deviceStatusService.GetDeviceStatusesAsync(
                    FindQuery.ParseDeviceStatus(window),
                    count: RetroDeviceStatusLimit,
                    skip: 0,
                    cancellationToken: default
                );
                foreach (var status in deviceStatuses)
                    status.LoadUploaderBattery();
            }

            var retroData = new
            {
                entries = entries.ToArray(),
                treatments = treatments.ToArray(),
                devicestatus = deviceStatuses.ToArray(),
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                range = new { start = startTime, end = endTime },
            };

            // Send retro data to the requesting client
            await Clients.Caller.SendEventAsync(HubEvent.RetroUpdate, [retroData]);

            _logger.LogDebug(
                "Sent retro data to client {ConnectionId}: {EntryCount} entries, {TreatmentCount} treatments, {DeviceStatusCount} device statuses",
                Context.ConnectionId,
                entries.Count(),
                treatments.Count(),
                deviceStatuses.Count()
            );
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogError(
                ex,
                "Error loading retro data for client {ConnectionId}",
                Context.ConnectionId
            );

            await Clients.Caller.SendEventAsync(
                HubEvent.RetroUpdate,
                [new
                {
                    error = "Failed to load retro data",
                    timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                }]
            );
        }
    }

    /// <summary>
    /// Subscribe to storage collections (replaces socket.io '/storage' namespace 'subscribe' event).
    /// Each collection is joined only when <see cref="HubAuthorization.MayReceiveCategory"/> allows
    /// it, so the returned list may be narrower than the one requested.
    /// </summary>
    /// <param name="request">Storage subscription request</param>
    /// <returns>Subscription result</returns>
    public async Task<object> Subscribe(StorageSubscribeRequest request)
    {
        try
        {
            var collections = request.Collections ?? RealtimeCategories.All;
            var authorization = HubAuthorizationState.Resolve(Context)!;
            var subscribed = new List<string>();

            foreach (var collection in collections)
            {
                if (!authorization.MayReceiveCategory(collection))
                {
                    _logger.LogDebug(
                        "Client {ConnectionId} may not receive collection {Collection}",
                        Context.ConnectionId,
                        collection
                    );
                    continue;
                }

                await Groups.AddToGroupAsync(Context.ConnectionId, TenantGroup(collection));
                subscribed.Add(collection);
                _logger.LogDebug(
                    "Client {ConnectionId} subscribed to collection {Collection}",
                    Context.ConnectionId,
                    collection
                );
            }

            return new { success = true, collections = subscribed };
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogError(
                ex,
                "Error in storage subscription for client {ConnectionId}",
                Context.ConnectionId
            );
            return new { success = false, message = "Subscription failed" };
        }
    }

    public override async Task OnConnectedAsync()
    {
        // base.OnConnectedAsync() validates tenant context from the HTTP upgrade handshake
        await base.OnConnectedAsync();
        _logger.LogInformation(
            "Client {ConnectionId} connected to DataHub for tenant {TenantSlug}",
            Context.ConnectionId,
            TenantContext?.Slug
        );
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        _logger.LogInformation(
            "Client {ConnectionId} disconnected from DataHub",
            Context.ConnectionId
        );
        if (Context.Items.TryGetValue(DeviceGrantItemKey, out var value)
            && value is Guid grantId
            && HubAuthorizationState.Granted(Context) is { } authorization)
        {
            _deviceConnections.Remove(authorization.TenantId, grantId, Context.ConnectionId);
        }

        await base.OnDisconnectedAsync(exception);
    }
}

/// <summary>
/// Authorization request model (replaces socket.io authorize event data)
/// </summary>
public class AuthorizeRequest
{
    public string? Client { get; set; }
    public string? Secret { get; set; }
    public string? Token { get; set; }
    public int History { get; set; }
}

/// <summary>
/// Retro load request model
/// </summary>
public class RetroLoadRequest
{
    public long LoadedMills { get; set; }
}

/// <summary>
/// Storage subscription request model (replaces socket.io storage namespace subscribe event data)
/// </summary>
public class StorageSubscribeRequest
{
    public string[]? Collections { get; set; }
    public string? AccessToken { get; set; }
}
