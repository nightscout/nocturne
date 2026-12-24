using System.Globalization;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Relay;

/// <summary>Removes the relay outage message when this server leaves Nocturne Relay.</summary>
public interface IRelayOutageNotices
{
    /// <summary>
    /// Clears a recorded outage and archives every outage message, without a "restored" one. Called
    /// after the registration is deleted, so that no check can begin an outage again.
    /// </summary>
    Task ClearAsync(CancellationToken ct);
}

/// <summary>
/// Tells the people who get an alert's fallback once when Nocturne Relay stops delivering and once
/// when it delivers again, in each tenant with an enabled rule that has a channel on the relay.
/// </summary>
/// <remarks>
/// The message is an in-app notification, which does not go through the relay, to the tenant's
/// owners, the members its in-app fallback channels name and the members its relay channels alert, and one
/// message to each other fallback channel (<see cref="IRelayNoticeOutbox"/>).
/// The outage is recorded on the registration (<see cref="IRelayRegistrationStore.TryBeginOutageAsync"/>),
/// so of all replicas only the one that records its start, and the one that clears it, sends. A
/// relay that is not reachable counts as an outage only after <see cref="NoticeAfter"/>, so that a
/// restart or a short drop does not send a pair of messages; a registration that is disconnected
/// clears the outage and removes its message without a "restored" one. An outage that began on
/// failed sends ends only when a send arrives or the socket opens again, not when the hold runs out
/// (<see cref="RelayHealth.RetryingAfterFailedSends"/>).
/// </remarks>
public class RelayOutageNoticeJob(
    IServiceProvider serviceProvider,
    RelayHealthService health,
    IRelayRegistrationStore registrations,
    ActiveTenantSnapshot activeTenants,
    TimeProvider time,
    ILogger<RelayOutageNoticeJob> logger) : IScheduledJob, IRelayOutageNotices
{
    internal const string JobName = "relay-outage";

    internal const string AuditEndpoint = "service:relay-outage";

    public const string Source = "nocturne-relay-outage";

    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

    /// <summary>How long the relay is not reachable before the people are told.</summary>
    internal static readonly TimeSpan NoticeAfter = TimeSpan.FromMinutes(2);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.Platform;

    /// <summary>
    /// Whether this process's last check saw the server connected. Its first check after a disconnect
    /// archives every outage message, which also removes one that a check on this process sent while
    /// another process disconnected.
    /// </summary>
    private bool _sawConnected;

    /// <summary>
    /// Whether this process knows that each tenant's fallback channels have their message of the outage that
    /// goes on. The process that recorded the outage can stop, or fail to reach a tenant, before it queued them.
    /// </summary>
    private bool _queued;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        await CheckAsync(ct);
        return JobOutcome.Resume(null, run.StartedAt + CheckInterval);
    }

    internal async Task CheckAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var current = await health.CurrentAsync(ct);
        if (current.State == RelayHealthState.NotConnected)
        {
            var ended = await registrations.TryEndOutageAsync(ct);
            if (ended is not null || _sawConnected)
                await NotifyAsync(OutageEvent.Cleared, ended ?? now, current, ct);
            _sawConnected = false;
            return;
        }

        _sawConnected = true;

        if (!current.Delivers)
        {
            var since = current.DownSince ?? now;
            var held = current.Hold != RelayHold.NotReachable || now - since >= NoticeAfter;
            if (!held || !current.AnyRelayed)
                return;
            if (await registrations.TryBeginOutageAsync(now, ct))
                _queued = await NotifyAsync(OutageEvent.Down, since, current, ct, now);
            else if (!_queued && (await registrations.ReadSummaryAsync(ct)).OutageSince is { } recorded)
                _queued = await NotifyAsync(OutageEvent.StillDown, since, current, ct, recorded);
            return;
        }

        _queued = false;
        if (!current.RetryingAfterFailedSends && await registrations.TryEndOutageAsync(ct) is { } endedOutage)
        {
            await NotifyAsync(OutageEvent.Restored, endedOutage, current, ct);
        }
    }

    /// <remarks>
    /// A failure is logged and does not stop the disconnect: the first check of each process after it
    /// archives the messages again.
    /// </remarks>
    public async Task ClearAsync(CancellationToken ct)
    {
        try
        {
            var since = await registrations.TryEndOutageAsync(ct);
            await NotifyAsync(OutageEvent.Cleared, since ?? time.GetUtcNow(), RelayHealth.NotConnected, ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogError(ex, "Could not clear the relay outage message on disconnect");
        }
    }

    private enum OutageEvent
    {
        Down,
        /// <summary>The outage was recorded before: only what its fallback channels are still owed is sent.</summary>
        StillDown,
        Restored,
        /// <summary>The registration was disconnected: the outage message is removed and no other sent.</summary>
        Cleared,
    }

    /// <param name="outage">What happened.</param>
    /// <param name="since">When the relay stopped.</param>
    /// <param name="current">Its health now.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="outageAt">When the outage was recorded, for one that goes on.</param>
    /// <returns>Whether every tenant was reached.</returns>
    private async Task<bool> NotifyAsync(
        OutageEvent outage, DateTimeOffset since, RelayHealth current, CancellationToken ct, DateTimeOffset outageAt = default)
    {
        var all = true;
        foreach (var tenant in await activeTenants.GetAsync(ct))
        {
            try
            {
                await using var scope = TenantJobScope.Open(
                    serviceProvider,
                    new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, true, IsDemo: false),
                    AuditEndpoint);
                await NotifyTenantAsync(scope.ServiceProvider, tenant.Id, outage, since, outageAt, current, ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex, "Could not send the relay outage message to tenant {TenantId}", tenant.Id);
                all = false;
            }
        }

        return all;
    }

    private async Task NotifyTenantAsync(
        IServiceProvider services, Guid tenantId, OutageEvent outage, DateTimeOffset since, DateTimeOffset outageAt, RelayHealth current,
        CancellationToken ct)
    {
        var notifications = services.GetRequiredService<IInAppNotificationService>();
        var stopped = outage is OutageEvent.Down or OutageEvent.StillDown;
        if (!stopped)
        {
            var repository = services.GetRequiredService<IInAppNotificationRepository>();
            foreach (var down in (await repository.GetEveryonesActiveBySourceAsync(Source, ct))
                         .Where(n => n.Type == InAppNotificationType.SystemRelayOutage.ToWireString()))
                await notifications.ArchiveNotificationAsync(down.Id, NotificationArchiveReason.Superseded, down.UserId, ct);
            await services.GetRequiredService<IRelayNoticeOutbox>().EndedAsync(outage == OutageEvent.Restored, ct);
            if (outage == OutageEvent.Cleared)
                return;
        }

        var rules = await services.GetRequiredService<IAlertRepository>().GetRulesAsync(ct);
        if (!rules.Any(r => r.IsEnabled && r.Channels.Any(c => current.IsRelayed(c.ChannelType))))
            return;

        if (stopped)
            await services.GetRequiredService<IRelayNoticeOutbox>().StoppedAsync(outageAt, since, current, ct);
        if (outage == OutageEvent.StillDown)
            return;

        var owners = await services.GetRequiredService<Core.Contracts.Identity.ITenantOwnerResolver>()
            .GetOwnerSubjectIdsAsync(tenantId, ct);
        var fallback = await services.GetRequiredService<IRelayFallbackChannels>().ChannelsAsync(tenantId, ct);
        var relayedRecipients = rules
            .SelectMany(r => r.Channels)
            .Where(c => current.IsRelayed(c.ChannelType) && c.RecipientSubjectId is not null)
            .Select(c => c.RecipientSubjectId!.Value.ToString());
        var recipients = owners
            .Concat(fallback
                .Where(c => c.ChannelType == ChannelType.InApp && Guid.TryParse(c.Destination, out _))
                .Select(c => c.Destination))
            .Concat(relayedRecipients)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var restored = outage == OutageEvent.Restored;
        var sourceId = since.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var metadata = new Dictionary<string, object>
        {
            ["Restored"] = restored,
            ["Since"] = since.ToString("O", CultureInfo.InvariantCulture),
            ["Hold"] = EnumWireNames<RelayHold>.Of(restored ? RelayHold.None : current.Hold),
            ["Channels"] = fallback
                .Where(c => !current.IsRelayed(c.ChannelType))
                .Select(c => EnumWireNames<ChannelType>.Of(c.ChannelType))
                .Distinct()
                .ToList(),
        };

        foreach (var userId in recipients)
        {
            await notifications.CreateNotificationAsync(
                userId: userId,
                type: InAppNotificationType.SystemRelayOutage,
                title: (restored ? NotificationLabel.RelayRestored : NotificationLabel.RelayDown).ToWireString(),
                urgency: restored ? NotificationUrgency.Info : NotificationUrgency.Urgent,
                sourceId: sourceId,
                metadata: metadata,
                cancellationToken: ct);
        }

        logger.LogInformation(
            "Sent the relay {Event} message to {Count} people of tenant {TenantId}",
            restored ? "restored" : "outage", recipients.Count, tenantId);
    }
}
