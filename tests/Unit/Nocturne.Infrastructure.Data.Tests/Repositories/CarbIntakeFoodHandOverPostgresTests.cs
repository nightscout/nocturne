using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>Which stored carbs get the foods of deleted ones, when a source is read again under other ids.</summary>
[Trait("Category", "Integration")]
public class CarbIntakeFoodHandOverPostgresTests(CarbIntakeFoodHandOverPostgresTests.Database database)
    : IClassFixture<CarbIntakeFoodHandOverPostgresTests.Database>, IAsyncLifetime
{
    private const string Source = "glooko-connector";

    private static readonly DateTime Lunch = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime DeletedAt = DateTime.UtcNow.AddHours(-1);

    private Guid _tenant;

    public sealed class Database() : MigratedDatabase("carb_food_hand_over");

    public async Task InitializeAsync() => _tenant = await TenantAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<Guid> TenantAsync()
    {
        var tenant = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(database.MigratorConnectionString);
        await conn.OpenAsync();
        await conn.SeedTenantAsync(tenant, $"hand-over-{tenant:N}", "carb-food-hand-over-test");
        return tenant;
    }

    private NocturneDbContext Context(Guid? tenant = null) =>
        TestContexts.Context(database.AppConnectionString, tenant ?? _tenant, []);

    private CarbIntakeRepository Repository() => new(
        new SuppliedContextFactory(() => Context()), Mock.Of<IDuplicateLinker>(), Mock.Of<IAuditContext>(),
        NullLogger<CarbIntakeRepository>.Instance);

    private async Task<Guid> CarbsAsync(
        double carbs, bool deleted = false, bool byPerson = false, string legacyId = "a", DateTime? at = null,
        string source = Source, Guid? tenant = null, TimeSpan storedAfterDelete = default)
    {
        await using var db = Context(tenant);
        var row = new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant ?? _tenant,
            DataSource = source,
            LegacyId = $"{(deleted ? "old" : "new")}_{legacyId}_{Guid.NewGuid():N}",
            Timestamp = at ?? Lunch,
            Carbs = carbs,
        };
        db.CarbIntakes.Add(row);
        await db.SaveChangesAsync();
        var (id, storedAt) = (row.Id, deleted ? DeletedAt.AddDays(-1) : DeletedAt + (storedAfterDelete == default ? TimeSpan.FromMinutes(1) : storedAfterDelete));
        await db.CarbIntakes.Where(e => e.Id == id).ExecuteUpdateAsync(s =>
        {
            s.SetProperty(e => e.SysCreatedAt, storedAt);
            if (deleted)
                s.SetProperty(e => e.DeletedAt, DeletedAt)
                    .SetProperty(e => EF.Property<bool>(e, NocturneDbContext.DeletedByUserProperty), byPerson);
        });
        return id;
    }

    /// <summary>
    /// Gives the carbs a food, from the food log of <paramref name="log"/> or by hand. An <paramref name="older"/> line has
    /// an id of its own.
    /// </summary>
    private async Task<Guid> FoodAsync(Guid carbs, decimal amount, string? log = Source, Guid? tenant = null, bool older = false)
    {
        await using var db = Context(tenant);
        var id = Guid.CreateVersion7();
        db.TreatmentFoods.Add(new TreatmentFoodEntity { Id = older ? Guid.CreateVersion7() : id, TenantId = tenant ?? _tenant, CarbIntakeId = carbs, Carbs = amount, Portions = 1 });
        if (log is not null)
            db.ConnectorFoodEntries.Add(new ConnectorFoodEntryEntity
            {
                Id = id,
                TenantId = tenant ?? _tenant,
                ConnectorSource = log,
                ExternalEntryId = id.ToString(),
                ConsumedAt = Lunch,
                Carbs = amount,
                Status = ConnectorFoodEntryStatus.Matched,
                MatchedCarbIntakeId = carbs,
            });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task GiveAsync()
    {
        foreach (var foods in await Repository().FindFoodHandOversAsync(Source))
            await Repository().HandOverFoodsAsync(foods.From.Id, foods.To.Id, foods.Foods);
    }

    /// <summary>The carbs that hold the food, by its line and by its entry, which is null when it has none or waits.</summary>
    private async Task<(Guid? Line, Guid? Entry)> HolderAsync(Guid food, Guid? tenant = null)
    {
        await using var db = Context(tenant);
        return (
            await db.TreatmentFoods.Where(line => line.Id == food).Select(line => (Guid?)line.CarbIntakeId).SingleOrDefaultAsync(),
            await db.ConnectorFoodEntries.Where(entry => entry.Id == food).Select(entry => entry.MatchedCarbIntakeId).SingleOrDefaultAsync());
    }

    [Theory]
    [InlineData(Source)]
    [InlineData("myfitnesspal-connector")]
    [InlineData(null)]
    public async Task Any_food_goes_to_the_carbs_of_the_same_time_and_amount(string? log)
    {
        var food = await FoodAsync(await CarbsAsync(60, deleted: true), 25, log);
        await CarbsAsync(61);
        await CarbsAsync(60, at: Lunch.AddMinutes(1));
        await CarbsAsync(60, source: "other-connector");
        var again = await CarbsAsync(60.001);

        await GiveAsync();

        (await HolderAsync(food)).Should().Be((again, log is null ? null : again));
    }

    [Fact]
    public async Task Carbs_from_before_the_delete_or_with_a_food_of_their_own_get_none()
    {
        var gone = await CarbsAsync(60, deleted: true);
        var food = await FoodAsync(gone, 60);
        await CarbsAsync(60, storedAfterDelete: TimeSpan.FromHours(-2));
        await FoodAsync(await CarbsAsync(60), 60, log: null);

        await GiveAsync();

        (await HolderAsync(food)).Should().Be((gone, gone));
    }

    [Fact]
    public async Task The_foods_of_carbs_that_a_person_deleted_stay_with_them()
    {
        var gone = await CarbsAsync(60, deleted: true, byPerson: true);
        var food = await FoodAsync(gone, 60);
        await CarbsAsync(60);

        await GiveAsync();
        (await Repository().ReleaseFoodsOfDeletedAsync(Source)).Should().Be(0);

        (await HolderAsync(food)).Should().Be((gone, gone));
    }

    [Fact]
    public async Task Each_of_two_equal_meals_gets_the_foods_of_one()
    {
        var first = await FoodAsync(await CarbsAsync(60, deleted: true, legacyId: "1"), 60);
        var second = await FoodAsync(await CarbsAsync(60, deleted: true, legacyId: "2"), 60);
        var (again, other) = (await CarbsAsync(60, legacyId: "1"), await CarbsAsync(60, legacyId: "2"));

        await GiveAsync();

        ((await HolderAsync(first)).Entry, (await HolderAsync(second)).Entry).Should().Be((again, other));
    }

    private async Task<List<decimal>> LinesOnAsync(Guid carbs)
    {
        await using var db = Context();
        return await db.TreatmentFoods.Where(line => line.CarbIntakeId == carbs).Select(line => line.Carbs).ToListAsync();
    }

    [Fact]
    public async Task An_older_line_goes_with_its_entry()
    {
        var meal = await CarbsAsync(60, deleted: true);
        var (rice, beans) = (await FoodAsync(meal, 40, older: true), await FoodAsync(meal, 15, older: true));
        var ofRice = await CarbsAsync(40);

        await GiveAsync();
        (await HolderAsync(rice)).Entry.Should().Be(ofRice);
        (await LinesOnAsync(ofRice)).Should().Equal(40);
        (await Repository().ReleaseFoodsOfDeletedAsync(Source)).Should().Be(1);

        (await HolderAsync(beans)).Entry.Should().BeNull();
        (await LinesOnAsync(meal)).Should().BeEmpty();
    }

    [Fact]
    public async Task Two_equal_older_foods_go_each_with_their_own_entry()
    {
        var meal = await CarbsAsync(40, deleted: true);
        Guid[] foods = [await FoodAsync(meal, 20, older: true), await FoodAsync(meal, 20, older: true)];
        Guid[] halves = [await CarbsAsync(20), await CarbsAsync(20)];

        await GiveAsync();

        (await Repository().ReleaseFoodsOfDeletedAsync(Source)).Should().Be(0);
        new[] { (await HolderAsync(foods[0])).Entry, (await HolderAsync(foods[1])).Entry }
            .Should().BeEquivalentTo(halves.Select(half => (Guid?)half));
    }

    [Fact]
    public async Task The_release_of_an_older_food_leaves_an_equal_one_by_hand()
    {
        var meal = await CarbsAsync(60, deleted: true);
        await FoodAsync(meal, 20, older: true);
        await FoodAsync(meal, 20, log: null);

        (await Repository().ReleaseFoodsOfDeletedAsync(Source)).Should().Be(1);

        (await LinesOnAsync(meal)).Should().Equal(20);
    }

    /// <summary>V3 gives a meal as one intake, and V2 each of its foods as one.</summary>
    [Fact]
    public async Task The_foods_of_a_meal_go_apart_when_it_comes_back_as_its_foods()
    {
        var meal = await CarbsAsync(60, deleted: true);
        var (rice, beans, sauce) = (await FoodAsync(meal, 40), await FoodAsync(meal, 20), await FoodAsync(meal, 5, log: null));
        var (ofRice, ofBeans) = (await CarbsAsync(40), await CarbsAsync(20));

        await GiveAsync();

        (await HolderAsync(rice)).Should().Be((ofRice, ofRice));
        (await HolderAsync(beans)).Should().Be((ofBeans, ofBeans));
        (await HolderAsync(sauce)).Should().Be((meal, null));
    }

    [Fact]
    public async Task The_entries_of_carbs_that_do_not_come_back_wait_for_a_match_without_their_line()
    {
        var gone = await CarbsAsync(60, deleted: true);
        var (entry, byHand) = (await FoodAsync(gone, 60), await FoodAsync(gone, 10, log: null));
        var (kept, live) = (await CarbsAsync(30), await TenantAsync());
        var (ofLive, ofOther) = (
            await FoodAsync(kept, 30),
            await FoodAsync(await CarbsAsync(60, deleted: true, tenant: live), 60, tenant: live));

        (await Repository().ReleaseFoodsOfDeletedAsync(Source)).Should().Be(1);

        (await HolderAsync(entry)).Should().Be((null, null));
        (await HolderAsync(byHand)).Line.Should().Be(gone);
        (await HolderAsync(ofLive)).Entry.Should().Be(kept);
        (await HolderAsync(ofOther, live)).Entry.Should().NotBeNull();
        await using var db = Context();
        var waiting = await db.ConnectorFoodEntries.SingleAsync(row => row.Id == entry);
        (waiting.Status, waiting.ResolvedAt).Should().Be((ConnectorFoodEntryStatus.Pending, null));
    }
}
