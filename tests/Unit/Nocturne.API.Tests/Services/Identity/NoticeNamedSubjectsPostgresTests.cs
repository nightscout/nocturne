using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// A notice that names a person is filed under a lock on their subject row, on PostgreSQL under the
/// runtime role: while a deletion holds the row the filing waits, and once the person is gone nothing
/// names them.
/// </summary>
[Trait("Category", "Integration")]
public class NoticeNamedSubjectsPostgresTests(NoticeNamedSubjectsPostgresTests.Database database)
    : IClassFixture<NoticeNamedSubjectsPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    public sealed class Database() : MigratedDatabase("notice_named_subjects");

    private sealed record Seeded(Guid Tenant, Guid Holder, Guid Named, Guid Request);

    private async Task<NpgsqlConnection> OpenAsync(string connectionString)
    {
        var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        return conn;
    }

    private async Task<Seeded> SeedAsync(string slug)
    {
        var tenant = Guid.NewGuid();
        var holder = Guid.CreateVersion7();
        var named = Guid.CreateVersion7();
        var request = Guid.CreateVersion7();
        await using var conn = await OpenAsync(database.MigratorConnectionString);
        await conn.SeedTenantAsync(tenant, $"{slug}-{tenant:N}", "notice-named-subjects");
        foreach (var subject in new[] { holder, named })
        {
            await conn.ExecuteAsync("""
                INSERT INTO subjects (id, name, is_active, is_system_subject, created_at, updated_at, approval_status)
                VALUES (@id, @name, true, false, now(), now(), 'Approved')
                """, ("id", subject), ("name", $"person-{subject:N}"));
        }

        await conn.PinTenantAsync(tenant);
        await conn.ExecuteAsync("""
            INSERT INTO membership_requests (id, tenant_id, subject_id, message, status, created_at)
            VALUES (@id, @tenant, @subject, 'hello', 'pending', now())
            """, ("id", request), ("tenant", tenant), ("subject", named));
        return new Seeded(tenant, holder, named, request);
    }

    private InAppNotificationRepository Notices(Guid tenant) =>
        new(new SuppliedContextFactory(() =>
        {
            var context = TestContexts.Context(database.AppConnectionString);
            context.TenantId = tenant;
            return context;
        }));

    private static InAppNotification ChannelNotice(Seeded s, Guid? member, Guid? adder) => new()
    {
        UserId = s.Holder.ToString(),
        Type = InAppNotificationType.AlertChannelNotSending.ToWireString(),
        Category = NotificationCategory.Alert,
        Title = "A channel does not send",
        SourceId = Guid.NewGuid().ToString(),
        Metadata = new Dictionary<string, object>
        {
            [NotificationSubjectNaming.MemberSubjectIdKey] = member?.ToString() ?? string.Empty,
            [NotificationSubjectNaming.AddedBySubjectIdKey] = adder?.ToString() ?? string.Empty,
        },
    };

    private static InAppNotification RequestNotice(Seeded s) => new()
    {
        UserId = s.Holder.ToString(),
        Type = InAppNotificationType.MembershipRequested.ToWireString(),
        Category = NotificationCategory.ActionRequired,
        Title = "Membership request",
        SourceId = s.Request.ToString(),
    };

    private async Task<int> NoticesAsync(Seeded s)
    {
        await using var conn = await OpenAsync(database.MigratorConnectionString);
        await conn.PinTenantAsync(s.Tenant);
        return await conn.ScalarAsync<int>(
            "SELECT count(*)::int FROM in_app_notifications WHERE tenant_id = @tenant", ("tenant", s.Tenant));
    }

    /// <summary>
    /// Holds the subject row as a deletion does, starts <paramref name="file"/>, waits until it is queued
    /// behind the lock, then deletes the subject and the requests it filed, as the account deletion does, and commits.
    /// </summary>
    private async Task<(bool WaitedForTheDeletion, T Result)> FileDuringDeletionAsync<T>(Seeded s, Func<Task<T>> file)
    {
        await using var deleter = await OpenAsync(database.MigratorConnectionString);
        await using var tx = await deleter.BeginTransactionAsync(Ct);
        await deleter.ExecuteAsync("SELECT 1 FROM subjects WHERE id = @id FOR UPDATE", ("id", s.Named));

        var filing = file();
        await using var watcher = await OpenAsync(database.SuperuserConnectionString);
        var queued = false;
        for (var attempt = 0; attempt < 600 && !queued && !filing.IsCompleted; attempt++)
        {
            queued = await watcher.ScalarAsync<bool>(
                "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND datname = current_database())");
            if (!queued)
                await Task.Delay(50, Ct);
        }

        var waited = queued && !filing.IsCompleted;
        await deleter.PinTenantAsync(s.Tenant, local: true);
        await deleter.ExecuteAsync("DELETE FROM membership_requests WHERE subject_id = @id", ("id", s.Named));
        await deleter.ExecuteAsync("DELETE FROM subjects WHERE id = @id", ("id", s.Named));
        await tx.CommitAsync(Ct);
        return (waited, await filing);
    }

    [Fact]
    public async Task AChannelNoticeNamingAPersonWaitsForTheirDeletionAndIsNotFiledOnceTheyAreGone()
    {
        var s = await SeedAsync("channel");

        var (waited, filed) = await FileDuringDeletionAsync(
            s, () => Notices(s.Tenant).CreateUnlessActiveAsync(ChannelNotice(s, member: s.Named, adder: null), Ct));

        waited.Should().BeTrue("the filing takes the subject row it names before it reads it");
        filed.Should().BeNull();
        (await NoticesAsync(s)).Should().Be(0);
    }

    [Fact]
    public async Task AChannelNoticeNamingTheAdderWaitsForTheirDeletionToo()
    {
        var s = await SeedAsync("adder");

        var (waited, filed) = await FileDuringDeletionAsync(
            s, () => Notices(s.Tenant).CreateUnlessActiveAsync(ChannelNotice(s, member: null, adder: s.Named), Ct));

        waited.Should().BeTrue();
        filed.Should().BeNull();
        (await NoticesAsync(s)).Should().Be(0);
    }

    [Fact]
    public async Task AMembershipRequestNoticeWaitsForTheRequestersDeletionAndIsNotFiledOnceTheyAreGone()
    {
        var s = await SeedAsync("request");

        var (waited, filed) = await FileDuringDeletionAsync(
            s, () => Notices(s.Tenant).CreateUnlessActiveAsync(RequestNotice(s), Ct));

        waited.Should().BeTrue();
        filed.Should().BeNull();
        (await NoticesAsync(s)).Should().Be(0);
    }

    [Fact]
    public async Task AMembershipRequestNoticeFiledAfterTheRequesterIsAlreadyGoneIsNotFiled()
    {
        var s = await SeedAsync("request-gone");
        await using (var conn = await OpenAsync(database.MigratorConnectionString))
        {
            await conn.PinTenantAsync(s.Tenant);
            await conn.ExecuteAsync("DELETE FROM membership_requests WHERE subject_id = @id", ("id", s.Named));
            await conn.ExecuteAsync("DELETE FROM subjects WHERE id = @id", ("id", s.Named));
        }

        (await Notices(s.Tenant).CreateUnlessActiveAsync(RequestNotice(s), Ct)).Should().BeNull();

        (await NoticesAsync(s)).Should().Be(0);
    }

    [Fact]
    public async Task AMembershipRequestNoticeWhoseSourceIsNotARequestIdIsNotFiled()
    {
        var s = await SeedAsync("request-unreadable");

        (await Notices(s.Tenant).CreateUnlessActiveAsync(RequestNotice(s) with { SourceId = "not-a-request" }, Ct)).Should().BeNull();

        (await NoticesAsync(s)).Should().Be(0);
    }

    [Fact]
    public async Task ANoticeNamingAPersonWhoStillExistsIsFiled()
    {
        var s = await SeedAsync("present");
        var repository = Notices(s.Tenant);

        (await repository.CreateUnlessActiveAsync(ChannelNotice(s, member: s.Named, adder: s.Holder), Ct)).Should().NotBeNull();
        (await repository.CreateUnlessActiveAsync(RequestNotice(s), Ct)).Should().NotBeNull();

        (await NoticesAsync(s)).Should().Be(2);
    }

    [Fact]
    public async Task ANoticeNamingNoOneIsFiledWithoutAnyLock()
    {
        var s = await SeedAsync("nameless");

        var (waited, filed) = await FileDuringDeletionAsync(
            s, () => Notices(s.Tenant).CreateUnlessActiveAsync(ChannelNotice(s, member: null, adder: null), Ct));

        waited.Should().BeFalse();
        filed.Should().NotBeNull();
    }

    [Fact]
    public async Task ANoticeThatNamesAPersonIsRefusedWhereNoLockIsTaken()
    {
        var s = await SeedAsync("unlocked");

        var replace = () => Notices(s.Tenant).ReplaceBySourceAsync(s.Holder.ToString(), "seed", [RequestNotice(s)], Ct);

        await replace.Should().ThrowAsync<ArgumentException>();
        (await NoticesAsync(s)).Should().Be(0);
    }
}
