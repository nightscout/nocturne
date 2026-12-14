using System.Globalization;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// Tells the people who get an alert's fallback once when Nocturne Relay stops delivering and once
/// when it delivers again, in each tenant with an enabled rule that has a channel on the relay.
/// </summary>
/// <remarks>
/// The message is an in-app notification, which does not go through the relay, to the members the
/// tenant's in-app fallback channels name, else to its owners. The outage is recorded on the
/// registration (<see cref="IRelayRegistrationStore.TryBeginOutageAsync"/>), so of all replicas only
/// the one that records its start, and the one that clears it, sends.
/// </remarks>
public class RelayOutageNoticeJob(
    IServiceProvider serviceProvider,
    RelayHealthService health,
    IRelayRegistrationStore registrations,
    BotHealthService bot,
    ActiveTenantSnapshot activeTenants,
    TimeProvider time,
    ILogger<RelayOutageNoticeJob> logger) : IScheduledJob
{
    internal const string JobName = "relay-outage";

    internal const string AuditEndpoint = "service:relay-outage";

    public const string Source = "nocturne-relay-outage";

    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.Platform;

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
            return;

        if (!current.Delivers)
        {
            if (bot.AnyRelayed && await registrations.TryBeginOutageAsync(now, ct))
                await NotifyAsync(restored: false, current.DownSince ?? now, current.Hold, ct);
        }
        else if (await registrations.TryEndOutageAsync(ct) is { } since)
        {
            await NotifyAsync(restored: true, since, RelayHold.None, ct);
        }
    }

    private async Task NotifyAsync(bool restored, DateTimeOffset since, RelayHold hold, CancellationToken ct)
    {
        foreach (var tenant in await activeTenants.GetAsync(ct))
        {
            try
            {
                await using var scope = TenantJobScope.Open(
                    serviceProvider,
                    new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, true, IsDemo: false),
                    AuditEndpoint);
                await NotifyTenantAsync(scope.ServiceProvider, tenant.Id, restored, since, hold, ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex, "Could not send the relay outage message to tenant {TenantId}", tenant.Id);
            }
        }
    }

    private async Task NotifyTenantAsync(
        IServiceProvider services, Guid tenantId, bool restored, DateTimeOffset since, RelayHold hold, CancellationToken ct)
    {
        var rules = await services.GetRequiredService<IAlertRepository>().GetRulesAsync(ct);
        if (!rules.Any(r => r.IsEnabled && r.Channels.Any(c => bot.IsRelayed(c.ChannelType))))
            return;

        var fallback = (await services.GetRequiredService<IRelayFallbackChannels>().ChannelsAsync(tenantId, ct))
            .Where(c => !bot.IsRelayed(c.ChannelType))
            .ToList();
        var recipients = fallback
            .Where(c => c.ChannelType == ChannelType.InApp && Guid.TryParse(c.Destination, out _))
            .Select(c => c.Destination)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (recipients.Count == 0)
            recipients = [.. await services.GetRequiredService<Core.Contracts.Identity.ITenantOwnerResolver>()
                .GetOwnerSubjectIdsAsync(tenantId, ct)];

        var notifications = services.GetRequiredService<IInAppNotificationService>();
        var repository = services.GetRequiredService<IInAppNotificationRepository>();
        var sourceId = since.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var metadata = new Dictionary<string, object>
        {
            ["Restored"] = restored,
            ["Since"] = since.ToString("O", CultureInfo.InvariantCulture),
            ["Hold"] = EnumWireNames<RelayHold>.Of(hold),
            ["Channels"] = fallback.Select(c => EnumWireNames<ChannelType>.Of(c.ChannelType)).Distinct().ToList(),
        };

        foreach (var userId in recipients)
        {
            if (restored)
            {
                foreach (var down in (await repository.GetActiveBySourceAsync(userId, Source, ct))
                             .Where(n => n.Type == InAppNotificationType.SystemRelayOutage.ToWireString()))
                    await notifications.ArchiveNotificationAsync(down.Id, NotificationArchiveReason.Superseded, userId, ct);
            }

            await notifications.CreateNotificationAsync(
                userId: userId,
                type: InAppNotificationType.SystemRelayOutage.ToWireString(),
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
