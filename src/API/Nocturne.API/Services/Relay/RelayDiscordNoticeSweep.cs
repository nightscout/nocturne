using System.Collections.Concurrent;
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
/// <para>
/// A notice goes when the relay links the account (at once from <see cref="ClearLinkedAsync"/> when
/// the relay takes the link, or at the next sweep), when the member no longer links that account
/// here, or when the server left the relay or the relay withdrew Discord. It also goes when no enabled
/// rule sends a Discord direct message to the account, or the bot does not send Discord through the
/// relay, but only once that has held for <see cref="SettleTime"/>: both can be brief (a rule turned
/// off and on, a bot built while it could not read the relay's offer), and the next refused alert
/// would raise the notice again as unread. The sweep runs every <see cref="Interval"/>; a delivered
/// Discord alert through the relay also archives it (<see cref="IRelayDiscordNotice.ClearAsync"/>).
/// </para>
/// <para>
/// A notice comes only from a refused relayed Discord alert, which needs the relay's Discord
/// application. So once a sweep finds no application and leaves no notice, the sweeps skip the
/// tenants until the relay offers Discord again.
/// </para>
/// </remarks>
public sealed class RelayDiscordNoticeSweep(
    IServiceProvider serviceProvider,
    IRelayChannelGate gate,
    IRelayDiscordStore store,
    RelayChat chat,
    ActiveTenantSnapshot activeTenants,
    INocturneDbContextFactory contexts,
    TimeProvider time,
    ILogger<RelayDiscordNoticeSweep> logger) : IScheduledJob, IRelayDiscordLinkNotices
{
    internal const string JobName = "relay-discord-notice";

    internal const string AuditEndpoint = "service:relay-discord-notice";

    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    /// <summary>How long a reason that can be brief holds before a notice goes for it.</summary>
    internal static readonly TimeSpan SettleTime = TimeSpan.FromHours(1);

    /// <summary>When each notice was first seen with only a reason that can be brief against it.</summary>
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _settling = new();

    /// <summary>Whether the last sweep found no relay Discord application and left no notice.</summary>
    private volatile bool _quiet;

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

            try
            {
                await using var scope = OpenTenantScope(tenant);
                await scope.ServiceProvider.GetRequiredService<IInAppNotificationService>().ArchiveBySourceAsync(
                    member.ToString(),
                    InAppNotificationType.SystemRelayDiscordNotLinked,
                    discordUserId,
                    NotificationArchiveReason.ConditionMet,
                    ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex, "Could not archive the relay Discord notices of tenant {TenantId}", tenantId);
            }
        }
    }

    internal async Task SweepAsync(CancellationToken ct)
    {
        var record = await store.ReadAsync(ct);
        var noApplication = record.ApplicationId is null;
        if (noApplication && _quiet)
            return;

        var health = await gate.HealthAsync(ct);
        var sweep = new Sweep(
            Carried: health.State != RelayHealthState.NotConnected && record is not { Withdrawn: true },
            Relayed: health.IsRelayedPlatform(RelayProtocol.DiscordPlatform),
            RelayLinks: chat.Discord?.Links.ToHashSet(StringComparer.Ordinal),
            Now: time.GetUtcNow());

        var seen = new HashSet<Guid>();
        var complete = true;
        foreach (var tenant in await activeTenants.GetAsync(ct))
        {
            try
            {
                await using var scope = OpenTenantScope(tenant);
                await SweepTenantAsync(scope.ServiceProvider, tenant.Id, sweep, seen, ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                complete = false;
                logger.LogError(ex, "Could not archive the relay Discord notices of tenant {TenantId}", tenant.Id);
            }
        }

        foreach (var id in _settling.Keys.Where(id => !seen.Contains(id)))
            _settling.TryRemove(id, out _);
        _quiet = noApplication && complete && seen.Count == 0;
    }

    /// <summary>What one sweep read of the relay, for every tenant.</summary>
    /// <param name="Carried">Whether the server is on the relay and the relay offers Discord.</param>
    /// <param name="Relayed">Whether the bot sends Discord through the relay.</param>
    /// <param name="RelayLinks">The accounts the relay links, or null before the relay said.</param>
    /// <param name="Now">The time of the sweep, against which the settling time of a notice is measured.</param>
    private sealed record Sweep(bool Carried, bool Relayed, IReadOnlySet<string>? RelayLinks, DateTimeOffset Now);

    /// <summary>Archives the tenant's notices that no longer hold, and adds to <paramref name="kept"/> those that stay.</summary>
    private async Task SweepTenantAsync(
        IServiceProvider services, Guid tenantId, Sweep sweep, HashSet<Guid> kept, CancellationToken ct)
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
            var holds = sweep.Carried
                && notice.SourceId is { } userId
                && sweep.RelayLinks?.Contains(userId) != true
                && Guid.TryParse(notice.UserId, out var member)
                && linked.Contains((member, userId));
            var briefReason = holds && !(sweep.Relayed && alerted.Contains(notice.SourceId!));
            if (!briefReason)
                _settling.TryRemove(notice.Id, out _);

            if (holds && (!briefReason || _settling.GetOrAdd(notice.Id, sweep.Now) > sweep.Now - SettleTime))
            {
                kept.Add(notice.Id);
                continue;
            }

            await notifications.ArchiveNotificationAsync(notice.Id, NotificationArchiveReason.ConditionMet, notice.UserId, ct);
        }
    }

    private AsyncServiceScope OpenTenantScope(ActiveTenant tenant) =>
        TenantJobScope.Open(
            serviceProvider,
            new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, true, IsDemo: false),
            AuditEndpoint);
}
