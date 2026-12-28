using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// The suspends and resumes stored under a legacy id, as the suspension fold reads them around a batch:
/// those dated in the window and every one at the first date after it, of those stored by a time when one is given.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
[Trait("Category", "DeviceEvent")]
public class DeviceEventRepositoryKeyedTimelineTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000005");
    private static readonly DateTime T0 = new(2026, 8, 1, 6, 0, 0, DateTimeKind.Utc);
    private static readonly DeviceEventType[] Folded = [DeviceEventType.PumpSuspend, DeviceEventType.PumpResume];

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(T0));
    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly DeviceEventRepository _repo;

    public DeviceEventRepositoryKeyedTimelineTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId).WithClock(_clock);
        _context = _db.CreateContext();
        _repo = new DeviceEventRepository(
            new TestNocturneDbContextFactory(_context),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<DeviceEventRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task ReadsTheWindow_AndEveryEventAtTheFirstDateAfterIt()
    {
        Seed("before", -10);
        Seed("from", 0);
        Seed("inside", 30, DeviceEventType.PumpResume);
        Seed("through", 60);
        Seed("next", 90, DeviceEventType.PumpResume);
        Seed("next-too", 90);
        Seed("later", 120);

        var read = await _repo.GetKeyedTimelineAsync(T0, T0.AddMinutes(60), Folded);

        read.Select(e => e.LegacyId).Should().BeEquivalentTo(["from", "inside", "through", "next", "next-too"]);
    }

    [Fact]
    public async Task GivenAStoredByTime_ReadsOnlyTheEventsStoredByThen()
    {
        Seed("stored-then", 0, storedAfter: TimeSpan.Zero);
        Seed("stored-after", 30, storedAfter: TimeSpan.FromHours(1));

        var read = await _repo.GetKeyedTimelineAsync(T0, T0.AddMinutes(60), Folded, storedBy: T0);

        read.Select(e => e.LegacyId).Should().Equal("stored-then");
    }

    [Fact]
    public async Task ReadsTheSuspendsAndResumesOfTreatmentsAndConnectors_ButNotThoseMirroredWithTheirSpans()
    {
        Seed("folded", 0);
        Seed("site-change", 10, DeviceEventType.SiteChange);
        Seed("connector", 20, correlated: false, source: DataSources.TConnectSyncConnector);
        Seed("mirrored", 25, source: DataSources.NocturneRemoteConnector);
        Seed(null, 30);
        Seed("", 40);

        var timeline = await _repo.GetKeyedTimelineAsync(T0, T0.AddMinutes(60), Folded);
        var arrivals = await _repo.GetKeyedArrivalsAsync(T0, null, Folded, 10);

        timeline.Select(e => e.LegacyId).Should().BeEquivalentTo(["folded", "connector"]);
        arrivals.Select(a => a.LegacyId).Should().BeEquivalentTo(["folded", "connector"]);
    }

    [Fact]
    public async Task TheArrivalsRead_StartsAtItsFrom()
    {
        Seed("before", -10);
        Seed("from", 0);

        var arrivals = await _repo.GetKeyedArrivalsAsync(T0, null, Folded, 10);

        arrivals.Select(a => a.LegacyId).Should().Equal("from");
    }

    /// <summary>
    /// The first resume after each time asked, strictly after it, other than those left out, of those stored by a
    /// time when one is given, and of the ones the fold reads.
    /// </summary>
    [Fact]
    public async Task TheFirstResumeRead_ReadsTheFirstKeyedResumeAfterEachTime()
    {
        Seed("suspend", 5);
        Seed("site-change", 6, DeviceEventType.SiteChange);
        Seed("mirrored", 7, DeviceEventType.PumpResume, source: DataSources.NocturneRemoteConnector);
        Seed("", 8, DeviceEventType.PumpResume);
        var left = Seed("left-out", 9, DeviceEventType.PumpResume);
        Seed("first", 10, DeviceEventType.PumpResume);
        Seed("second", 20, DeviceEventType.PumpResume);
        Seed("stored-later", 15, DeviceEventType.PumpResume, storedAfter: TimeSpan.FromHours(1));

        var read = await _repo.GetFirstKeyedAfterAsync(
            DeviceEventType.PumpResume, [T0, T0.AddMinutes(10), T0.AddMinutes(10), T0.AddMinutes(30)], [left], storedBy: T0);

        read.Select(e => e.LegacyId).Should().BeEquivalentTo(["first", "second"]);
        (await _repo.GetFirstKeyedAfterAsync(DeviceEventType.PumpResume, [], [])).Should().BeEmpty();
    }

    [Fact]
    public async Task TheFirstResumeRead_OfResumesDatedTogether_ReadsTheLowerId()
    {
        var ids = new[] { Seed("a", 10, DeviceEventType.PumpResume), Seed("b", 10, DeviceEventType.PumpResume) };

        var read = await _repo.GetFirstKeyedAfterAsync(DeviceEventType.PumpResume, [T0], []);

        read.Should().ContainSingle().Which.Id.Should().Be(ids.Min());
    }

    private Guid Seed(
        string? legacyId, int minutes, DeviceEventType type = DeviceEventType.PumpSuspend, bool correlated = true,
        TimeSpan? storedAfter = null, string? source = null)
    {
        _clock.SetUtcNow(new DateTimeOffset(T0 + (storedAfter ?? TimeSpan.Zero)));
        var id = Guid.CreateVersion7();
        _context.DeviceEvents.Add(new DeviceEventEntity
        {
            Id = id,
            TenantId = TenantId,
            Timestamp = T0.AddMinutes(minutes),
            EventType = type.ToString(),
            LegacyId = legacyId,
            CorrelationId = correlated ? Guid.NewGuid() : null,
            DataSource = source,
        });
        _context.SaveChanges();
        return id;
    }
}
