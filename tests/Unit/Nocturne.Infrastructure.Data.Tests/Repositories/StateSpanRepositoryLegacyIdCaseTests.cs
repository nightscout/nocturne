using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A span stored under the upper case of a uuid before the legacy id backfill reached it is found by either
/// case of the uuid, and two live spans holding one uuid in two cases resolve to the one that arrived first.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class StateSpanRepositoryLegacyIdCaseTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-00000000000c");
    private const string Uuid = "0b8e9f7a-1c2d-4e3f-8a9b-0c1d2e3f4a5b";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly StateSpanRepository _spans;

    public StateSpanRepositoryLegacyIdCaseTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _spans = new StateSpanRepository(
            new TestNocturneDbContextFactory(_context), new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(), NullLogger<StateSpanRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private int _stored;

    /// <summary>The id of the nth span stored: later spans sort after earlier ones in text and in byte order.</summary>
    private Guid NextId() => new($"01950000-0000-7000-8000-{++_stored:D12}");

    private async Task<Guid> StoreAsync(string legacyId, string state, bool storedUpper = false, Guid? id = null)
    {
        var span = new StateSpanEntity
        {
            Id = id ?? NextId(),
            TenantId = TenantId,
            Category = nameof(StateSpanCategory.Override),
            State = state,
            StartTimestamp = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc),
            Source = "loop",
            LegacyId = storedUpper ? "pending-" + Guid.NewGuid() : legacyId,
        };
        _context.StateSpans.Add(span);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
        if (storedUpper)
            await _context.Database.ExecuteSqlRawAsync(
                "UPDATE state_spans SET original_id = {0} WHERE id = {1}", legacyId.ToUpperInvariant(), span.Id);
        return span.Id;
    }

    private Task<int> ArriveTogetherAsync() => _context.Database.ExecuteSqlRawAsync(
        "UPDATE state_spans SET sys_created_at = (SELECT min(sys_created_at) FROM state_spans)");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASpanStoredUnderTheUpperCaseOfAUuidIsFoundBesideAnUnrelatedSpan(bool sentUpper)
    {
        await StoreAsync("1c9f0a8b-2d3e-4f5a-9b0c-1d2e3f4a5b6c", "Unrelated");
        await StoreAsync(Uuid, "Wanted", storedUpper: true);

        var found = await _spans.GetStateSpanByIdAsync(sentUpper ? Uuid.ToUpperInvariant() : Uuid);

        found!.State.Should().Be("Wanted");
        found.OriginalId.Should().Be(Uuid);
    }

    [Fact]
    public async Task TwoLiveSpansUnderOneUuidInTwoCasesAreUpdatedThroughTheOneThatArrivedFirst()
    {
        await StoreAsync(Uuid, "First", storedUpper: true);
        await StoreAsync(Uuid, "Second");
        await ArriveTogetherAsync();

        var updated = await _spans.UpdateStateSpansAsync([new StateSpan
        {
            Id = Uuid.ToUpperInvariant(),
            Category = StateSpanCategory.Override,
            State = "Edited",
            StartTimestamp = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc),
            Source = "loop",
        }], WriteOrigin.Live);

        updated.Should().ContainSingle().Which.Should().NotBeNull();
        (await _context.StateSpans.AsNoTracking().OrderBy(s => s.Id).Select(s => s.State).ToListAsync())
            .Should().Equal(["Edited", "Second"], "spans that arrived together are told apart by id");
    }

    [Fact]
    public async Task TwoLiveSpansUnderOneUuidAreUpdatedThroughTheOneThatArrivedFirstWhicheverIdItHas()
    {
        await StoreAsync(Uuid, "First", storedUpper: true, id: new Guid("ffffffff-0000-7000-8000-000000000001"));
        await StoreAsync(Uuid, "Second", id: new Guid("00000000-0000-7000-8000-000000000001"));
        await _context.Database.ExecuteSqlRawAsync(
            "UPDATE state_spans SET sys_created_at = '2026-03-01 12:00:00' WHERE state = 'First'");
        await _context.Database.ExecuteSqlRawAsync(
            "UPDATE state_spans SET sys_created_at = '2026-03-01 12:00:05' WHERE state = 'Second'");

        await _spans.UpdateStateSpansAsync([new StateSpan
        {
            Id = Uuid.ToUpperInvariant(),
            Category = StateSpanCategory.Override,
            State = "Edited",
            StartTimestamp = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc),
            Source = "loop",
        }], WriteOrigin.Live);

        (await _context.StateSpans.AsNoTracking().OrderBy(s => s.Id).Select(s => s.State).ToListAsync())
            .Should().Equal("Second", "Edited");
    }

    [Fact]
    public async Task AnUpsertOfAUuidHeldInTwoCasesWritesTheSpanThatArrivedFirst()
    {
        await StoreAsync(Uuid, "First", storedUpper: true);
        await StoreAsync(Uuid, "Second");
        await ArriveTogetherAsync();

        var written = await _spans.BulkUpsertAsync([new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = "Edited",
            StartTimestamp = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc),
            OriginalId = Uuid,
            Source = "loop",
        }], WriteOrigin.Live);

        written.Should().ContainSingle();
        (await _context.StateSpans.AsNoTracking().OrderBy(s => s.Id).Select(s => s.State).ToListAsync())
            .Should().Equal("Edited", "Second");
    }
}
