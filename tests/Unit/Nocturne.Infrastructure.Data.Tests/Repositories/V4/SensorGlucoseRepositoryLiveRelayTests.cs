using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// Home Assistant automations act on the readings the live relay sends as current, so it sends only
/// those newer than the tenant's last reading, and a reading dated past
/// <see cref="DeviceClockSkew.LatestCredible"/> is stored but never relayed.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
[Trait("Category", "SensorGlucose")]
public class SensorGlucoseRepositoryLiveRelayTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000004");
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly NocturneDbContext _context;
    private readonly FakeTimeProvider _clock = new(Now);
    private readonly List<IReadOnlyList<SensorGlucose>> _broadcasts = [];
    private readonly Exposed _repository;

    public SensorGlucoseRepositoryLiveRelayTests()
    {
        _context = _db.CreateContext();
        var broadcaster = new Mock<IGlucoseReadingBroadcaster>();
        broadcaster
            .Setup(b => b.BroadcastAsync(It.IsAny<IReadOnlyList<SensorGlucose>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<SensorGlucose>, CancellationToken>((readings, _) => _broadcasts.Add(readings))
            .Returns(Task.CompletedTask);
        _repository = new Exposed(new TestNocturneDbContextFactory(_context), _clock, broadcaster.Object);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class Exposed(INocturneDbContextFactory contexts, TimeProvider time, IGlucoseReadingBroadcaster broadcaster)
        : SensorGlucoseRepository(
            contexts, Mock.Of<IDuplicateLinker>(), new TestAuditActor(), NullLogger<SensorGlucoseRepository>.Instance, time,
            readingBroadcaster: broadcaster)
    {
        public Task Relay(IReadOnlyList<SensorGlucose> readings) => OnLiveVisibleCreatedAsync(readings, CancellationToken.None);
    }

    private IEnumerable<double> Relayed => _broadcasts.SelectMany(b => b).Select(r => r.Mgdl);

    private static SensorGlucose Reading(TimeSpan fromNow, double mgdl) => new()
    {
        Id = Guid.CreateVersion7(),
        Mgdl = mgdl,
        Timestamp = (Now + fromNow).UtcDateTime,
        DataSource = "test-source",
    };

    [Fact]
    public async Task A_reading_dated_hours_ahead_is_stored_but_only_the_current_one_is_relayed()
    {
        var created = await _repository.BulkCreateAsync(
            [Reading(TimeSpan.FromHours(3), 300), Reading(TimeSpan.FromMinutes(-1), 120)], WriteOrigin.Live);

        created.Should().HaveCount(2);
        Relayed.Should().Equal(120);
    }

    [Fact]
    public async Task A_reading_inside_the_tolerance_is_relayed()
    {
        await _repository.BulkCreateAsync([Reading(TimeSpan.FromMinutes(4), 130)], WriteOrigin.Live);

        Relayed.Should().Equal(130);
    }

    [Fact]
    public async Task A_reading_exactly_at_the_bound_is_relayed_and_one_a_millisecond_past_it_is_not()
    {
        await _repository.Relay(
            [Reading(DeviceClockSkew.Tolerance, 140), Reading(DeviceClockSkew.Tolerance + TimeSpan.FromMilliseconds(1), 150)]);

        Relayed.Should().Equal(140);
    }

    [Fact]
    public async Task Nothing_is_relayed_when_the_only_reading_is_past_the_bound()
    {
        await _repository.BulkCreateAsync([Reading(TimeSpan.FromHours(3), 300)], WriteOrigin.Live);

        _broadcasts.Should().BeEmpty();
    }

    [Fact]
    public async Task One_bound_holds_for_the_whole_batch()
    {
        _clock.AutoAdvanceAmount = TimeSpan.FromMinutes(2);

        await _repository.Relay([Reading(TimeSpan.FromMinutes(5), 140), Reading(TimeSpan.FromMinutes(6), 150)]);

        Relayed.Should().Equal(140);
    }

    [Fact]
    public async Task Only_readings_newer_than_the_tenants_last_reading_are_relayed()
    {
        await _repository.BulkCreateAsync([Reading(TimeSpan.FromMinutes(-10), 110)], WriteOrigin.Live);
        _broadcasts.Clear();

        await _repository.Relay([Reading(TimeSpan.FromMinutes(-10), 111), Reading(TimeSpan.FromMinutes(-5), 115)]);

        Relayed.Should().Equal(115);
    }
}
