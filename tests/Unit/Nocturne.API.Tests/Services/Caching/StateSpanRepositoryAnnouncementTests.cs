using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Tests.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Caching;

/// <summary>
/// A state span write announces exactly one batch naming what it created, updated and deleted, so every
/// subscriber runs once for it. On SQLite, over the real repository and the real publisher.
/// </summary>
[Trait("Category", "Unit")]
public class StateSpanRepositoryAnnouncementTests : IDisposable
{
    private static readonly Guid Tenant = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private const long At = 1_780_000_000_000;
    private static readonly DateTime Start = DateTimeOffset.FromUnixTimeMilliseconds(At).UtcDateTime;

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly TestNocturneDbContextFactory _factory;
    private readonly RecordingRecordChanges _recorded = new();
    private readonly Mock<ITenantCache> _cache = new();
    private readonly List<string> _cleared = [];
    private readonly IAuditContext _audit = new SystemAuditContext();

    public StateSpanRepositoryAnnouncementTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(Tenant);
        _context = _db.CreateContext();
        _factory = new TestNocturneDbContextFactory(_context);
        _cache.Setup(c => c.RemoveFamilyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string family, CancellationToken _) => _cleared.Add(family))
            .Returns(Task.CompletedTask);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private StateSpanRepository Repository(IRecordChangePublisher changes) =>
        new(_factory, Mock.Of<IDuplicateLinker>(), _audit, NullLogger<StateSpanRepository>.Instance, changes);

    private IRecordChangePublisher ExclusionCacheAndRecorder()
    {
        var recorder = new Mock<IRecordChangeSubscriber>();
        recorder.SetupGet(s => s.Stage).Returns(RecordChangeStage.Announce);
        recorder.Setup(s => s.OnChangedAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
            .Returns((RecordsChanged batch, CancellationToken ct) => _recorded.PublishAsync(batch, ct));
        return new RecordChangePublisher(
            [recorder.Object, new DataExclusionRecordChangeSubscriber(new DataExclusionCacheInvalidation(_cache.Object))]);
    }

    private static StateSpan Exclusion(string source) => new()
    {
        Category = StateSpanCategory.DataExclusion,
        State = nameof(DataExclusionState.UserMarked),
        StartTimestamp = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc),
        EndTimestamp = new DateTime(2025, 6, 2, 0, 0, 0, DateTimeKind.Utc),
        Source = source,
    };

    private static StateSpan Illness(string source) =>
        new() { Category = StateSpanCategory.Illness, State = "flu", StartTimestamp = Start, Source = source };

    private static RecordTypeChange StateSpans(RecordsChanged batch) =>
        batch.Changes.Should().ContainSingle(c => c.RecordType == typeof(StateSpan)).Subject;

    [Fact]
    public async Task Replacing_a_source_announces_the_spans_it_purged_beside_the_ones_it_created()
    {
        var repository = Repository(ExclusionCacheAndRecorder());
        await repository.ReplaceBySourceAsync("seed", [Exclusion("seed")], WriteOrigin.Live);
        await repository.ReplaceBySourceAsync("other", [Illness("other")], WriteOrigin.Live);
        _recorded.Clear();

        await repository.ReplaceBySourceAsync("seed", [Illness("seed")], WriteOrigin.Live);

        var change = StateSpans(_recorded.Batches.Should().ContainSingle().Subject);
        change.Created.OfType<StateSpan>().Should().ContainSingle().Which.Category.Should().Be(StateSpanCategory.Illness);
        change.Deleted.OfType<StateSpan>().Should().ContainSingle().Which
            .Category.Should().Be(StateSpanCategory.DataExclusion, "the other source's span is not purged");
    }

    [Fact]
    public async Task A_purged_data_exclusion_clears_the_exclusion_caches()
    {
        var repository = Repository(ExclusionCacheAndRecorder());
        await repository.ReplaceBySourceAsync("seed", [Exclusion("seed")], WriteOrigin.Live);
        _cleared.Clear();

        await repository.ReplaceBySourceAsync("seed", [Illness("seed")], WriteOrigin.Live);

        _cleared.Should().BeEquivalentTo(TenantCacheFamily.Statistics, $"{TenantCacheFamily.EHbA1c}:2025");
    }

    [Fact]
    public async Task Replacing_a_source_with_none_announces_what_it_purged_as_deleted_only()
    {
        var repository = Repository(ExclusionCacheAndRecorder());
        await repository.ReplaceBySourceAsync("seed", [Exclusion("seed")], WriteOrigin.Live);
        _recorded.Clear();

        await repository.ReplaceBySourceAsync("seed", [], WriteOrigin.Live);

        var change = StateSpans(_recorded.Batches.Should().ContainSingle().Subject);
        change.Created.Should().BeEmpty();
        change.Deleted.Should().ContainSingle();
    }

    [Fact]
    public async Task An_upstream_rewrite_through_the_decomposer_announces_one_batch()
    {
        var repository = Repository(_recorded);
        var decomposer = TreatmentDecomposerDoubles.Stored(
            _factory, Mock.Of<IDuplicateLinker>(), _audit,
            stateSpans: new StateSpanService(repository, NullLogger<StateSpanService>.Instance), changes: _recorded);
        await decomposer.DecomposeOneAsync(CareportalExercise(45), WriteOrigin.Live);
        _recorded.Clear();

        var rewritten = await decomposer.RepublishSpansAsync("connector", [CareportalExercise(90)], WriteOrigin.Live);

        rewritten.Should().ContainSingle();
        var change = StateSpans(_recorded.Batches.Should().ContainSingle().Subject);
        change.Updated.OfType<StateSpan>().Should().ContainSingle();
    }

    private static Treatment CareportalExercise(double duration) => new()
    {
        Id = "careportal-1",
        EventType = "Exercise",
        Mills = At,
        DurationOnWire = duration,
        Notes = "Gym",
        EnteredBy = "Nightscout",
        DataSource = "connector",
    };
}
