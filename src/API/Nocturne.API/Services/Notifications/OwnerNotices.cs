using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Notifications;

/// <summary>A system notice that stands while a condition of the instance holds.</summary>
/// <remarks>
/// <see cref="IOwnerNoticeLedger"/> claims it once per person under <c>Kind</c> and <c>SourceId</c>.
/// <c>SourceId</c> names the occurrence of the condition, and a notice of an earlier occurrence is
/// superseded unless <see cref="Supersedes"/> names the notices it replaces instead.
/// </remarks>
public sealed record OwnerNotice(
    string Source,
    string Kind,
    InAppNotificationType Type,
    string SourceId,
    NotificationLabel Title,
    NotificationUrgency Urgency)
{
    public NotificationLabel? Subtitle { get; init; }

    public List<NotificationActionDto>? Actions { get; init; }

    public Dictionary<string, object>? Metadata { get; init; }

    /// <summary>
    /// Whether an active notice of the same <c>Source</c> is replaced by this one. Without it, a notice
    /// of this <c>Type</c> with another <c>SourceId</c> is. It also names the notices that a clear archives,
    /// which without it are all of this <c>Type</c>.
    /// </summary>
    public Func<InAppNotification, bool>? Supersedes { get; init; }

    /// <summary>Claims the notice for the person without sending it.</summary>
    public bool RecordOnly { get; init; }
}

/// <summary>
/// Sends an <see cref="OwnerNotice"/> to each person it concerns once, and archives it when its
/// condition clears.
/// </summary>
/// <remarks>
/// Each send is claimed per person in <see cref="IOwnerNoticeLedger"/> first, and the claim is
/// released when the send fails, so replicas send it once and a failed send is tried again.
/// </remarks>
public class OwnerNotices(
    IServiceProvider serviceProvider,
    IOwnerNoticeLedger ledger,
    ITenantMembershipRepository members,
    ILogger<OwnerNotices> logger)
{
    internal sealed record PlatformAdmin(Guid SubjectId, Guid TenantId, string Slug, string DisplayName);

    /// <summary>
    /// Sends <paramref name="notice"/> to the person <paramref name="ownerId"/> of
    /// <paramref name="tenantId"/>, or, when <paramref name="clear"/>, archives their active notices
    /// of its type (<see cref="OwnerNotice.Supersedes"/>). <paramref name="services"/> is a scope of <paramref name="tenantId"/>.
    /// </summary>
    public async Task ReconcileAsync(
        IServiceProvider services, Guid tenantId, string ownerId, OwnerNotice notice, bool clear,
        CancellationToken cancellationToken)
    {
        var notifications = services.GetRequiredService<IInAppNotificationService>();
        var repository = services.GetRequiredService<IInAppNotificationRepository>();
        var type = notice.Type.ToWireString();

        if (clear)
        {
            var standingNotices = await repository.GetActiveBySourceAsync(ownerId, notice.Source, cancellationToken);
            foreach (var standing in standingNotices.Where(notice.Supersedes ?? (n => n.Type == type)))
                await notifications.ArchiveNotificationAsync(
                    standing.Id, NotificationArchiveReason.Completed, ownerId, cancellationToken);
            return;
        }

        if (!Guid.TryParse(ownerId, out var subjectId)
            || !await ledger.TryClaimAsync(notice.Kind, notice.SourceId, tenantId, subjectId, cancellationToken))
            return;

        if (notice.RecordOnly)
            return;

        var supersedes = notice.Supersedes ?? (n => n.Type == type && n.SourceId != notice.SourceId);
        try
        {
            var active = await repository.GetActiveBySourceAsync(ownerId, notice.Source, cancellationToken);
            foreach (var older in active.Where(supersedes))
                await notifications.ArchiveNotificationAsync(
                    older.Id, NotificationArchiveReason.Superseded, ownerId, cancellationToken);

            await notifications.CreateNotificationAsync(
                userId: ownerId,
                type: notice.Type,
                title: notice.Title.ToWireString(),
                subtitle: notice.Subtitle?.ToWireString(),
                urgency: notice.Urgency,
                sourceId: notice.SourceId,
                actions: notice.Actions,
                metadata: notice.Metadata,
                cancellationToken: cancellationToken);
            // Stryker disable once Statement,String : an operator log line, which no test reads
            logger.LogInformation(
                "Sent the {Type} notice for {SourceId} to an owner of tenant {TenantId}", type, notice.SourceId, tenantId);
        }
        catch
        {
            await ledger.ReleaseAsync(notice.Kind, notice.SourceId, tenantId, subjectId, CancellationToken.None);
            throw;
        }
    }

    /// <summary><see cref="ReconcileAsync"/> for every platform admin; see <see cref="PlatformAdminsAsync"/>.</summary>
    public async Task ReconcilePlatformAdminsAsync(
        OwnerNotice notice, bool clear, string auditEndpoint, CancellationToken cancellationToken)
    {
        foreach (var admin in await PlatformAdminsAsync(cancellationToken))
        {
            await using var scope = TenantJobScope.Open(
                serviceProvider,
                new TenantContext(admin.TenantId, admin.Slug, admin.DisplayName, true, IsDemo: false),
                auditEndpoint);

            await ReconcileAsync(
                scope.ServiceProvider, admin.TenantId, admin.SubjectId.ToString(), notice, clear, cancellationToken);
        }
    }

    /// <summary>
    /// Each platform admin, in the tenant they joined first: an in-app notice belongs to a tenant.
    /// An admin who is a member of no active tenant has nowhere to see it and is logged instead.
    /// </summary>
    internal async Task<IReadOnlyList<PlatformAdmin>> PlatformAdminsAsync(CancellationToken cancellationToken)
    {
        var directory = await members.ListPlatformAdminsAsync(cancellationToken);
        var admins = directory.Memberships
            .Select(m => new PlatformAdmin(m.SubjectId, m.TenantId, m.Slug, m.DisplayName))
            .ToList();

        var withoutTenant = directory.ActivePlatformAdmins - admins.Count;
        if (withoutTenant > 0)
            logger.LogWarning(
                "{Count} platform admins are members of no active tenant and cannot see platform notices",
                withoutTenant);

        return admins;
    }
}
