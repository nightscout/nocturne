using System.Globalization;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.BackgroundServices;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Relay;

/// <summary>
/// Tells each tenant owner and each platform admin once that Nocturne Relay, and every alert sent
/// through it, stops: while <see cref="RelayEntitlement.EndingSoon"/> holds.
/// </summary>
/// <remarks>
/// The notice is an in-app notification, which does not go through the relay. It is claimed per
/// person in <see cref="IOwnerNoticeLedger"/> under the lapse it is about (<see cref="VersionOf"/>),
/// so a later lapse is told again, and a send that fails releases its claim. An admin is told in
/// the tenant they joined first, as <see cref="Platform.InstanceKey.InstanceKeyChangeService"/>
/// tells them. Once the plan is paid again or the instance disconnects, the notices are archived;
/// once it has ended, they stay.
/// </remarks>
public class RelayEndingNoticeJob(
    IServiceProvider serviceProvider,
    RelayEntitlements entitlements,
    IRelayRegistrationStore registrations,
    IOwnerNoticeLedger ledger,
    ActiveTenantSnapshot activeTenants,
    ITenantMembershipRepository members,
    TimeProvider time,
    ILogger<RelayEndingNoticeJob> logger) : IScheduledJob
{
    internal const string JobName = "relay-ending";

    internal const string AuditEndpoint = "service:relay-ending";

    public const string Source = "nocturne-relay";

    public const string Kind = "relay_ending";

    internal static readonly TimeSpan CheckInterval = TimeSpan.FromHours(1);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.Platform;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        await CheckAsync(ct);
        return JobOutcome.Resume(null, run.StartedAt + CheckInterval);
    }

    internal async Task CheckAsync(CancellationToken ct)
    {
        var registration = await registrations.ReadAsync(ct);
        var entitlement = registration.IsConnected ? entitlements.Stored(registration) : null;
        var now = time.GetUtcNow();
        var ending = entitlement is not null && entitlement.EndingSoon(now) ? entitlement : null;
        var ended = entitlement?.StateAt(now) == RelayEntitlementState.Ended;
        if (ending is null && ended)
            return;

        foreach (var (tenant, subjectId) in await RecipientsAsync(ct))
        {
            try
            {
                await using var scope = TenantJobScope.Open(
                    serviceProvider,
                    new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, true, IsDemo: false),
                    AuditEndpoint);
                if (ending is not null)
                    await NotifyAsync(scope.ServiceProvider, tenant.Id, subjectId, ending, ct);
                else
                    await ArchiveAsync(scope.ServiceProvider, subjectId, ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex, "Could not send the relay notice to a person of tenant {TenantId}", tenant.Id);
            }
        }
    }

    /// <summary>
    /// The lapse a notice is about: the date the relay stops, or, for a failed payment the relay has
    /// not yet dated, the end of the paid period.
    /// </summary>
    internal static string VersionOf(RelayEntitlement entitlement) =>
        entitlement.GraceUntil is { } until
            ? until.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
            : "past_due:" + (entitlement.PaidThrough?.ToUnixTimeSeconds() ?? 0).ToString(CultureInfo.InvariantCulture);

    /// <summary>Each owner of each active tenant, and each platform admin in their first tenant, once each.</summary>
    private async Task<IReadOnlyList<(ActiveTenant Tenant, Guid SubjectId)>> RecipientsAsync(CancellationToken ct)
    {
        var tenants = await activeTenants.GetAsync(ct);
        var recipients = new List<(ActiveTenant, Guid)>();
        var seen = new HashSet<(Guid, Guid)>();

        foreach (var tenant in tenants)
        {
            await using var scope = TenantJobScope.Open(
                serviceProvider,
                new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, true, IsDemo: false),
                AuditEndpoint);
            var owners = await scope.ServiceProvider.GetRequiredService<ITenantOwnerResolver>()
                .GetOwnerSubjectIdsAsync(tenant.Id, ct);
            foreach (var owner in owners)
            {
                if (Guid.TryParse(owner, out var subjectId) && seen.Add((tenant.Id, subjectId)))
                    recipients.Add((tenant, subjectId));
            }
        }

        var byId = tenants.ToDictionary(t => t.Id);
        foreach (var admin in (await members.ListPlatformAdminsAsync(ct)).Memberships)
        {
            if (byId.TryGetValue(admin.TenantId, out var tenant) && seen.Add((admin.TenantId, admin.SubjectId)))
                recipients.Add((tenant, admin.SubjectId));
        }

        return recipients;
    }

    private async Task NotifyAsync(
        IServiceProvider services, Guid tenantId, Guid subjectId, RelayEntitlement entitlement, CancellationToken ct)
    {
        var version = VersionOf(entitlement);
        if (!await ledger.TryClaimAsync(Kind, version, tenantId, subjectId, ct))
            return;

        try
        {
            var userId = subjectId.ToString();
            var notifications = services.GetRequiredService<IInAppNotificationService>();
            foreach (var older in await ActiveAsync(services, userId, ct))
                await notifications.ArchiveNotificationAsync(older.Id, NotificationArchiveReason.Superseded, userId, ct);

            var metadata = new Dictionary<string, object>
            {
                ["PaymentFailed"] = entitlement.State == RelayEntitlementState.PastDue,
            };
            if (entitlement.GraceUntil is { } until)
                metadata["GraceUntil"] = until.ToString("O", CultureInfo.InvariantCulture);

            await notifications.CreateNotificationAsync(
                userId: userId,
                type: InAppNotificationType.SystemRelayEnding.ToWireString(),
                title: NotificationLabel.RelayEnding.ToWireString(),
                urgency: NotificationUrgency.Urgent,
                sourceId: version,
                metadata: metadata,
                cancellationToken: ct);
            logger.LogInformation("Sent the relay notice to a person of tenant {TenantId}", tenantId);
        }
        catch
        {
            await ledger.ReleaseAsync(Kind, version, tenantId, subjectId, CancellationToken.None);
            throw;
        }
    }

    private static async Task ArchiveAsync(IServiceProvider services, Guid subjectId, CancellationToken ct)
    {
        var userId = subjectId.ToString();
        var notifications = services.GetRequiredService<IInAppNotificationService>();
        foreach (var notice in await ActiveAsync(services, userId, ct))
            await notifications.ArchiveNotificationAsync(notice.Id, NotificationArchiveReason.Completed, userId, ct);
    }

    private static async Task<IReadOnlyList<InAppNotification>> ActiveAsync(IServiceProvider services, string userId, CancellationToken ct) =>
        (await services.GetRequiredService<IInAppNotificationRepository>().GetActiveBySourceAsync(userId, Source, ct))
            .Where(n => n.Type == InAppNotificationType.SystemRelayEnding.ToWireString())
            .ToList();
}
