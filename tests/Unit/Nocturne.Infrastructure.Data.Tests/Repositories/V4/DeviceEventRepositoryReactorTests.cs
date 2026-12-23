using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// Covers the <see cref="IDeviceEventReactor"/> hook on the device-event write chokepoint, which is what
/// makes a site or sensor change advance its tracker. Placing it at the repository rather than at a
/// controller is the point: connector ingest reaches device events through the decomposer and never
/// touches the V4 REST surface, so these tests pin the seam that both paths share.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
[Trait("Category", "DeviceEvent")]
public class DeviceEventRepositoryReactorTests : IDisposable
{
    private static readonly Guid TestTenantId = Guid.Parse("00000000-0000-0000-0000-000000000004");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly RecordingReactor _reactor = new();
    private readonly DeviceEventRepository _repo;

    public DeviceEventRepositoryReactorTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TestTenantId);
        _context = _db.CreateContext();

        _repo = new DeviceEventRepository(
            new TestNocturneDbContextFactory(_context),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<DeviceEventRepository>.Instance,
            changes: null,
            reactor: _reactor);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private static DeviceEvent NewEvent(DeviceEventType eventType = DeviceEventType.SiteChange) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = new DateTime(2026, 9, 11, 10, 43, 30, DateTimeKind.Utc),
        EventType = eventType,
    };

    [Fact]
    public async Task LiveCreate_FiresTheReactor()
    {
        var model = NewEvent();

        await _repo.CreateAsync(model, WriteOrigin.Live);

        _reactor.Created.Should().ContainSingle().Which.EventType.Should().Be(DeviceEventType.SiteChange);
    }

    [Fact]
    public async Task BackfillCreate_DoesNotFireTheReactor()
    {
        // A Nightscout migration replays years of site changes; advancing a tracker for each would
        // leave it on whichever one happened to land last.
        await _repo.CreateAsync(NewEvent(), WriteOrigin.Backfill);

        _reactor.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task BulkLiveCreate_FiresTheReactorOnceWithEveryEvent()
    {
        var events = new[]
        {
            NewEvent(),
            NewEvent(DeviceEventType.SensorChange),
        };

        await _repo.BulkCreateAsync(events, WriteOrigin.Live);

        _reactor.Invocations.Should().Be(1);
        _reactor.Created.Should().HaveCount(2);
    }

    [Fact]
    public async Task BulkBackfillCreate_DoesNotFireTheReactor()
    {
        await _repo.BulkCreateAsync([NewEvent(), NewEvent(DeviceEventType.SensorChange)], WriteOrigin.Backfill);

        _reactor.Created.Should().BeEmpty();
    }

    [Fact]
    public async Task ReactorFailure_DoesNotFailTheWrite()
    {
        var repo = new DeviceEventRepository(
            new TestNocturneDbContextFactory(_context),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<DeviceEventRepository>.Instance,
            changes: null,
            reactor: new ThrowingReactor());

        var model = NewEvent();

        // The event is already committed by the time the reaction runs, so a tracker that fails to
        // advance must not take the ingest of the underlying record down with it.
        var act = async () => await repo.CreateAsync(model, WriteOrigin.Live);

        await act.Should().NotThrowAsync();
        (await repo.GetByIdAsync(model.Id)).Should().NotBeNull();
    }

    [Fact]
    public async Task NoReactorWired_LeavesTheWritePathIntact()
    {
        var repo = new DeviceEventRepository(
            new TestNocturneDbContextFactory(_context),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<DeviceEventRepository>.Instance);

        var model = NewEvent();

        await repo.CreateAsync(model, WriteOrigin.Live);

        (await repo.GetByIdAsync(model.Id)).Should().NotBeNull();
    }

    [Fact]
    public async Task LiveDelete_FiresTheReactorWithTheDeletedEvent()
    {
        var model = NewEvent();
        await _repo.CreateAsync(model, WriteOrigin.Backfill);

        await _repo.DeleteAsync(model.Id, WriteOrigin.Live);

        _reactor.Deleted.Should().ContainSingle().Which.Id.Should().Be(model.Id);
    }

    [Fact]
    public async Task Withdrawal_FiresTheReactorWithTheWithdrawnEventOnly()
    {
        var withdrawn = NewEvent(DeviceEventType.SensorStart);
        withdrawn.DataSource = "inference";
        withdrawn.SyncIdentifier = "inferred";
        var other = NewEvent(DeviceEventType.SensorStart);
        other.DataSource = "xdrip";
        other.SyncIdentifier = "inferred";
        await _repo.CreateAsync(withdrawn, WriteOrigin.Backfill);
        await _repo.CreateAsync(other, WriteOrigin.Backfill);

        await _repo.WithdrawBySyncIdentifierAsync("inference", "inferred", WriteOrigin.Live);

        _reactor.Deleted.Should().ContainSingle().Which.Id.Should().Be(withdrawn.Id);
    }

    [Fact]
    public async Task BackfillDelete_DoesNotFireTheReactor()
    {
        var model = NewEvent();
        await _repo.CreateAsync(model, WriteOrigin.Backfill);

        await _repo.DeleteAsync(model.Id, WriteOrigin.Backfill);

        _reactor.Deleted.Should().BeEmpty();
    }

    [Fact]
    public async Task ReactorFailureOnDelete_DoesNotFailTheDelete()
    {
        var repo = new DeviceEventRepository(
            new TestNocturneDbContextFactory(_context),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<DeviceEventRepository>.Instance,
            changes: null,
            reactor: new ThrowingReactor());
        var model = NewEvent();
        await repo.CreateAsync(model, WriteOrigin.Backfill);

        var act = async () => await repo.DeleteAsync(model.Id, WriteOrigin.Live);

        await act.Should().NotThrowAsync();
        (await repo.GetByIdAsync(model.Id)).Should().BeNull();
    }

    /// <summary>
    /// The relay's copy arrived first and the device's own event leads the group. Deleting the relay's
    /// copy leaves the device's event in place under a new served id: a client is sent it again, but it
    /// was not promoted, so no tracker is replayed.
    /// </summary>
    [Fact]
    public async Task LiveDeleteThatReidentifiesAGroup_SendsItsPrimaryAgainAndReplaysNothing()
    {
        var at = new DateTime(2026, 9, 11, 10, 43, 30, DateTimeKind.Utc);
        DeviceEventEntity Event(string source, string legacyId, bool isDuplicate) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            Timestamp = at,
            EventType = nameof(DeviceEventType.SiteChange),
            DataSource = source,
            LegacyId = legacyId,
            IsDuplicate = isDuplicate,
        };
        var relay = Event(DataSources.GlookoConnector, "glooko-site-1", isDuplicate: true);
        var device = Event(DataSources.DexcomConnector, "pump-site-1", isDuplicate: false);
        _context.DeviceEvents.AddRange(relay, device);
        var canonical = Guid.CreateVersion7();
        _context.LinkedRecords.AddRange(Link(canonical, relay, isPrimary: false), Link(canonical, device, isPrimary: true));
        await _context.SaveChangesAsync();
        device.SysCreatedAt = relay.SysCreatedAt.AddSeconds(1);
        await _context.SaveChangesAsync();
        var changes = new List<RecordsChanged>();
        var publisher = new Mock<IRecordChangePublisher>();
        publisher.Setup(p => p.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
            .Callback<RecordsChanged, CancellationToken>((batch, _) => changes.Add(batch))
            .Returns(Task.CompletedTask);
        var repo = new DeviceEventRepository(
            new TestNocturneDbContextFactory(_context),
            new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(),
            NullLogger<DeviceEventRepository>.Instance,
            publisher.Object,
            _reactor);

        await repo.DeleteFromSourceAsync(DataSources.GlookoConnector, ["glooko-site-1"], WriteOrigin.Live);

        changes.SelectMany(c => c.Changes).SelectMany(c => c.Updated).OfType<DeviceEvent>()
            .Should().ContainSingle().Which.Id.Should().Be(device.Id);
        _reactor.Deleted.Should().ContainSingle().Which.Id.Should().Be(relay.Id);
        _reactor.Replayed.Should().BeEmpty();

        static LinkedRecordEntity Link(Guid canonical, DeviceEventEntity row, bool isPrimary) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = TestTenantId,
            CanonicalId = canonical,
            RecordType = RecordTypeKeys.Key(RecordType.DeviceEvent),
            RecordId = row.Id,
            DataSource = row.DataSource!,
            IsPrimary = isPrimary,
        };
    }

    private sealed class RecordingReactor : IDeviceEventReactor
    {
        public List<DeviceEvent> Created { get; } = [];
        public List<DeviceEvent> Deleted { get; } = [];
        public List<DeviceEvent> Replayed { get; } = [];
        public int Invocations { get; private set; }

        public Task OnCreatedAsync(IReadOnlyList<DeviceEvent> created, CancellationToken ct = default)
        {
            Invocations++;
            Created.AddRange(created);
            return Task.CompletedTask;
        }

        public Task OnDeletedAsync(IReadOnlyList<DeviceEvent> deleted, CancellationToken ct = default)
        {
            Deleted.AddRange(deleted);
            return Task.CompletedTask;
        }

        public Task OnReplayedAsync(IReadOnlyList<DeviceEvent> events, CancellationToken ct = default)
        {
            Replayed.AddRange(events);
            return Task.CompletedTask;
        }

        public Task OnRepickedAsync(IReadOnlyList<DeviceEvent> survivors, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<IReadOnlySet<Guid>> GetReactedAsync(IReadOnlyCollection<Guid> eventIds, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

        public Task<IReadOnlySet<Guid>> GetFollowedAsync(IReadOnlyCollection<Guid> eventIds, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());
    }

    private sealed class ThrowingReactor : IDeviceEventReactor
    {
        public Task OnCreatedAsync(IReadOnlyList<DeviceEvent> created, CancellationToken ct = default) =>
            throw new InvalidOperationException("tracker repository unavailable");

        public Task OnDeletedAsync(IReadOnlyList<DeviceEvent> deleted, CancellationToken ct = default) =>
            throw new InvalidOperationException("tracker repository unavailable");

        public Task OnReplayedAsync(IReadOnlyList<DeviceEvent> events, CancellationToken ct = default) =>
            throw new InvalidOperationException("tracker repository unavailable");

        public Task OnRepickedAsync(IReadOnlyList<DeviceEvent> survivors, CancellationToken ct = default) =>
            throw new InvalidOperationException("tracker repository unavailable");

        public Task<IReadOnlySet<Guid>> GetReactedAsync(IReadOnlyCollection<Guid> eventIds, CancellationToken ct = default) =>
            throw new InvalidOperationException("tracker repository unavailable");

        public Task<IReadOnlySet<Guid>> GetFollowedAsync(IReadOnlyCollection<Guid> eventIds, CancellationToken ct = default) =>
            throw new InvalidOperationException("tracker repository unavailable");
    }
}
