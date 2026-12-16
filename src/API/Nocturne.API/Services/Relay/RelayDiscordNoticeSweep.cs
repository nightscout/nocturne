using Microsoft.EntityFrameworkCore;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Relay;

/// <summary>Archives the notices about a Discord account once Nocturne Relay links it.</summary>
public interface IRelayDiscordLinkNotices
{
    /// <summary>Archives every notice about <paramref name="discordUserId"/>, which the relay now links.</summary>
    Task ClearLinkedAsync(string discordUserId, CancellationToken ct);
}

/// <summary>
/// Archives the notice that Nocturne Relay holds no link for a member's Discord account
/// (<see cref="IRelayDiscordNotice"/>) once what it says is no longer so.
/// </summary>
/// <remarks>
/// A notice goes when the relay links the account (at once from <see cref="ClearLinkedAsync"/> when
/// the relay takes the link, or at the next sweep), when the member no longer links that account
/// here, when no enabled rule sends a Discord direct message to it, or when Discord does not go
/// through the relay: the server left the relay, the bot has its own Discord application, or the
/// relay withdrew Discord. The sweep runs every <see cref="Interval"/>; a delivered Discord alert
/// through the relay also archives it (<see cref="IRelayDiscordNotice.ClearAsync"/>).
/// </remarks>
public sealed class RelayDiscordNoticeSweep(
    IServiceProvider serviceProvider,
    IRelayChannelGate gate,
    IRelayDiscordStore store,
    RelayChat chat,
    ActiveTenantSnapshot activeTenants,
    INocturneDbContextFactory contexts,
    ILogger<RelayDiscordNoticeSweep> logger) : IScheduledJob, IRelayDiscordLinkNotices
{
    internal const string JobName = "relay-discord-notice";

    internal const string AuditEndpoint = "service:relay-discord-notice";

    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.Platform;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        await SweepAsync(ct);
        return JobOutcome.Resume(null, run.StartedAt + Interval);
    }

    /// <inheritdoc />
    public async Task ClearLinkedAsync(string discordUserId, CancellationToken ct)
    {
        List<(Guid TenantId, Guid Member)> holders;
        await using (var platform = await contexts.CreatePlatformAsync(ct))
        {
            holders = (await platform.ChatIdentityDirectory.AsNoTracking()
                    .Where(d => d.Platform == RelayProtocol.DiscordPlatform && d.PlatformUserId == discordUserId)
                    .Select(d => new { d.TenantId, d.NocturneUserId })
                    .ToListAsync(ct))
                .Select(d => (d.TenantId, d.NocturneUserId))
                .Distinct()
                .ToList();
        }

        var tenants = (await activeTenants.GetAsync(ct)).ToDictionary(t => t.Id);
        foreach (var (tenantId, member) in holders)
        {
            if (!tenants.TryGetValue(tenantId, out var tenant))
                continue;

            await using var scope = OpenTenantScope(tenant);
            await scope.ServiceProvider.GetRequiredService<IInAppNotificationService>().ArchiveBySourceAsync(
                member.ToString(),
                InAppNotificationType.SystemRelayDiscordNotLinked,
                discordUserId,
                NotificationArchiveReason.ConditionMet,
                ct);
        }
    }

    internal async Task SweepAsync(CancellationToken ct)
    {
        var health = await gate.HealthAsync(ct);
        var record = await store.ReadAsync(ct);
        var carried = health.State != RelayHealthState.NotConnected
            && health.IsRelayedPlatform(RelayProtocol.DiscordPlatform)
            && record is not { Withdrawn: true };
        var relayLinks = chat.Snapshot().Discord?.Links.ToHashSet(StringComparer.Ordinal);

        foreach (var tenant in await activeTenants.GetAsync(ct))
        {
            try
            {
                await using var scope = OpenTenantScope(tenant);
                await SweepTenantAsync(scope.ServiceProvider, tenant.Id, carried, relayLinks, ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex, "Could not archive the relay Discord notices of tenant {TenantId}", tenant.Id);
            }
        }
    }

    private async Task SweepTenantAsync(
        IServiceProvider services, Guid tenantId, bool carried, IReadOnlySet<string>? relayLinks, CancellationToken ct)
    {
        var notices = (await services.GetRequiredService<IInAppNotificationRepository>()
                .GetEveryonesActiveBySourceAsync(RelayDiscordNotice.Source, ct))
            .Where(n => n.Type == InAppNotificationType.SystemRelayDiscordNotLinked.ToWireString())
            .ToList();
        if (notices.Count == 0)
            return;

        HashSet<(Guid Member, string UserId)> linked;
        await using (var platform = await contexts.CreatePlatformAsync(ct))
        {
            linked = (await ChatLinks.OfTenant(platform, tenantId)
                    .Where(d => d.Platform == RelayProtocol.DiscordPlatform)
                    .Select(d => new { d.NocturneUserId, d.PlatformUserId })
                    .ToListAsync(ct))
                .Select(d => (d.NocturneUserId, d.PlatformUserId))
                .ToHashSet();
        }

        var alerted = (await services.GetRequiredService<IAlertRepository>().GetRulesAsync(ct))
            .Where(r => r.IsEnabled)
            .SelectMany(r => r.Channels)
            .Where(c => c.ChannelType == ChannelType.DiscordDm)
            .Select(c => ChannelDestinations.LinkKey(c.ChannelType, c.Destination))
            .ToHashSet(StringComparer.Ordinal);

        var notifications = services.GetRequiredService<IInAppNotificationService>();
        foreach (var notice in notices)
        {
            var stands = carried
                && notice.SourceId is { } userId
                && relayLinks?.Contains(userId) != true
                && Guid.TryParse(notice.UserId, out var member)
                && linked.Contains((member, userId))
                && alerted.Contains(userId);
            if (!stands)
                await notifications.ArchiveNotificationAsync(notice.Id, NotificationArchiveReason.ConditionMet, notice.UserId, ct);
        }
    }

    private AsyncServiceScope OpenTenantScope(ActiveTenant tenant) =>
        TenantJobScope.Open(
            serviceProvider,
            new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, true, IsDemo: false),
            AuditEndpoint);
}
