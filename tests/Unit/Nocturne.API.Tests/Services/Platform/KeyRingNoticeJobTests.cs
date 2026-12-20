using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Notifications;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.Identity;
using Nocturne.Infrastructure.Data.Security;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Platform;

public class KeyRingNoticeJobTests
{
    private static readonly PlatformAdminMembership First = new(Guid.NewGuid(), Guid.NewGuid(), "first", "First");
    private static readonly PlatformAdminMembership Second = new(Guid.NewGuid(), Guid.NewGuid(), "second", "Second");

    private readonly List<(Guid TenantId, string UserId, string Type, string Title, string? Subtitle)> _sent = [];
    private readonly List<(string UserId, Guid NoticeId, NotificationArchiveReason Reason)> _archived = [];
    private readonly List<InAppNotification> _active = [];
    private readonly HashSet<(string, string, Guid, Guid)> _claims = [];
    private readonly ListLogger<OwnerNotices> _log = new();

    [Fact]
    public async Task Without_the_secret_every_platform_admin_is_told_once_in_their_tenant()
    {
        await RunAsync(secret: null);
        await RunAsync(secret: null);

        _sent.Should().BeEquivalentTo(new[] { First, Second }.Select(admin => (
            admin.TenantId,
            admin.SubjectId.ToString(),
            InAppNotificationType.SystemKeyRingUnencrypted.ToWireString(),
            NotificationLabel.KeyRingUnencrypted.ToWireString(),
            (string?)NotificationLabel.KeyRingUnencryptedSubtitle.ToWireString())));
        _archived.Should().BeEmpty();
        _log.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("the-data-protection-key-set-after-the-upgrade")]
    public async Task The_job_comes_due_again_an_hour_after_each_run(string? secret)
    {
        var startedAt = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

        var outcome = await RunAsync(secret, startedAt);

        outcome.Should().Be(JobOutcome.Resume(null, startedAt.AddHours(1)));
    }

    [Fact]
    public async Task Once_the_secret_is_set_the_standing_notices_are_archived_and_none_is_sent()
    {
        var standing = new InAppNotification
        {
            Id = Guid.NewGuid(),
            UserId = First.SubjectId.ToString(),
            Type = InAppNotificationType.SystemKeyRingUnencrypted.ToWireString(),
            SourceId = KeyRingNoticeJob.Notice.SourceId,
        };
        _active.Add(standing);

        await RunAsync(secret: "the-data-protection-key-set-after-the-upgrade");

        _sent.Should().BeEmpty();
        _archived.Should().Equal((First.SubjectId.ToString(), standing.Id, NotificationArchiveReason.Completed));
    }

    [Fact]
    public async Task A_new_notice_leaves_the_standing_notices_of_another_type_alone()
    {
        var other = new InAppNotification
        {
            Id = Guid.NewGuid(),
            UserId = First.SubjectId.ToString(),
            Type = InAppNotificationType.SystemUpdateAvailable.ToWireString(),
            SourceId = "another-source-id",
        };
        _active.Add(other);

        await RunAsync(secret: null);

        _sent.Should().Contain(s => s.UserId == First.SubjectId.ToString());
        _archived.Should().BeEmpty();
    }

    private async Task<JobOutcome> RunAsync(string? secret, DateTimeOffset? startedAt = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [ServiceNames.ConfigKeys.DataProtectionKey] = secret,
            })
            .Build();

        var members = new Mock<ITenantMembershipRepository>();
        members.Setup(m => m.ListPlatformAdminsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlatformAdminDirectory([First, Second], ActivePlatformAdmins: 2));

        var ledger = new Mock<IOwnerNoticeLedger>();
        ledger.Setup(l => l.TryClaimAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string kind, string version, Guid tenantId, Guid subjectId, CancellationToken _) =>
                _claims.Add((kind, version, tenantId, subjectId)));

        var repository = new Mock<IInAppNotificationRepository>();
        repository.Setup(r => r.GetActiveBySourceAsync(It.IsAny<string>(), KeyRingNoticeJob.Source, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string userId, string _, CancellationToken _) => _active.Where(n => n.UserId == userId).ToList());

        var services = new ServiceCollection();
        services.AddScoped<ITenantAccessor, SettableTenantAccessor>();
        services.AddScoped(_ => repository.Object);
        services.AddScoped(provider => Recording(provider.GetRequiredService<ITenantAccessor>()));
        await using var provider = services.BuildServiceProvider();

        var job = new KeyRingNoticeJob(
            new KeyRingSecret(configuration),
            new OwnerNotices(provider, ledger.Object, members.Object, _log));

        return await job.RunAsync(
            new JobRun(null, null, 0, provider, startedAt ?? DateTimeOffset.UtcNow), CancellationToken.None);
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
                    string? _, string? _, string? subtitle, string? _, List<NotificationActionDto>? _,
                    ResolutionConditions? _, Dictionary<string, object>? _, CancellationToken _) =>
                _sent.Add((tenant.TenantId, userId, type.ToWireString(), title, subtitle)))
            .ReturnsAsync(new InAppNotificationDto());
        notifications
            .Setup(n => n.ArchiveNotificationAsync(
                It.IsAny<Guid>(), It.IsAny<NotificationArchiveReason>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((Guid id, NotificationArchiveReason reason, string userId, CancellationToken _) =>
                _archived.Add((userId, id, reason)))
            .ReturnsAsync(true);
        return notifications.Object;
    }
}
