using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A span stored under a uuid is found, and written over, by either case of the uuid.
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

    private async Task StoreAsync(string legacyId, string state)
    {
        _context.StateSpans.Add(new StateSpanEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            Category = nameof(StateSpanCategory.Override),
            State = state,
            StartTimestamp = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc),
            Source = "loop",
            LegacyId = legacyId,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASpanStoredUnderAUuidIsFoundByEitherCaseBesideAnUnrelatedSpan(bool sentUpper)
    {
        await StoreAsync("1c9f0a8b-2d3e-4f5a-9b0c-1d2e3f4a5b6c", "Unrelated");
        await StoreAsync(Uuid, "Wanted");

        var found = await _spans.GetStateSpanByIdAsync(sentUpper ? Uuid.ToUpperInvariant() : Uuid);

        found!.State.Should().Be("Wanted");
        found.OriginalId.Should().Be(Uuid);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUpsertOfAUuidInEitherCaseWritesTheSpanStoredUnderIt(bool sentUpper)
    {
        await StoreAsync(Uuid, "First");

        var written = await _spans.BulkUpsertAsync([new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = "Edited",
            StartTimestamp = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc),
            OriginalId = sentUpper ? Uuid.ToUpperInvariant() : Uuid,
            Source = "loop",
        }], WriteOrigin.Live);

        written.Should().ContainSingle();
        (await _context.StateSpans.AsNoTracking().Select(s => s.State).ToListAsync()).Should().Equal("Edited");
    }
}
