using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Migration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.API.Tests.Migration;

/// <summary>
/// A migration re-run does not re-import a food whose row was erased but whose re-creation block
/// stands, whether the block holds the food's original id or the id it was stored under.
/// </summary>
[Trait("Category", "Unit")]
public class MigrationJobServiceFoodBlockTests
{
    private const string OriginalId = "65f0000000000000000000f1";

    private readonly DbContextOptions<NocturneDbContext> _options = new DbContextOptionsBuilder<NocturneDbContext>()
        .UseInMemoryDatabase($"migration_food_block_{Guid.NewGuid()}")
        .Options;

    private readonly Guid _tenantId = Guid.NewGuid();

    private NocturneDbContext NewContext() => new(_options) { TenantId = _tenantId };

    private string FoodsTable
    {
        get
        {
            using var context = NewContext();
            return context.Model.FindEntityType(typeof(FoodEntity))!.GetTableName()!;
        }
    }

    private async Task BlockAsync(string table, string kind, string key)
    {
        await using var context = NewContext();
        context.RecreationBlocks.Add(new RecreationBlockEntity
        {
            TenantId = _tenantId,
            RecordTable = table,
            KeyKind = kind,
            Key = key,
            DeletedAt = DateTime.UtcNow,
        });
        await context.SaveChangesAsync();
    }

    private async Task<bool> BlockedAsync(string? originalId)
    {
        await using var context = NewContext();
        return await MigrationJob.FoodImportBlockedAsync(context, originalId, "Oats", "food", CancellationToken.None);
    }

    [Fact]
    public async Task ABlockOnTheOriginalId_BlocksTheImport()
    {
        await BlockAsync(FoodsTable, RecreationBlockKind.OriginalId, OriginalId);

        (await BlockedAsync(OriginalId)).Should().BeTrue();
    }

    [Fact]
    public async Task ABlockOnTheStoredId_BlocksTheImport()
    {
        await BlockAsync(FoodsTable, RecreationBlockKind.Id, RecordIdKey.ParseIdToGuid(OriginalId).ToString());

        (await BlockedAsync(OriginalId)).Should().BeTrue();
    }

    [Fact]
    public async Task ABlockOfAnotherTableOrKey_DoesNotBlockTheImport()
    {
        await BlockAsync("notes", RecreationBlockKind.OriginalId, OriginalId);
        await BlockAsync(FoodsTable, RecreationBlockKind.OriginalId, "65f0000000000000000000f2");

        (await BlockedAsync(OriginalId)).Should().BeFalse();
    }
}
