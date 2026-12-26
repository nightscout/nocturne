using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// A food row keeps the source it was stored under. A pull that publishes it again is answered, and so
/// announced, as the pull's, and an edit from a client cannot change it.
/// </summary>
[Trait("Category", "Unit")]
public class FoodRepositorySourceTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _context;
    private readonly FoodRepository _foods;

    public FoodRepositorySourceTests()
    {
        _db = TestDbContextFactory.CreateSqliteWithTenant(
            TenantId, "test", new MutationAuditInterceptor());
        _context = _db.CreateContext();
        _foods = new FoodRepository(_context.AsFactory(), NullLogger<FoodRepository>.Instance);
    }

    public void Dispose()
    {
        _context.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task AFood_IsNewHereOnlyWhenItsFirstCreateAnswersIt()
    {
        var food = new Food { Id = "65a1b2c3d4e5f60718293a4b", Name = "Oats", Carbs = 30 };

        (await _foods.CreateFoodAsync([food, food], WriteOrigin.Live)).Should().OnlyContain(f => f.IsNewHere);
        (await _foods.CreateFoodAsync([food], WriteOrigin.Live)).Single().IsNewHere.Should().BeFalse();
        (await _foods.UpdateFoodAsync(food.Id, food))!.IsNewHere.Should().BeFalse();
        await _foods.DeleteFoodAsync(food.Id, WriteOrigin.Live);
        (await _foods.CreateFoodAsync([food], WriteOrigin.Live)).Single().IsNewHere.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("myfitnesspal-connector")]
    public async Task APublishedFoodMatchingAStoredRow_IsAnsweredAsThePullsAndLeavesTheStoredSource(string? stored)
    {
        var id = Guid.CreateVersion7();
        _context.Foods.Add(new FoodEntity { Id = id, TenantId = TenantId, Name = "Oats", Carbs = 30, ExternalSource = stored });
        await _context.SaveChangesAsync();

        var written = (await _foods.CreateFoodAsync(
            [new Food { Id = id.ToString(), Name = "Oats", Carbs = 30, DataSource = DataSources.NightscoutConnector }],
            WriteOrigin.Live)).Single();

        written.DataSource.Should().Be(DataSources.NightscoutConnector);
        (await _foods.GetFoodByIdAsync(id.ToString()))!.DataSource.Should().Be(stored);
    }

    [Fact]
    public async Task AFoodPublishedWithNoSourceMatchingAStoredRow_IsAnsweredWithTheStoredSource()
    {
        var id = Guid.CreateVersion7();
        _context.Foods.Add(new FoodEntity { Id = id, TenantId = TenantId, Name = "Oats", Carbs = 30, ExternalSource = "myfitnesspal-connector" });
        await _context.SaveChangesAsync();

        var written = (await _foods.CreateFoodAsync(
            [new Food { Id = id.ToString(), Name = "Oats", Carbs = 30 }], WriteOrigin.Live)).Single();

        written.DataSource.Should().Be("myfitnesspal-connector");
    }

    [Theory]
    [InlineData(null, "nightscout-connector")]
    [InlineData("myfitnesspal-connector", null)]
    [InlineData("myfitnesspal-connector", "")]
    public async Task AnEditFromAClient_DoesNotChangeTheStoredSource(string? stored, string? sent)
    {
        var id = Guid.CreateVersion7();
        _context.Foods.Add(new FoodEntity { Id = id, TenantId = TenantId, Name = "Oats", Carbs = 30, ExternalSource = stored });
        await _context.SaveChangesAsync();

        var updated = await _foods.UpdateFoodAsync(id.ToString(), new Food { Name = "Porridge", Carbs = 28, DataSource = sent });

        updated!.DataSource.Should().Be(stored);
        (await _foods.GetFoodByIdAsync(id.ToString()))!.DataSource.Should().Be(stored);
    }
}
