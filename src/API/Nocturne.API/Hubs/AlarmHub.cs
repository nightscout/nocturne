using Microsoft.AspNetCore.SignalR;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Hubs;

/// <summary>
/// SignalR hub for alarm notifications, replacing socket.io alarm namespace
/// </summary>
// The handshake is anonymous because clients authenticate in-band, after negotiate: a client that
// can only present its credential once the connection is up would otherwise be refused before it
// could. The hub endpoint is internet-reachable (the cloud gateway publishes /hubs/**), so
// authorization happens per method in HubAuthorizationFilter, not at the handshake.
[Microsoft.AspNetCore.Authorization.AllowAnonymous]
public class AlarmHub : TenantAwareHub
{
    private readonly ILogger<AlarmHub> _logger;
    private readonly IHubTokenAuthorizer _tokenAuthorizer;
    private readonly IAlarmAckHandler _ackHandler;
    private readonly IEngineAlarmRelay _alarmRelay;
    private readonly OverlayAlarmState _overlayAlarms;

    public AlarmHub(
        ILogger<AlarmHub> logger,
        IHubTokenAuthorizer tokenAuthorizer,
        IAlarmAckHandler ackHandler,
        IEngineAlarmRelay alarmRelay,
        OverlayAlarmState overlayAlarms)
    {
        _logger = logger;
        _tokenAuthorizer = tokenAuthorizer;
        _ackHandler = ackHandler;
        _alarmRelay = alarmRelay;
        _overlayAlarms = overlayAlarms;
    }

    /// <summary>
    /// Subscribe to alarm notifications (replaces socket.io 'subscribe' event). Legacy alarms carry
    /// the glucose reading that triggered them, so glucose read is the gate.
    /// </summary>
    /// <param name="authData">Authorization data containing secret and JWT token</param>
    /// <returns>Subscription result</returns>
    [HubAuthenticationMethod]
    [HubTenantGroup]
    public async Task<object> Subscribe(AlarmSubscribeRequest authData)
    {
        try
        {
            _logger.LogInformation(
                "Client {ConnectionId} subscribing to alarms",
                Context.ConnectionId
            );

            // A connection that presented a credential on the HTTP upgrade is already authenticated
            // and scoped; otherwise authenticate from the in-band payload. Both credential shapes go
            // through IHubTokenAuthorizer so the tenant pin and scope check match DataHub's.
            var authorization = HubAuthorizationState.Resolve(Context);

            if (authorization is null && !string.IsNullOrEmpty(authData.JwtToken))
            {
                authorization = await _tokenAuthorizer.AuthorizeTokenAsync(
                    authData.JwtToken,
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

            // The group carries the tenant's alarms, announcements and notifications, not one data
            // category, so a share-style grant is refused here as it is on DataHub's tenant groups.
            // [HubTenantGroup] declares that requirement; HubAuthorizationFilter cannot enforce it on
            // an authentication entry point, because the credential arrives in this invocation.
            if (authorization is null
                || !authorization.CanJoinTenantRelay
                || !authorization.Satisfies(Scope.GlucoseRead))
            {
                _logger.LogWarning(
                    "Client {ConnectionId} alarm subscription failed - unauthorized",
                    Context.ConnectionId
                );
                return new { read = false, success = false };
            }

            HubAuthorizationState.Grant(Context, authorization);

            // Add connection to tenant-scoped alarm subscribers group
            await Groups.AddToGroupAsync(
                Context.ConnectionId,
                TenantGroup("alarm-subscribers")
            );
            if (authorization.MayReceiveCategory(RealtimeCategories.Treatments))
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, TenantGroup(RealtimeGroups.TreatmentAnnouncements));
            }

            _logger.LogInformation(
                "Client {ConnectionId} subscribed to alarms successfully",
                Context.ConnectionId
            );

            await ReplayHighestAlarmAsync();

            return new { read = true, success = true };
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogError(
                ex,
                "Error during alarm subscription for client {ConnectionId}",
                Context.ConnectionId
            );
            return new
            {
                read = false,
                success = false,
                error = "Subscription failed",
            };
        }
    }

    /// <summary>
    /// Acknowledge alarms from clients (replaces socket.io 'ack' event), through
    /// <see cref="IAlarmAckHandler"/>.
    /// </summary>
    /// <param name="level">Alarm level to acknowledge</param>
    /// <param name="group">Alarm group to acknowledge</param>
    /// <param name="silenceTime">Time to silence alarm in milliseconds</param>
    [HubScope(Scope.AlertsAcknowledge)]
    public Task Ack(int level, string? group, int silenceTime) => AckAsync(level, group, silenceTime, actingFor: null);

    /// <summary>
    /// Acknowledge an alarm for a Socket.IO <c>/alarm</c> subscriber, which the bridge relays on its
    /// own connection after checking the subscriber may silence alarms. The alarm's timeline names
    /// <paramref name="subscriber"/>, not the bridge.
    /// </summary>
    /// <remarks>
    /// Only the bridge's instance key is trusted to name someone else: from any other connection
    /// <paramref name="subscriber"/> is ignored and the ack is the connection's own, as through
    /// <see cref="Ack"/>.
    /// </remarks>
    /// <param name="level">Alarm level to acknowledge</param>
    /// <param name="group">Alarm group to acknowledge</param>
    /// <param name="silenceTime">Time to silence alarm in milliseconds</param>
    /// <param name="subscriber">Who the bridge acknowledges for, from the subscriber's admission.</param>
    /// <exception cref="HubException">The bridge named no subscriber.</exception>
    [HubScope(Scope.AlertsAcknowledge)]
    public Task AckFor(int level, string? group, int silenceTime, AlarmAckSubscriber? subscriber)
    {
        if (HubAuthorizationState.Resolve(Context) is { IsInfrastructure: true })
        {
            return subscriber is null
                ? throw new HubException("AckFor needs the subscriber the ack is relayed for.")
                : AckAsync(level, group, silenceTime, subscriber.Actor());
        }

        _logger.LogWarning(
            "Client {ConnectionId} named a subscriber to acknowledge for without the instance key; acknowledging as itself",
            Context.ConnectionId);
        return AckAsync(level, group, silenceTime, actingFor: null);
    }

    private async Task AckAsync(int level, string? group, int silenceTime, AlertActor? actingFor)
    {
        try
        {
            _logger.LogInformation(
                "Alarm ack received: level={Level}, group={Group}, silenceTime={SilenceTime}",
                level,
                LogText.Sanitize(group),
                silenceTime
            );

            var ackResult = await _ackHandler.AckAsync(level, group, silenceTime, actingFor, Context.ConnectionAborted);

            if (ackResult.Success)
            {
                _logger.LogInformation(
                    "Successfully acknowledged alarm via SignalR - level: {Level}, group: {Group}",
                    level,
                    LogText.Sanitize(group)
                );

                // Send acknowledgment confirmation back to the client
                await Clients.Caller.SendEventAsync(
                    HubEvent.AckConfirm,
                    [new
                    {
                        success = true,
                        level = level,
                        group = group,
                        silenceTime = silenceTime,
                        message = ackResult.Message,
                        timestamp = ackResult.Timestamp,
                    }]
                );

                // Broadcast to all tenant alarm subscribers that this alarm was acknowledged
                await Clients
                    .Group(TenantGroup("alarm-subscribers"))
                    .SendEventAsync(
                        HubEvent.AlarmAck,
                        [new
                        {
                            level = level,
                            group = group,
                            silenceTime = silenceTime,
                            timestamp = ackResult.Timestamp,
                        }]
                    );
            }
            else
            {
                _logger.LogWarning(
                    "Failed to acknowledge alarm via SignalR - level: {Level}, group: {Group}, error: {Error}",
                    level,
                    LogText.Sanitize(group),
                    LogText.Sanitize(ackResult.Message)
                );

                // Send error response back to the client
                await Clients.Caller.SendEventAsync(
                    HubEvent.AckConfirm,
                    [new
                    {
                        success = false,
                        level = level,
                        group = group,
                        message = ackResult.Message,
                        timestamp = ackResult.Timestamp,
                    }]
                );
            }
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogError(ex, "Error processing alarm acknowledgment");

            // Send error response back to the client
            await Clients.Caller.SendEventAsync(
                HubEvent.AckConfirm,
                [new
                {
                    success = false,
                    level = level,
                    group = group,
                    message = "Internal error processing acknowledgment",
                    timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                }]
            );
        }
    }

    /// <summary>
    /// Sends the caller the alarm still sounding, as the HA hub replays failed deliveries: the engine
    /// raises an excursion once, so a subscriber that connects after it opened would never hear it.
    /// </summary>
    private async Task ReplayHighestAlarmAsync()
    {
        try
        {
            if (await _alarmRelay.HighestAlarmingAsync(Context.ConnectionAborted) is { } alarm)
            {
                await Clients.Caller.SendEventAsync(alarm.Event, [alarm.Notify], Context.ConnectionAborted);
            }
        }
        catch (OperationCanceledException) when (Context.ConnectionAborted.IsCancellationRequested)
        {
            _logger.LogDebug("Replay of the sounding alarm to {ConnectionId} cancelled", Context.ConnectionId);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogError(ex, "Failed to replay the sounding alarm to {ConnectionId}", Context.ConnectionId);
        }
    }

    /// <summary>
    /// The notify of the alarm still sounding, or null. The bridge asks for it each time a Socket.IO
    /// client subscribes to <c>/alarm</c>, since that client joins after the bridge's own subscribe
    /// replayed it into an empty room.
    /// </summary>
    [HubScope(Scope.GlucoseRead)]
    public async Task<NotificationBase?> CurrentAlarm()
    {
        if (HubAuthorizationState.Resolve(Context) is not { IsInfrastructure: true })
        {
            throw new HubException("CurrentAlarm requires the instance key.");
        }

        return (await _alarmRelay.HighestAlarmingAsync(Context.ConnectionAborted))?.Notify;
    }

    /// <summary>
    /// The v2 alarms still sounding, and whether the web alarm overlay was cleared last. The bridge asks for it when a
    /// client connects and when its own connection opens, since either can have missed an alarm or the all-clear.
    /// </summary>
    /// <remarks>
    /// Asked rather than sent by <see cref="ReplayHighestAlarmAsync"/>: the bridge must weigh the answer against the
    /// alarms and all-clears that come meanwhile, and asks for clients that connect later too.
    /// </remarks>
    [HubScope(Scope.GlucoseRead)]
    public OverlayAlarms OverlayAlarms()
    {
        if (HubAuthorizationState.Resolve(Context) is not { IsInfrastructure: true, TenantId: var tenantId })
        {
            throw new HubException("OverlayAlarms requires the instance key.");
        }

        return _overlayAlarms.Current(tenantId);
    }

    public override async Task OnConnectedAsync()
    {
        // base.OnConnectedAsync() validates tenant context from the HTTP upgrade handshake
        await base.OnConnectedAsync();
        _logger.LogInformation(
            "Client {ConnectionId} connected to AlarmHub for tenant {TenantSlug}",
            Context.ConnectionId,
            TenantContext?.Slug
        );
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        _logger.LogInformation(
            "Client {ConnectionId} disconnected from AlarmHub",
            Context.ConnectionId
        );
        await base.OnDisconnectedAsync(exception);
    }
}

/// <summary>
/// The Socket.IO subscriber the bridge acknowledges an alarm for (<see cref="AlarmHub.AckFor"/>), as
/// its realtime admission named it.
/// </summary>
public class AlarmAckSubscriber
{
    /// <summary>The member the subscriber's credential belongs to, if any.</summary>
    public Guid? SubjectId { get; set; }

    /// <summary>The OAuth grant the subscriber's credential authenticates under, if any.</summary>
    public Guid? GrantId { get; set; }

    /// <summary>
    /// The actor the alarm's timeline records: the member (through their grant), else the app, else
    /// a Nightscout client whose credential names neither.
    /// </summary>
    internal AlertActor Actor() => (SubjectId, GrantId) switch
    {
        ({ } subject, var grant) => new(AlertActorKind.Member, subject, GrantId: grant),
        (null, { } grant) => new(AlertActorKind.App, grant),
        _ => new(AlertActorKind.NightscoutClient, null),
    };
}

/// <summary>
/// Alarm subscription request model
/// </summary>
public class AlarmSubscribeRequest
{
    public string? Secret { get; set; }
    public string? JwtToken { get; set; }
}
