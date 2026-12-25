using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Notifications;

/// <summary>
/// Concurrent creates of one user's notification of one type and source id, on PostgreSQL under
/// the runtime role, leave one active row: the per-reading pass, the sweep and other replicas may
/// raise the same clock notice at once.
/// </summary>
[Trait("Category", "Integration")]
public class InAppNotificationCreateUnlessActivePostgresTests(InAppNotificationCreateUnlessActivePostgresTests.Database database)
    : IClassFixture<InAppNotificationCreateUnlessActivePostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("notification_create_unless_active")
    {
        private DbContextOptions<NocturneDbContext> Options =>
            TestContexts.Options(AppConnectionString, npgsql: TestContexts.Retrying);

        public async Task<(InAppNotificationRepository Repository, NocturneDbContext Reader)> TenantAsync()
        {
            var tenant = Guid.NewGuid();
            await using (var conn = new NpgsqlConnection(MigratorConnectionString))
            {
                await conn.OpenAsync();
                await conn.SeedTenantAsync(tenant, $"notification-{tenant:N}", "notification-test");
            }
            return (new InAppNotificationRepository(new NocturneDbContext(Options) { TenantId = tenant }.AsFactory()),
                new NocturneDbContext(Options) { TenantId = tenant });
        }
    }

    private static InAppNotification Notice(ResolutionConditions? conditions = null) => new()
    {
        UserId = "owner",
        Type = "alerts.deviceClockAhead",
        Category = NotificationCategory.Alert,
        Urgency = NotificationUrgency.Info,
        Title = "device_clock_ahead",
        Source = "alert-clock",
        SourceId = "last_reading_at",
        ResolutionConditions = conditions,
    };

    [Fact]
    public async Task Of_concurrent_creates_one_lands()
    {
        var (repository, reader) = await database.TenantAsync();

        var created = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            Task.Run(() => repository.CreateUnlessActiveAsync(Notice()))));

        created.Count(c => c is not null).Should().Be(1);
        (await reader.InAppNotifications.CountAsync(n => n.SourceId == "last_reading_at" && !n.IsArchived))
            .Should().Be(1);
    }

    [Fact]
    public async Task Its_metadata_moves_on_the_active_row_without_a_second_one()
    {
        var (repository, reader) = await database.TenantAsync();
        var created = await repository.CreateUnlessActiveAsync(Notice());

        (await repository.ReplaceMetadataBySourceAsync("owner", "alerts.deviceClockAhead", "last_reading_at",
            new Dictionary<string, object> { ["aheadUntil"] = "2026-06-10T12:11:00.0000000Z" })).Should().NotBeNull();

        var rows = await reader.InAppNotifications.Where(n => n.SourceId == "last_reading_at").ToListAsync();
        rows.Should().ContainSingle().Which.Id.Should().Be(created!.Id);
        rows[0].MetadataJson.Should().Contain("2026-06-10T12:11:00");
    }

    [Fact]
    public async Task Once_archived_it_can_be_raised_again()
    {
        var (repository, _) = await database.TenantAsync();
        var first = await repository.CreateUnlessActiveAsync(Notice());
        await repository.ArchiveAsync(first!.Id, NotificationArchiveReason.ConditionMet);

        (await repository.CreateUnlessActiveAsync(Notice())).Should().NotBeNull();
    }

    [Fact]
    public async Task Its_expiry_moves_only_when_one_is_given()
    {
        var (repository, _) = await database.TenantAsync();
        var first = new DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);
        var notice = Notice(new ResolutionConditions { ExpiresAt = first, SourceDeletedType = "kept" });
        await repository.CreateUnlessActiveAsync(notice);
        var metadata = new Dictionary<string, object> { ["a"] = 1 };

        (await repository.ReplaceMetadataBySourceAsync(notice.UserId, notice.Type, notice.SourceId!, metadata))!
            .ResolutionConditions!.ExpiresAt.Should().Be(first);

        var moved = await repository.ReplaceMetadataBySourceAsync(
            notice.UserId, notice.Type, notice.SourceId!, metadata, first.AddHours(1));

        moved!.ResolutionConditions!.ExpiresAt.Should().Be(first.AddHours(1));
        moved.ResolutionConditions.SourceDeletedType.Should().Be("kept");
    }

    [Fact]
    public async Task Nothing_is_replaced_once_it_is_archived()
    {
        var (repository, _) = await database.TenantAsync();
        var created = await repository.CreateUnlessActiveAsync(Notice());
        await repository.ArchiveAsync(created!.Id, NotificationArchiveReason.Dismissed);

        (await repository.ReplaceMetadataBySourceAsync(created.UserId, created.Type, created.SourceId!, new() { ["a"] = 1 }))
            .Should().BeNull();
    }

    [Theory]
    [InlineData(NotificationArchiveReason.Dismissed, true)]
    [InlineData(NotificationArchiveReason.Completed, true)]
    [InlineData(NotificationArchiveReason.Expired, false)]
    [InlineData(NotificationArchiveReason.Superseded, false)]
    public async Task Only_what_the_person_put_away_counts_as_dismissed(NotificationArchiveReason reason, bool dismissed)
    {
        var (repository, _) = await database.TenantAsync();
        var created = await repository.CreateUnlessActiveAsync(Notice());

        (await repository.GetLastDismissedAtAsync(created!.UserId, created.Type, created.SourceId!)).Should().BeNull();
        await repository.ArchiveAsync(created.Id, reason);

        (await repository.GetLastDismissedAtAsync(created.UserId, created.Type, created.SourceId!)).HasValue.Should().Be(dismissed);
        (await repository.GetLastDismissedAtAsync("another owner", created.Type, created.SourceId!)).Should().BeNull();
    }
}
