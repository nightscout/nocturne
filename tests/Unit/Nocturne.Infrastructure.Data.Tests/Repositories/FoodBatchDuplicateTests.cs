using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// Foods of one create batch that share an identifier are one food, the last posted, as two
/// sequential creates leave it.
/// </summary>
[Trait("Category", "Unit")]
public class FoodBatchDuplicateTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly FoodRepository _foods;
    private readonly RecordingRecordChanges _published = new();

    public FoodBatchDuplicateTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId, "test");
        _context = _db.CreateContext();
        _foods = new FoodRepository(_context.AsFactory(), NullLogger<FoodRepository>.Instance, _published);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData("5f8d0c1e8a7b4c3d9e5f0101")]
    [InlineData("0192f6a0-7b1e-7c3d-9e5f-000000000102")]
    public async Task TwoFoodsWithOneIdentifier_StoreOneFood_WithTheLaterContent(string id)
    {
        var created = await _foods.CreateFoodAsync(
            [
                new Food { Id = id, Name = "first", Carbs = 10 },
                new Food { Id = id, Name = "second", Carbs = 20 },
            ],
            WriteOrigin.Live);

        var stored = await _context.Foods.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        stored.Should().ContainSingle().Which.Should().Match<FoodEntity>(
            f => f.Name == "second" && f.Carbs == 20);
        created.Select(f => f.Name).Should().Equal("second", "second");
    }

    [Fact]
    public async Task ADuplicateOfAnExistingFood_AndOfItsBatchMate_LeavesTheLastPostedContent()
    {
        const string id = "5f8d0c1e8a7b4c3d9e5f0103";
        await _foods.CreateFoodAsync([new Food { Id = id, Name = "old", Carbs = 1 }], WriteOrigin.Live);

        await _foods.CreateFoodAsync(
            [
                new Food { Id = id, Name = "middle", Carbs = 2 },
                new Food { Id = id, Name = "last", Carbs = 3 },
            ],
            WriteOrigin.Live);

        var stored = await _context.Foods.IgnoreQueryFilters().AsNoTracking().ToListAsync();
        stored.Should().ContainSingle().Which.Name.Should().Be("last");
    }

    [Fact]
    public async Task TwoFoodsWithOneIdentifier_PublishTheStoredFoodOnce()
    {
        const string id = "5f8d0c1e8a7b4c3d9e5f0104";

        await _foods.CreateFoodAsync(
            [
                new Food { Id = id, Name = "first" },
                new Food { Id = id, Name = "second" },
            ],
            WriteOrigin.Live);

        var change = _published.Changes.Should().ContainSingle().Subject;
        change.Created.Should().ContainSingle().Which.Should().BeOfType<Food>().Which.Name.Should().Be("second");
        change.Updated.Should().BeEmpty();
    }

    [Fact]
    public async Task ADeletedFoodPostedTwice_IsPublishedOnce_AsCreated()
    {
        const string id = "5f8d0c1e8a7b4c3d9e5f0105";
        await _foods.CreateFoodAsync([new Food { Id = id, Name = "old" }], WriteOrigin.Live);
        await _foods.DeleteFoodAsync(id, WriteOrigin.Live);
        _published.Clear();

        await _foods.CreateFoodAsync(
            [
                new Food { Id = id, Name = "first" },
                new Food { Id = id, Name = "second" },
            ],
            WriteOrigin.Live);

        var change = _published.Changes.Should().ContainSingle().Subject;
        change.Created.Should().ContainSingle().Which.Should().BeOfType<Food>().Which.Name.Should().Be("second");
        change.Updated.Should().BeEmpty();
    }

    [Fact]
    public async Task ALiveFoodPostedTwice_IsPublishedOnce_AsUpdated()
    {
        const string id = "5f8d0c1e8a7b4c3d9e5f0106";
        await _foods.CreateFoodAsync([new Food { Id = id, Name = "old" }], WriteOrigin.Live);
        _published.Clear();

        await _foods.CreateFoodAsync(
            [
                new Food { Id = id, Name = "first" },
                new Food { Id = id, Name = "second" },
            ],
            WriteOrigin.Live);

        var change = _published.Changes.Should().ContainSingle().Subject;
        change.Updated.Should().ContainSingle().Which.Should().BeOfType<Food>().Which.Name.Should().Be("second");
        change.Created.Should().BeEmpty();
    }
}
