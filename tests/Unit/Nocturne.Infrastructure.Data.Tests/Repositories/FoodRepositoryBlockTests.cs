using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A food whose row was erased leaves a block under its client id and the id it was stored under: a
/// create of either is answered as given and stores nothing, and the probe reports it as deleted.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class FoodRepositoryBlockTests : IDisposable
{
    private const string ObjectId = "5f8d0d55b54764421b7156c3";

    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly FoodRepository _foods;

    public FoodRepositoryBlockTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
        _context = _db.CreateContext();
        _foods = new FoodRepository(_context.AsFactory(), NullLogger<FoodRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task BlockAsync(string table, string kind, string key)
    {
        _context.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = TenantId,
            RecordTable = table,
            KeyKind = kind,
            Key = key,
            DeletedAt = DateTime.UtcNow,
        });
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task CreateFoodAsync_ABlockedOriginalId_StoresNothing()
    {
        await BlockAsync("foods", RecreationBlockKind.OriginalId, ObjectId);

        var written = await _foods.CreateFoodAsync([new Food { Id = ObjectId, Name = "Apple" }], WriteOrigin.Live);

        written.Should().ContainSingle().Which.Name.Should().Be("Apple");
        _context.Foods.IncludingDeleted().Should().BeEmpty();
    }

    [Fact]
    public async Task CreateFoodAsync_ABlockedStoredId_StoresNothing()
    {
        var id = Guid.CreateVersion7();
        await BlockAsync("foods", RecreationBlockKind.Id, id.ToString());

        await _foods.CreateFoodAsync([new Food { Id = id.ToString(), Name = "Apple" }], WriteOrigin.Live);

        _context.Foods.IncludingDeleted().Should().BeEmpty();
    }

    [Fact]
    public async Task CreateFoodAsync_ABlockOfAnotherTable_StoresTheFood()
    {
        await BlockAsync("notes", RecreationBlockKind.OriginalId, ObjectId);

        await _foods.CreateFoodAsync([new Food { Id = ObjectId, Name = "Apple" }], WriteOrigin.Live);

        _context.Foods.Should().ContainSingle();
    }

    [Fact]
    public async Task GetStoredIdsAsync_ABlockedId_IsStoredAndDeleted()
    {
        await BlockAsync("foods", RecreationBlockKind.OriginalId, ObjectId);

        var stored = await _foods.GetStoredIdsAsync([ObjectId, "5f8d0d55b54764421b7156ff"]);

        stored.Should().Equal(new Dictionary<string, bool> { [ObjectId] = true });
    }

    [Fact]
    public async Task GetStoredIdsAsync_AnIdWhoseStoredKeyIsBlocked_IsStoredAndDeleted()
    {
        await BlockAsync("foods", RecreationBlockKind.Id, RecordIdKey.ParseIdToGuid(ObjectId).ToString());

        var stored = await _foods.GetStoredIdsAsync([ObjectId, "5f8d0d55b54764421b7156ff"]);

        stored.Should().Equal(new Dictionary<string, bool> { [ObjectId] = true });
    }
}
