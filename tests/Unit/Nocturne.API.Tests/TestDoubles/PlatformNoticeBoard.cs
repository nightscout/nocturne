using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Notifications;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.Identity;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>
/// Runs a platform job that sends an <see cref="OwnerNotice"/> to two platform admins, and keeps what each was sent,
/// what stands for them and what was archived.
/// </summary>
internal sealed class PlatformNoticeBoard
{
    public static readonly PlatformAdminMembership First = new(Guid.NewGuid(), Guid.NewGuid(), "first", "First");
    public static readonly PlatformAdminMembership Second = new(Guid.NewGuid(), Guid.NewGuid(), "second", "Second");

    private readonly HashSet<(string, string, Guid, Guid)> _claims = [];

    public List<(Guid TenantId, string UserId, string Type, string Title, string? Subtitle)> Sent { get; } = [];

    public List<(string UserId, Guid NoticeId, NotificationArchiveReason Reason)> Archived { get; } = [];

    /// <summary>The notices that stand, which a test can add to.</summary>
    public List<InAppNotification> Active { get; } = [];

    /// <summary>A person whose notices cannot be stored.</summary>
    public string? Refused { get; set; }

    public ListLogger<OwnerNotices> Log { get; } = new();

    public async Task<JobOutcome> RunAsync(
        Func<OwnerNotices, IScheduledJob> job, DateTimeOffset? startedAt = null, JobCursor? cursor = null)
    {
        var members = new Mock<ITenantMembershipRepository>();
        members.Setup(m => m.ListPlatformAdminsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlatformAdminDirectory([First, Second], ActivePlatformAdmins: 2));

        var ledger = new Mock<IOwnerNoticeLedger>();
        ledger.Setup(l => l.TryClaimAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string kind, string version, Guid tenantId, Guid subjectId, CancellationToken _) =>
                _claims.Add((kind, version, tenantId, subjectId)));
        ledger.Setup(l => l.ReleaseAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback((string kind, string version, Guid tenantId, Guid subjectId, CancellationToken _) =>
                _claims.Remove((kind, version, tenantId, subjectId)))
            .Returns(Task.CompletedTask);

        var repository = new Mock<IInAppNotificationRepository>();
        repository.Setup(r => r.GetActiveBySourceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string userId, string _, CancellationToken _) => Active.Where(n => n.UserId == userId).ToList());

        var services = new ServiceCollection();
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        services.AddScoped(_ => repository.Object);
        services.AddScoped(provider => Recording(provider.GetRequiredService<ITenantAccessor>()));
        await using var provider = services.BuildServiceProvider();

        return await job(new OwnerNotices(provider, ledger.Object, members.Object, Log)).RunAsync(
            new JobRun(null, cursor, 0, provider, startedAt ?? DateTimeOffset.UtcNow), CancellationToken.None);
    }

    private IInAppNotificationService Recording(ITenantAccessor tenant)
    {
        var notifications = new Mock<IInAppNotificationService>();
        notifications
            .Setup(n => n.CreateNotificationAsync(
                It.IsAny<string>(), It.IsAny<InAppNotificationType>(), It.IsAny<string>(), It.IsAny<NotificationCategory?>(),
                It.IsAny<NotificationUrgency?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<List<NotificationActionDto>?>(), It.IsAny<ResolutionConditions?>(),
                It.IsAny<Dictionary<string, object>?>(), It.IsAny<CancellationToken>()))
            .Callback((string userId, InAppNotificationType type, string title, NotificationCategory? _, NotificationUrgency? _,
                    string? _, string? _, string? subtitle, string? sourceId, List<NotificationActionDto>? _,
                    ResolutionConditions? _, Dictionary<string, object>? _, CancellationToken _) =>
            {
                if (userId == Refused)
                    throw new InvalidOperationException("refused");
                Sent.Add((tenant.TenantId, userId, type.ToWireString(), title, subtitle));
                Active.Add(new InAppNotification { Id = Guid.NewGuid(), UserId = userId, Type = type.ToWireString(), SourceId = sourceId });
            })
            .ReturnsAsync(new InAppNotificationDto());
        notifications
            .Setup(n => n.ArchiveNotificationAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((Guid id, NotificationArchiveReason reason, string userId, CancellationToken _) =>
            {
                Archived.Add((userId, id, reason));
                Active.RemoveAll(n => n.Id == id);
            })
            .ReturnsAsync(true);
        return notifications.Object;
    }
}
