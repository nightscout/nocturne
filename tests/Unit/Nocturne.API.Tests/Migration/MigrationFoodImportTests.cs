using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Migration;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;
using Xunit;

namespace Nocturne.API.Tests.Migration;

/// <summary>
/// A Nightscout migration re-run meets the foods an earlier run imported; what it may do to them
/// follows the connector import's rule for deleted rows.
/// </summary>
[Trait("Category", "Unit")]
public class MigrationFoodImportTests
{
    private const string OriginalId = "65f0000000000000000000f1";

    private readonly DbContextOptions<NocturneDbContext> _options = new DbContextOptionsBuilder<NocturneDbContext>()
        .UseInMemoryDatabase($"migration_food_import_{Guid.NewGuid()}")
        .Options;

    private readonly Guid _tenantId = Guid.NewGuid();

    private NocturneDbContext NewContext() => new(_options) { TenantId = _tenantId };

    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task FoodImportBlocked_BlocksALiveOrUserDeletedFood_NotASystemSweptOne(bool? deletedByUser, bool blocked)
    {
        await using (var context = NewContext())
        {
            var food = new FoodEntity
            {
                Id = Guid.CreateVersion7(),
                OriginalId = OriginalId,
                Type = "food",
                Name = "Oats",
                Carbs = 30,
            };
            context.Foods.Add(food);
            if (deletedByUser is { } byUser)
            {
                food.DeletedAt = DateTime.UtcNow;
                context.Entry(food).Property("DeletedByUser").CurrentValue = byUser;
            }

            await context.SaveChangesAsync();
        }

        await using var readContext = NewContext();
        (await MigrationJob.FoodImportBlockedAsync(readContext, OriginalId, "Oats", "food", CancellationToken.None))
            .Should().Be(blocked);
        (await MigrationJob.FoodImportBlockedAsync(readContext, null, "Oats", "food", CancellationToken.None))
            .Should().Be(blocked, "a food without an id is matched by name and type");
    }

    /// <summary>A stored name as long as its column may be the cut of another name, so it holds no other food.</summary>
    [Theory]
    [InlineData(498, true)]
    [InlineData(499, false)]
    [InlineData(500, false)]
    [InlineData(520, false)]
    public async Task FoodImportBlocked_MatchesAFoodByNameOnlyWhenTheStoredNameIsWhole(int length, bool blocked)
    {
        var name = new string('a', length);
        await using (var context = NewContext())
        {
            context.Foods.Add(new FoodEntity
            {
                Id = Guid.CreateVersion7(),
                OriginalId = OriginalId,
                Type = "food",
                Name = name,
                Carbs = 30,
            });
            await context.SaveChangesAsync();
        }

        await using var readContext = NewContext();
        (await MigrationJob.FoodImportBlockedAsync(readContext, null, name, "food", CancellationToken.None))
            .Should().Be(blocked);
        (await MigrationJob.FoodImportBlockedAsync(readContext, OriginalId, name, "food", CancellationToken.None))
            .Should().BeTrue("its id holds it");
    }

    [Fact]
    public async Task An_api_migration_stores_two_foods_whose_long_names_are_cut_to_the_same_text()
    {
        var start = new string('a', 500);
        await using var provider = MigrationJobHarness.BuildProvider(MigrationJobHarness.Serving(
            "/api/v1/food.json",
            $$"""[{"_id":"65f0000000000000000000f1","name":"{{start}}-one","type":"food"},{"_id":"65f0000000000000000000f2","name":"{{start}}-two","type":"food"}]"""));

        await MigrationJobHarness.RunAsync(provider, onCreated: null, ["food"], tenantId: _tenantId);
        (await FoodsAsync(provider)).Should().Be((2, 0));

        await MigrationJobHarness.RunAsync(provider, onCreated: null, ["food"], tenantId: _tenantId);
        (await FoodsAsync(provider)).Should().Be((2, 0), "each is held under its id");
    }

    [Theory]
    [InlineData(true, $$"""[{"_id":"{{OriginalId}}","name":"Renamed oats","type":"food"}]""", 0)]
    [InlineData(true, """[{"name":"Oats","type":"food"}]""", 0)]
    [InlineData(false, $$"""[{"_id":"{{OriginalId}}","name":"Oats","type":"food"}]""", 1)]
    public async Task An_api_migration_rerun_does_not_recreate_a_food_the_user_deleted(
        bool deletedByUser, string source, int liveAfter)
    {
        await using var provider = MigrationJobHarness.BuildProvider(MigrationJobHarness.Serving("/api/v1/food.json", source));
        using (var scope = provider.CreateScope())
        {
            await using var context = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>()
                .CreateForTenantAsync(_tenantId);
            var food = new FoodEntity
            {
                Id = Guid.CreateVersion7(),
                OriginalId = OriginalId,
                Type = "food",
                Name = "Oats",
                Carbs = 30,
                DeletedAt = DateTime.UtcNow,
            };
            context.Foods.Add(food);
            context.Entry(food).Property("DeletedByUser").CurrentValue = deletedByUser;
            await context.SaveChangesAsync();
        }

        var status = await MigrationJobHarness.RunAsync(provider, onCreated: null, ["food"], tenantId: _tenantId);

        status.CollectionProgress["food"].DocumentsFailed.Should().Be(0);
        using var readScope = provider.CreateScope();
        await using var readContext = await readScope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>()
            .CreateForTenantAsync(_tenantId);
        (await readContext.Foods.CountAsync()).Should().Be(liveAfter);
    }

    private async Task<(int Live, int Deleted)> FoodsAsync(IServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        await using var context = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>()
            .CreateForTenantAsync(_tenantId);
        return (await context.Foods.CountAsync(), await context.Foods.IncludingDeleted().CountAsync(f => f.DeletedAt != null));
    }

    [Fact]
    public async Task An_api_migration_stores_a_food_sent_with_isValid_false_deleted_and_a_rerun_writes_nothing_new()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            MigrationJobHarness.Serving("/api/v1/food.json", $$"""[{"_id":"{{OriginalId}}","name":"Oats","type":"food","isValid":false}]"""));

        await MigrationJobHarness.RunAsync(provider, onCreated: null, ["food"], tenantId: _tenantId);
        (await FoodsAsync(provider)).Should().Be((0, 1));

        await MigrationJobHarness.RunAsync(provider, onCreated: null, ["food"], tenantId: _tenantId);
        (await FoodsAsync(provider)).Should().Be((0, 1));
    }

    /// <summary>
    /// A food whose id is not an ObjectId is held under the key the write path derives from it, with no
    /// original id, so the dedup has to find it by that key: by name and type it no longer matches once
    /// the user renamed it.
    /// </summary>
    [Theory]
    [InlineData(false, null, 1)]
    [InlineData(false, false, 1)]
    [InlineData(true, null, 0)]
    public async Task An_api_migration_rerun_leaves_a_renamed_food_with_a_non_ObjectId_id_as_the_user_left_it(
        bool deletedByUser, bool? isValid, int liveAfter)
    {
        const string id = "food-7";
        var validity = isValid is null ? "" : $$""","isValid":{{isValid.Value.ToString().ToLowerInvariant()}}""";
        await using var provider = MigrationJobHarness.BuildProvider(
            MigrationJobHarness.Serving("/api/v1/food.json", $$"""[{"_id":"{{id}}","name":"Oats","type":"food","carbs":30{{validity}}}]"""));
        using (var scope = provider.CreateScope())
        {
            await using var context = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>()
                .CreateForTenantAsync(_tenantId);
            var food = new FoodEntity { Id = RecordIdKey.ParseIdToGuid(id), Type = "food", Name = "Porridge", Carbs = 30 };
            context.Foods.Add(food);
            if (deletedByUser)
            {
                food.DeletedAt = DateTime.UtcNow;
                context.Entry(food).Property("DeletedByUser").CurrentValue = true;
            }
            await context.SaveChangesAsync();
        }

        await MigrationJobHarness.RunAsync(provider, onCreated: null, ["food"], tenantId: _tenantId);

        using var readScope = provider.CreateScope();
        await using var readContext = await readScope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>()
            .CreateForTenantAsync(_tenantId);
        (await readContext.Foods.CountAsync()).Should().Be(liveAfter);
        (await readContext.Foods.IncludingDeleted().SingleAsync()).Name.Should().Be("Porridge");
    }

    [Fact]
    public async Task An_api_migration_of_a_food_sent_with_isValid_false_leaves_a_food_already_held_alone()
    {
        await using var provider = MigrationJobHarness.BuildProvider(
            MigrationJobHarness.Serving("/api/v1/food.json", $$"""[{"_id":"{{OriginalId}}","name":"Oats","type":"food","isValid":false}]"""));
        using (var scope = provider.CreateScope())
        {
            await using var context = await scope.ServiceProvider.GetRequiredService<INocturneDbContextFactory>()
                .CreateForTenantAsync(_tenantId);
            context.Foods.Add(new FoodEntity { Id = Guid.CreateVersion7(), Type = "food", Name = "Oats", Carbs = 30 });
            await context.SaveChangesAsync();
        }

        await MigrationJobHarness.RunAsync(provider, onCreated: null, ["food"], tenantId: _tenantId);

        (await FoodsAsync(provider)).Should().Be((1, 0));
    }
}
