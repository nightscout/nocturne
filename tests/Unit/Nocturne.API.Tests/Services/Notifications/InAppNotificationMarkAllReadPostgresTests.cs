using Microsoft.EntityFrameworkCore;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Notifications;

/// <summary>Marking a user's notifications read in one statement, bar the types it is told to leave, on PostgreSQL under the runtime role.</summary>
[Trait("Category", "Integration")]
public class InAppNotificationMarkAllReadPostgresTests(InAppNotificationMarkAllReadPostgresTests.Database database)
    : IClassFixture<InAppNotificationMarkAllReadPostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("notification_mark_all_read")
    {
        private DbContextOptions<NocturneDbContext> Options =>
            TestContexts.Options(AppConnectionString, npgsql: TestContexts.Retrying);

        public async Task<InAppNotificationRepository> TenantAsync()
        {
            var tenant = Guid.NewGuid();
            await using var conn = new NpgsqlConnection(MigratorConnectionString);
            await conn.OpenAsync();
            await conn.SeedTenantAsync(tenant, $"notification-{tenant:N}", "notification-test");
            return new InAppNotificationRepository(new NocturneDbContext(Options) { TenantId = tenant }.AsFactory());
        }
    }

    private static InAppNotification Notice(string user, string type) => new()
    {
        UserId = user,
        Type = type,
        Category = NotificationCategory.Informational,
        Title = type,
    };

    [Fact]
    public async Task A_type_it_is_told_to_leave_stays_unread_and_the_rest_are_marked()
    {
        var repository = await database.TenantAsync();
        var hidden = await repository.CreateAsync(Notice("owner", "tracker.alert"));
        var shown = await repository.CreateAsync(Notice("owner", "membership.approved"));
        var other = await repository.CreateAsync(Notice("someone-else", "membership.approved"));

        var marked = await repository.MarkAllAsReadAsync("owner", ["tracker.alert"]);

        marked.Select(n => n.Id).Should().Equal(shown.Id);
        (await repository.GetByIdAsync(hidden.Id))!.ReadAt.Should().BeNull();
        (await repository.GetByIdAsync(shown.Id))!.ReadAt.Should().NotBeNull();
        (await repository.GetByIdAsync(other.Id))!.ReadAt.Should().BeNull();
    }

    [Fact]
    public async Task With_nothing_to_leave_every_unread_notification_is_marked()
    {
        var repository = await database.TenantAsync();
        await repository.CreateAsync(Notice("owner", "tracker.alert"));
        await repository.CreateAsync(Notice("owner", "membership.approved"));

        (await repository.MarkAllAsReadAsync("owner", [])).Should().HaveCount(2);
    }
}
