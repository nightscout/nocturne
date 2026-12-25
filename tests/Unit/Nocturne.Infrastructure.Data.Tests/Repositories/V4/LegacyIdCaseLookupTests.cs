using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// A save stores a uuid legacy id in lower case and any other legacy id as sent, and a lookup by a client's
/// uuid finds the row in either case of it, whether the row was stored in lower case or, before the backfill
/// job reached it, in upper case.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class LegacyIdCaseLookupTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000005");

    private const string Uuid = "abcdef12-3456-4789-8abc-def012345678";

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly BGCheckRepository _bgChecks;

    public LegacyIdCaseLookupTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _bgChecks = new BGCheckRepository(
            new TestNocturneDbContextFactory(_context), new Mock<IDuplicateLinker>().Object,
            new TestAuditActor(), NullLogger<BGCheckRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task AnInsertStoresAUuidInLowerCaseAndAnyOtherIdAsSent()
    {
        string[] sent = [Uuid.ToUpperInvariant(), Uuid.Replace("-", "").ToUpperInvariant(), "507F1F77BCF86CD799439011", "Uploader-ABC"];
        foreach (var legacyId in sent)
            Seed(legacyId, deleted: false);

        (await StoredAsync()).Should().BeEquivalentTo(
            Uuid, Uuid.Replace("-", ""), "507F1F77BCF86CD799439011", "Uploader-ABC");
    }

    [Fact]
    public async Task AnUpdateThatSetsAUuidStoresItInLowerCase()
    {
        var row = Seed("Uploader-ABC", deleted: false);
        var tracked = await _context.BGChecks.SingleAsync(e => e.Id == row.Id);
        tracked.LegacyId = Uuid.ToUpperInvariant();
        await _context.SaveChangesAsync();

        (await StoredAsync()).Should().Equal(Uuid);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ALiveRowIsFoundByEitherCaseOfItsUuid_AndReadInLowerCase(bool storedUpper, bool sentUpper)
    {
        var row = Seed(Uuid, deleted: false, storedUpper);
        var sent = sentUpper ? Uuid.ToUpperInvariant() : Uuid;

        (await _bgChecks.GetByLegacyIdAsync(sent))!.LegacyId.Should().Be(Uuid);
        (await _bgChecks.GetByLegacyIdsAsync([sent])).Select(r => r.Id).Should().Equal(row.Id);
        (await _context.BGChecks.AsNoTracking().SingleAsync()).LegacyId.Should().Be(Uuid, "a row is read in lower case");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ADeletedRowIsATombstoneUnderEitherCaseOfItsUuid(bool storedUpper, bool sentUpper)
    {
        Seed("Uploader-ABC", deleted: true);
        var row = Seed(Uuid, deleted: true, storedUpper);
        var sent = sentUpper ? Uuid.ToUpperInvariant() : Uuid;

        (await _bgChecks.GetTombstonesAsync(sent)).Select(t => t.Id).Should().Equal(row.Id);
        (await _bgChecks.GetDeletedLegacyIdsAsync([sent])).Should().Equal(Uuid);
    }

    [Fact]
    public async Task AnIdThatIsNoUuidIsMatchedOnlyInTheCaseItWasSent()
    {
        Seed("Uploader-ABC", deleted: false);

        (await _bgChecks.GetByLegacyIdAsync("uploader-abc")).Should().BeNull();
        (await _bgChecks.GetByLegacyIdAsync("Uploader-ABC")).Should().NotBeNull();
    }

    [Fact]
    public async Task ARecreationBlockIsHeldUnderEitherCaseOfAUuidLegacyId_AndAnyOtherKindOfKeyOnlyAsSent()
    {
        var table = Table;
        foreach (var kind in new[] { RecreationBlockKind.LegacyId, RecreationBlockKind.OriginalId })
            _context.RecreationBlocks.Add(new RecreationBlockEntity { TenantId = TenantId, RecordTable = table, KeyKind = kind, Key = Uuid.ToUpperInvariant() });
        await _context.SaveChangesAsync();

        (await _context.HeldKeysAsync<BGCheckEntity>(RecreationBlockKind.LegacyId, [Uuid])).Should().Equal(Uuid);
        (await _context.HeldKeysAsync<BGCheckEntity>(RecreationBlockKind.OriginalId, [Uuid])).Should().BeEmpty();
    }

    [Fact]
    public async Task ARecordErasedDownToItsBlockStillCountsAsDeleted()
    {
        _context.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = TenantId, RecordTable = Table, KeyKind = RecreationBlockKind.LegacyId, Key = "Uploader-ABC",
        });
        await _context.SaveChangesAsync();

        (await _bgChecks.GetDeletedLegacyIdsAsync(["Uploader-ABC", "Uploader-DEF"])).Should().Equal("Uploader-ABC");
    }

    private BGCheckEntity Seed(string legacyId, bool deleted, bool storedUpper = false)
    {
        var entity = new BGCheckEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantId,
            LegacyId = legacyId,
            DataSource = "meter",
            CorrelationId = Guid.CreateVersion7(),
            Timestamp = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc),
            Glucose = 100,
            DeletedAt = deleted ? DateTime.UtcNow : null,
        };
        _context.BGChecks.Add(entity);
        _context.SaveChanges();
        _context.ChangeTracker.Clear();
        if (storedUpper)
            _context.Database.ExecuteSqlRaw(
                $"UPDATE {Table} SET legacy_id = upper(legacy_id) WHERE legacy_id = {{0}}", LegacyIdCase.Stored(legacyId)!);
        return entity;
    }

    private string Table => _context.Model.FindEntityType(typeof(BGCheckEntity))!.GetTableName()!;

    private Task<List<string>> StoredAsync() =>
        _context.Database.SqlQueryRaw<string>($"SELECT legacy_id AS \"Value\" FROM {Table}").ToListAsync();
}
