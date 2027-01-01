using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Auth.RefusedKeys;
using Nocturne.API.Services.NotificationTemplates;
using Nocturne.API.Services.Notifications;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.Services.Notifications;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth.RefusedKeys;

/// <summary>The in-app notice of refused keys: one for each owner, updated in place, and quiet for 8 hours once dismissed.</summary>
[Trait("Category", "Integration")]
public class RefusedKeyNotifierPostgresTests(RefusedKeyNotifierPostgresTests.Database database)
    : IClassFixture<RefusedKeyNotifierPostgresTests.Database>, IAsyncLifetime
{
    public sealed class Database() : MigratedDatabase("refused_key_notifier")
    {
        internal DbContextOptions<NocturneDbContext> Options =>
            TestContexts.Options(AppConnectionString, npgsql: TestContexts.Retrying);

        internal string Migrator => MigratorConnectionString;
    }

    private const string OwnerA = "owner-a";
    private const string OwnerB = "owner-b";

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(database.Migrator);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(_tenant, $"refused-{_tenant:N}", "refused-test");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private NocturneDbContext Context() => new(database.Options) { TenantId = _tenant };

    /// <summary>A notifier of its own each time, as after a restart: nothing it knows is in memory.</summary>
    private Task NotifyAsync(int count, DateTimeOffset lastRefusedAt, RefusedKeyKind kind = RefusedKeyKind.RevokedKey)
    {
        var repository = new InAppNotificationRepository(Context().AsFactory());
        var owners = new Mock<ITenantOwnerResolver>();
        owners.Setup(o => o.GetOwnerSubjectIdsAsync(_tenant, It.IsAny<CancellationToken>())).ReturnsAsync([OwnerA, OwnerB]);
        var bell = new Mock<INotificationBell>();
        bell.Setup(b => b.ShowsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var service = new InAppNotificationService(
            repository, _broadcast.Object, new NotificationTemplateRegistry().AddBuiltInTemplates(), bell.Object, DeviceText.New(),
            new NotificationActionHandlerTable([]), NullLogger<InAppNotificationService>.Instance);
        var line = new RefusedKeyLine(new("203.0.113.7", "xDrip+", kind, null, "Kitchen tablet"), count);

        return new RefusedKeyNotifier(owners.Object, service, repository, NullLogger<RefusedKeyNotifier>.Instance)
            .NotifyAsync(_tenant, new RefusedKeyNotice(count, kind is RefusedKeyKind.RevokedKey ? 0 : count, lastRefusedAt, [line]), CancellationToken.None);
    }

    private async Task<List<InAppNotificationEntity>> RowsAsync(string? owner = null)
    {
        await using var db = Context();
        return await db.InAppNotifications.Where(n => owner == null || n.UserId == owner).OrderBy(n => n.CreatedAt).ToListAsync();
    }

    private async Task ArchiveAsync(string owner, NotificationArchiveReason reason)
    {
        var active = (await RowsAsync(owner)).Single(n => !n.IsArchived);
        await new InAppNotificationRepository(Context().AsFactory()).ArchiveAsync(active.Id, reason);
    }

    [Fact]
    public async Task Each_owner_gets_one_notice_that_an_update_changes_in_place()
    {
        var now = DateTimeOffset.UtcNow;

        await NotifyAsync(3, now);
        await NotifyAsync(12, now.AddMinutes(45));

        var rows = await RowsAsync();
        rows.Select(r => r.UserId).Should().BeEquivalentTo(OwnerA, OwnerB);
        rows.Should().AllSatisfy(row =>
        {
            row.Type.Should().Be("api-key-refused");
            row.Title.Should().Be("key_refused");
            row.Subtitle.Should().Be("key_refused_subtitle");
            row.Category.Should().Be(NotificationCategory.ActionRequired);
            row.Urgency.Should().Be(NotificationUrgency.Warn);
            row.ActionsJson.Should().Contain("manage-keys");
            row.MetadataJson.Should().Contain("12").And.Contain("Kitchen tablet").And.Contain("revoked_key").And.Contain("203.0.113.7");
            var closes = InAppNotificationMapperOf(row).ResolutionConditions!.ExpiresAt!.Value;
            closes.Should().BeCloseTo(now.AddMinutes(45).AddHours(8).UtcDateTime, TimeSpan.FromSeconds(1));
        });
        _broadcast.Verify(b => b.BroadcastNotificationCreatedAsync(It.IsAny<string>(), It.IsAny<InAppNotificationDto>()), Times.Exactly(2));
        _broadcast.Verify(b => b.BroadcastNotificationUpdatedAsync(OwnerA, It.IsAny<InAppNotificationDto>()), Times.Once);
        _broadcast.Verify(b => b.BroadcastNotificationUpdatedAsync(OwnerB, It.IsAny<InAppNotificationDto>()), Times.Once);
    }

    [Theory]
    [InlineData(RefusedKeyKind.PausedMemberKey, "paused_member_key", true)]
    [InlineData(RefusedKeyKind.PausedMemberAppConnection, "paused_member_app_connection", true)]
    [InlineData(RefusedKeyKind.RevokedKey, "revoked_key", false)]
    public async Task A_notice_says_whether_a_paused_member_is_all_it_is_about(RefusedKeyKind kind, string wire, bool paused)
    {
        await NotifyAsync(3, DateTimeOffset.UtcNow, kind);

        var metadata = InAppNotificationMapperOf((await RowsAsync(OwnerA)).Single()).Metadata!;
        metadata[NotificationParameters.RefusedKeys].ToString().Should().Contain(wire);
        metadata[NotificationParameters.RefusedPausedMember].ToString().Should().BeEquivalentTo(paused.ToString());
        metadata[NotificationParameters.RefusedOnlyPausedMembers].ToString().Should().BeEquivalentTo(paused.ToString());
    }

    private static InAppNotification InAppNotificationMapperOf(InAppNotificationEntity row) =>
        Nocturne.Infrastructure.Data.Mappers.InAppNotificationMapper.ToDomain(row);

    [Theory]
    [InlineData(NotificationArchiveReason.Dismissed)]
    [InlineData(NotificationArchiveReason.Completed)]
    public async Task A_dismissed_notice_comes_back_for_that_owner_at_the_first_refusal_after_8_hours(NotificationArchiveReason reason)
    {
        var now = DateTimeOffset.UtcNow;
        await NotifyAsync(3, now);
        await ArchiveAsync(OwnerA, reason);

        await NotifyAsync(50, now.AddHours(7.9));

        (await RowsAsync(OwnerA)).Should().ContainSingle().Which.IsArchived.Should().BeTrue();
        (await RowsAsync(OwnerB)).Should().ContainSingle().Which.IsArchived.Should().BeFalse();

        await NotifyAsync(60, now.AddHours(8.1));

        var back = (await RowsAsync(OwnerA)).Should().ContainSingle(n => !n.IsArchived).Which;
        back.MetadataJson.Should().Contain("60");
        (await RowsAsync(OwnerB)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_notice_that_ran_out_does_not_hold_back_the_next_one()
    {
        var now = DateTimeOffset.UtcNow;
        await NotifyAsync(3, now);
        await ArchiveAsync(OwnerA, NotificationArchiveReason.Expired);

        await NotifyAsync(3, now.AddMinutes(1));

        (await RowsAsync(OwnerA)).Should().ContainSingle(n => !n.IsArchived);
    }
}
