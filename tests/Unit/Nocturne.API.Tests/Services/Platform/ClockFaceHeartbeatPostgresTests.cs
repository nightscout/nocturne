using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Platform;

/// <summary>
/// <see cref="ClockFaceService.RecordHeartbeatAsync"/> and the screen status the list reads, on
/// PostgreSQL under the runtime role and Row Level Security, since the heartbeat is a bulk update.
/// </summary>
[Trait("Category", "Integration")]
public class ClockFaceHeartbeatPostgresTests(ClockFaceHeartbeatPostgresTests.Database database)
    : IClassFixture<ClockFaceHeartbeatPostgresTests.Database>
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTimeOffset Start = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
    private const string Owner = "clock-owner";

    public sealed class Database() : MigratedDatabase("clock_heartbeat");

    private readonly TestAuditActor _actor = new() { SubjectId = Guid.NewGuid() };
    private readonly FakeTimeProvider _time = new(Start);

    private sealed record Tenant(Guid Id, ClockFaceService Service, Func<NocturneDbContext> Context);

    private async Task<Tenant> NewTenantAsync()
    {
        var tenant = Guid.NewGuid();
        await NpgsqlTestCommands.SeedTenantAsync(database.MigratorConnectionString, tenant);

        NocturneDbContext Context() =>
            TestContexts.Context(database.AppConnectionString, tenant, interceptors: [new MutationAuditInterceptor(Mock.Of<IAuditEntityIdKey>())])
                .AttributedTo(_actor);

        var factory = new SuppliedContextFactory(Context);
        var service = new ClockFaceService(
            factory, new SubjectRepository(factory, AccountLinkRoutes.Off, time: TimeProvider.System), _time, NullLogger<ClockFaceService>.Instance);
        return new Tenant(tenant, service, Context);
    }

    private static async Task<Guid> AddFaceAsync(Tenant tenant, string name = "Bedside")
    {
        await using var db = tenant.Context();
        var face = new ClockFaceEntity { Id = Guid.CreateVersion7(), UserId = Owner, Name = name };
        db.ClockFaces.Add(face);
        await db.SaveChangesAsync(Ct);
        return face.Id;
    }

    private static async Task<ClockFaceEntity> ReadAsync(Tenant tenant, Guid id)
    {
        await using var db = tenant.Context();
        return await db.ClockFaces.AsNoTracking().SingleAsync(cf => cf.Id == id, Ct);
    }

    private DateTime At(TimeSpan offset) => (Start + offset).UtcDateTime;

    /// <summary>A poll as the glucose endpoint makes it: the face as read, then its heartbeat.</summary>
    private static async Task BeatAsync(Tenant tenant, Guid id, bool visible, Guid? screen = null)
    {
        var face = await tenant.Service.GetByIdAsync(id, Ct);
        await tenant.Service.RecordHeartbeatAsync(face!, screen, visible, Ct);
    }

    private static async Task<IReadOnlyList<ClockScreenHeartbeat>> ScreensAsync(Tenant tenant, Guid id) =>
        (await tenant.Service.GetByIdAsync(id, Ct))!.Screens;

    private static async Task<ClockScreenStatus> ScreenAsync(Tenant tenant, Guid id) =>
        (await tenant.Service.GetByUserAsync(Owner, Ct)).Single(f => f.Id == id).Screen;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_first_heartbeat_writes_when_it_was_seen_and_its_screen(bool visible)
    {
        var tenant = await NewTenantAsync();
        var id = await AddFaceAsync(tenant);
        var screen = Guid.NewGuid();

        await BeatAsync(tenant, id, visible, screen);

        (await ReadAsync(tenant, id)).LastSeenAt.Should().Be(At(TimeSpan.Zero));
        (await ScreensAsync(tenant, id)).Should().Equal(new ClockScreenHeartbeat(screen, At(TimeSpan.Zero), visible));
    }

    [Fact]
    public async Task A_hidden_screen_does_not_hide_that_another_shows_the_face()
    {
        var tenant = await NewTenantAsync();
        var id = await AddFaceAsync(tenant);
        var (bedside, phone) = (Guid.NewGuid(), Guid.NewGuid());

        await BeatAsync(tenant, id, visible: true, bedside);
        _time.Advance(TimeSpan.FromSeconds(15));
        await BeatAsync(tenant, id, visible: false, phone);
        var both = await ScreenAsync(tenant, id);
        _time.Advance(TimeSpan.FromSeconds(15));
        await BeatAsync(tenant, id, visible: true, phone);
        var twoOn = await ScreenAsync(tenant, id);
        _time.Advance(TimeSpan.FromSeconds(15));
        await BeatAsync(tenant, id, visible: false, phone);
        _time.Advance(TimeSpan.FromSeconds(15));
        await BeatAsync(tenant, id, visible: false, bedside);
        var asleep = await ScreenAsync(tenant, id);

        (both.State, both.ScreensOn).Should().Be((ClockScreenState.On, 1));
        both.LastSeenAt.Should().Be(At(TimeSpan.FromSeconds(15)));
        (twoOn.State, twoOn.ScreensOn).Should().Be((ClockScreenState.On, 2));
        (asleep.State, asleep.ScreensOn).Should().Be((ClockScreenState.Asleep, 0));
    }

    [Fact]
    public async Task Screens_polling_at_different_times_each_write_every_other_minute()
    {
        var tenant = await NewTenantAsync();
        var id = await AddFaceAsync(tenant);
        var (bedside, phone) = (Guid.NewGuid(), Guid.NewGuid());
        var written = new HashSet<DateTime?>();

        for (var poll = 0; poll < 6; poll++)
        {
            await BeatAsync(tenant, id, visible: true, bedside);
            written.Add((await ReadAsync(tenant, id)).LastSeenAt);
            _time.Advance(TimeSpan.FromSeconds(12));
            await BeatAsync(tenant, id, visible: false, phone);
            written.Add((await ReadAsync(tenant, id)).LastSeenAt);
            _time.Advance(TimeSpan.FromSeconds(18));
        }

        written.Should().HaveCount(4, "in 2 minutes 42 seconds each screen writes at its first poll and once 110 s have passed");
        (await ScreensAsync(tenant, id)).Should().HaveCount(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_heartbeat_in_the_same_state_inside_the_interval_writes_nothing_and_one_after_it_writes(bool visible)
    {
        var tenant = await NewTenantAsync();
        var id = await AddFaceAsync(tenant);
        await BeatAsync(tenant, id, visible);

        _time.Advance(ClockScreenStatus.HeartbeatInterval);
        await BeatAsync(tenant, id, visible);
        var inside = await ReadAsync(tenant, id);

        _time.Advance(TimeSpan.FromSeconds(1));
        await BeatAsync(tenant, id, visible);
        var after = await ReadAsync(tenant, id);

        inside.LastSeenAt.Should().Be(At(TimeSpan.Zero));
        after.LastSeenAt.Should().Be(At(ClockScreenStatus.HeartbeatInterval + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task A_hidden_heartbeat_soon_after_a_visible_one_is_written_and_reads_asleep()
    {
        var tenant = await NewTenantAsync();
        var id = await AddFaceAsync(tenant);
        await BeatAsync(tenant, id, visible: true);

        _time.Advance(TimeSpan.FromSeconds(10));
        await BeatAsync(tenant, id, visible: false);

        (await ReadAsync(tenant, id)).LastSeenAt.Should().Be(At(TimeSpan.FromSeconds(10)));
        (await ScreenAsync(tenant, id)).State.Should().Be(ClockScreenState.Asleep);
    }

    [Fact]
    public async Task A_change_of_state_inside_the_floor_is_not_written_until_the_floor_passes()
    {
        var tenant = await NewTenantAsync();
        var id = await AddFaceAsync(tenant);
        await BeatAsync(tenant, id, visible: true);

        _time.Advance(TimeSpan.FromSeconds(3));
        await BeatAsync(tenant, id, visible: false);
        var inside = await ReadAsync(tenant, id);

        _time.Advance(TimeSpan.FromSeconds(9));
        await BeatAsync(tenant, id, visible: false);
        var after = await ReadAsync(tenant, id);

        inside.LastSeenAt.Should().Be(At(TimeSpan.Zero));
        after.LastSeenAt.Should().Be(At(TimeSpan.FromSeconds(12)));
        (await ScreenAsync(tenant, id)).State.Should().Be(ClockScreenState.Asleep);
    }

    [Fact]
    public async Task The_statement_holds_the_floor_for_a_face_read_before_a_racing_write()
    {
        var tenant = await NewTenantAsync();
        var id = await AddFaceAsync(tenant);
        var readBeforeTheRace = (await tenant.Service.GetByIdAsync(id, Ct))!;
        await BeatAsync(tenant, id, visible: true);

        _time.Advance(TimeSpan.FromSeconds(3));
        await tenant.Service.RecordHeartbeatAsync(readBeforeTheRace, Guid.NewGuid(), visible: false, Ct);

        (await ReadAsync(tenant, id)).LastSeenAt.Should().Be(At(TimeSpan.Zero));
    }

    [Fact]
    public async Task A_visible_heartbeat_soon_after_a_hidden_one_is_written_and_reads_on()
    {
        var tenant = await NewTenantAsync();
        var id = await AddFaceAsync(tenant);
        await BeatAsync(tenant, id, visible: true);
        _time.Advance(TimeSpan.FromSeconds(10));
        await BeatAsync(tenant, id, visible: false);

        _time.Advance(TimeSpan.FromSeconds(10));
        await BeatAsync(tenant, id, visible: true);

        var face = await ReadAsync(tenant, id);
        face.LastSeenAt.Should().Be(At(TimeSpan.FromSeconds(20)));
        (await ScreenAsync(tenant, id)).State.Should().Be(ClockScreenState.On);
    }

    [Fact]
    public async Task The_statement_writes_nothing_when_the_face_was_read_before_a_racing_write()
    {
        var tenant = await NewTenantAsync();
        var id = await AddFaceAsync(tenant);
        var readBeforeTheRace = (await tenant.Service.GetByIdAsync(id, Ct))!;
        await BeatAsync(tenant, id, visible: true);

        _time.Advance(TimeSpan.FromSeconds(10));
        await tenant.Service.RecordHeartbeatAsync(readBeforeTheRace, Guid.NewGuid(), visible: true, Ct);

        var face = await ReadAsync(tenant, id);
        face.LastSeenAt.Should().Be(At(TimeSpan.Zero));
    }

    [Fact]
    public async Task A_heartbeat_moves_no_change_time_and_writes_no_audit_row()
    {
        var tenant = await NewTenantAsync();
        var id = await AddFaceAsync(tenant);
        var before = await ReadAsync(tenant, id);
        var auditRowsBefore = await AuditRowsAsync(tenant);
        auditRowsBefore.Should().BePositive("creating the face is audited, so the count below can move");

        _time.Advance(TimeSpan.FromHours(1));
        await BeatAsync(tenant, id, visible: true);
        _time.Advance(TimeSpan.FromSeconds(10));
        await BeatAsync(tenant, id, visible: false);

        var after = await ReadAsync(tenant, id);
        after.LastSeenAt.Should().Be(At(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(10)));
        after.UpdatedAt.Should().Be(before.UpdatedAt);
        after.SysUpdatedAt.Should().Be(before.SysUpdatedAt);
        (await AuditRowsAsync(tenant)).Should().Be(auditRowsBefore);
    }

    private static async Task<int> AuditRowsAsync(Tenant tenant)
    {
        await using var db = tenant.Context();
        return await db.MutationAuditLog.CountAsync(Ct);
    }

    [Fact]
    public async Task A_heartbeat_does_not_reach_another_tenants_face()
    {
        var owner = await NewTenantAsync();
        var other = await NewTenantAsync();
        var id = await AddFaceAsync(owner);

        await other.Service.RecordHeartbeatAsync(new ClockFace { Id = id }, screen: null, visible: true, Ct);

        var face = await ReadAsync(owner, id);
        face.LastSeenAt.Should().BeNull();
        face.ScreensJson.Should().BeNull();
    }

    [Fact]
    public async Task The_list_reads_each_faces_screen_status()
    {
        var tenant = await NewTenantAsync();
        var never = await AddFaceAsync(tenant, "Never");
        var away = await AddFaceAsync(tenant, "Away");
        var asleep = await AddFaceAsync(tenant, "Asleep");
        var on = await AddFaceAsync(tenant, "On");

        await BeatAsync(tenant, away, visible: true);
        _time.Advance(ClockScreenStatus.PresenceWindow + TimeSpan.FromSeconds(1));
        await BeatAsync(tenant, asleep, visible: false);
        await BeatAsync(tenant, on, visible: true);

        var listed = (await tenant.Service.GetByUserAsync(Owner, Ct)).ToDictionary(f => f.Id, f => f.Screen);

        listed[never].State.Should().Be(ClockScreenState.Never);
        listed[never].LastSeenAt.Should().BeNull();
        listed[away].State.Should().Be(ClockScreenState.Away);
        listed[away].LastSeenAt.Should().Be(At(TimeSpan.Zero));
        listed[asleep].State.Should().Be(ClockScreenState.Asleep);
        listed[on].State.Should().Be(ClockScreenState.On);
    }
}
