using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Services.Foods;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Xunit;

namespace Nocturne.API.Tests.Integration;

/// <summary>A treatment is sent with the food its carbs have, so a write of that food alone reaches the document of it.</summary>
public abstract partial class WriteBackTreatmentsNightscoutIntegrationTests<TNightscout>
{
    private const string FoodLog = DataSources.MyFitnessPalConnector;

    private static ConnectorFoodEntryImport Eaten(DateTimeOffset at, string food, decimal? fat) => new()
    {
        ConnectorSource = FoodLog,
        ExternalEntryId = "eaten",
        ExternalFoodId = "food",
        ConsumedAt = at,
        Carbs = 25,
        Servings = 1,
        MealName = "Lunch",
        Food = new ConnectorFoodImport { ExternalId = "food", Name = food, Fat = fat, Carbs = 25, Portion = 1, Unit = "g" },
    };

    /// <summary>Imports the entry of the food log, and answers it with its food.</summary>
    private async Task<ConnectorFoodEntry> ImportEatenAsync(string food, decimal? fat = null)
    {
        await using var scope = OpenScope();
        return (await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Metadata
            .PublishConnectorFoodEntriesAsync([Eaten(_at, food, fat)], FoodLog, WriteOrigin.Live))!.Single();
    }

    private async Task<string> CarbsWithFoodAsync(Guid food, int minutes)
    {
        var carbs = await CreateV4Async(Carbs, V4(d => d["carbs"] = 25, minutes));
        await V4Async(HttpMethod.Post, $"{Carbs}/{carbs}/foods", new JsonObject { ["foodId"] = food.ToString(), ["portions"] = 1 });
        return carbs;
    }

    private async Task<List<string?>> FoodsUpstreamAsync() =>
        [.. (await TreatmentsUpstreamAsync()).OrderBy(d => (string)d["created_at"]!, StringComparer.Ordinal).Select(d => (string?)d["foodType"])];

    /// <summary>Carbs a connector stored, which upstream holds none of.</summary>
    private Task<Guid> ConnectorsCarbsAsync(Guid? food) => WithTenantScopeAsync(async services =>
    {
        var carbs = await services.GetRequiredService<ICarbIntakeRepository>().CreateAsync(
            new CarbIntake { Timestamp = _at.UtcDateTime.AddMinutes(-20), Carbs = 25, LegacyId = "carbs-1", DataSource = "tandem" }, WriteOrigin.Backfill);
        if (food is not null)
            await services.GetRequiredService<ITreatmentFoodRepository>().CreateAsync(
                new TreatmentFood { CarbIntakeId = carbs.Id, FoodId = food, Portions = 1, Carbs = 25 });
        return carbs.Id;
    });

    [Theory]
    [InlineData("renamed over v1", "stew")]
    [InlineData("renamed by a connector", "stew")]
    [InlineData("deleted over v1", null)]
    [InlineData("deleted over v4", null)]
    [InlineData("deleted over v4 with its lines", null)]
    public async Task AFoodRenamedOrDeleted_ChangesTheDocumentsOfItsCarbs_AndNoOther(string write, string? name)
    {
        var food = (await ImportEatenAsync("soup")).FoodId!.Value;
        await CarbsWithFoodAsync(food, 0);
        var meal = Guid.CreateVersion7();
        await CreateV4Async(Boluses, And(BolusOf(2.5, meal), d => d["timestamp"] = Iso(_at.AddMinutes(10))));
        var half = await CreateV4Async(Carbs, And(CarbsOf(25, meal), d => d["timestamp"] = Iso(_at.AddMinutes(10))));
        await V4Async(HttpMethod.Post, $"{Carbs}/{half}/foods", new JsonObject { ["foodId"] = food.ToString(), ["portions"] = 1 });
        var other = await CreateV4Async(Carbs, V4(d => d["carbs"] = 5, 20));
        await V4Async(HttpMethod.Post, $"{Carbs}/{other}/foods", new JsonObject { ["carbs"] = 5, ["note"] = "rice" });
        await ConnectorsCarbsAsync(food);
        (await FoodsUpstreamAsync()).Should().Equal("soup", "soup", "rice");
        var sent = Sent.Count(w => w.PathAndQuery.Contains("treatments"));

        switch (write)
        {
            case "renamed over v1":
                await SendAsync(AuthenticatedClient, HttpMethod.Put, "/api/v1/food", new JsonObject
                {
                    ["_id"] = food.ToString(),
                    ["type"] = "food",
                    ["name"] = "stew",
                    ["portion"] = 1,
                    ["carbs"] = 25,
                    ["unit"] = "g",
                });
                break;
            case "renamed by a connector":
                await ImportEatenAsync("stew");
                break;
            case "deleted over v1":
                await DeleteAsync($"/api/v1/food/{food}");
                break;
            default:
                await DeleteAsync($"/api/v4/foods/{food}{(write == "deleted over v4" ? "" : "?attributionMode=remove")}");
                break;
        }

        (await FoodsUpstreamAsync()).Should().Equal(name, name, "rice");
        Sent.Count(w => w.PathAndQuery.Contains("treatments")).Should().Be(sent + 2, "a treatment of another food is not sent");
        (await TreatmentsUpstreamAsync()).Select(d => Number(d, "carbs")).Should().BeEquivalentTo(new double?[] { 25, 25, 5 });
        await AssertPullsBackAsEchoAsync();
    }

    [Fact]
    public async Task AFoodGivenAnotherFat_ChangesTheDocumentOfItsCarbs()
    {
        await CarbsWithFoodAsync((await ImportEatenAsync("soup")).FoodId!.Value, 0);

        await ImportEatenAsync("soup", fat: 4);

        Number(await TreatmentUpstreamAsync(), "fat").Should().Be(4);
    }

    [Fact]
    public async Task AFoodWriteThatFailsAfterItsCommit_IsSent()
    {
        var food = (await ImportEatenAsync("soup")).FoodId!.Value;
        await CarbsWithFoodAsync(food, 0);

        await using (var scope = OpenScope())
        {
            var write = () => scope.ServiceProvider.GetRequiredService<ServedFoodNames>().AnnouncingFoodsAsync<bool>(async () =>
            {
                await using var db = Fixture.CreateDbContext(Fixture.TenantId);
                db.Foods.Single(f => f.Id == food).Name = "stew";
                await db.SaveChangesAsync();
                throw new TimeoutException();
            }, default);
            await write.Should().ThrowAsync<TimeoutException>();
        }

        (await FoodsUpstreamAsync()).Should().Equal("stew");
    }

    /// <summary>Nightscout keeps the old name in its treatments, so the pull that brings the new one corrects them once.</summary>
    [Fact]
    public async Task AFoodRenamedInNightscout_ChangesTheDocumentOfItsCarbsOnce()
    {
        var kind = Kinds["food"];
        await WriteUpstreamAsync(kind, kind.Document(_at, 25));
        await SyncAsync();
        Guid food;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            food = db.Foods.Single().Id;
        await CarbsWithFoodAsync(food, 0);
        (await FoodsUpstreamAsync()).Should().Equal("Porridge");
        var sent = Sent.Count();

        var document = (await UpstreamAsync(kind)).Single();
        document["name"] = "stew";
        await SendAsync(Nightscout.Client, HttpMethod.Put, "/api/v1/food", document.DeepClone());
        await SyncAsync();

        (await FoodsUpstreamAsync()).Should().Equal("stew");
        Sent.Should().HaveCount(sent + 1);
        await AssertPullsBackAsEchoAsync();
    }

    /// <summary>A connector links an entry outside any V4 action, and what it stored itself stays here.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFoodAConnectorGivesCarbs_IsSentWhenUpstreamHoldsThem(bool held)
    {
        var entry = await ImportEatenAsync("soup");
        var carbs = held ? Guid.Parse(await CreateV4Async(Carbs, CarbsOf(25))) : await ConnectorsCarbsAsync(null);

        await using (var scope = OpenScope())
            (await scope.ServiceProvider.GetRequiredService<IMealMatchLinker>().LinkAsync(entry.Id, carbs, 25, 0)).Should().Be(AcceptMatchOutcome.Linked);

        (await FoodsUpstreamAsync()).Should().Equal(held ? ["soup"] : []);
    }

    /// <summary>The line of an entry has its id, so the carbs of an earlier match lose it to those of the next.</summary>
    [Theory]
    [InlineData("accepted by a person")]
    [InlineData("linked by a connector")]
    [InlineData("written by a connector")]
    public async Task AnEntryMatchedToOtherCarbs_TakesItsFoodFromTheFirst(string by)
    {
        var entry = await ImportEatenAsync("soup");
        var first = await CreateV4Async(Carbs, CarbsOf(25));
        var second = await CreateV4Async(Carbs, V4(d => d["carbs"] = 30, 10));
        JsonObject Match(string carbs) => new()
        {
            ["foodEntryId"] = entry.Id.ToString(),
            ["carbIntakeId"] = carbs,
            ["carbs"] = 25,
            ["timeOffsetMinutes"] = 0,
        };
        await V4Async(HttpMethod.Post, "meal-matching/accept", Match(first));
        (await FoodsUpstreamAsync()).Should().Equal("soup", null);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var stored = db.Set<ConnectorFoodEntryEntity>().Single();
            (stored.Status, stored.MatchedCarbIntakeId, stored.ResolvedAt) = (ConnectorFoodEntryStatus.Pending, null, null);
            await db.SaveChangesAsync();
        }

        if (by == "accepted by a person")
        {
            await V4Async(HttpMethod.Post, "meal-matching/accept", Match(second));
        }
        else
        {
            await using var scope = OpenScope();
            var services = scope.ServiceProvider;
            if (by == "linked by a connector")
                (await services.GetRequiredService<IMealMatchLinker>().LinkAsync(entry.Id, Guid.Parse(second), 25, 0)).Should().Be(AcceptMatchOutcome.Linked);
            else
                await services.GetRequiredService<ServedFoodNames>().AnnouncingLineAsync(Guid.Parse(second), entry.Id, async () =>
                {
                    var lines = services.GetRequiredService<ITreatmentFoodRepository>();
                    await lines.DeleteAsync(entry.Id);
                    await lines.CreateManyAsync(
                        [new TreatmentFood { Id = entry.Id, CarbIntakeId = Guid.Parse(second), FoodId = entry.FoodId, Portions = 1, Carbs = 25 }]);
                }, default);
        }

        (await FoodsUpstreamAsync()).Should().Equal(null, "soup");
        await AssertPullsBackAsEchoAsync();
    }

    /// <summary>Upstream accepted the carbs that stay before the entry beside them was found to be the same meal.</summary>
    [Fact]
    public async Task CarbsThatAConnectorGivesTheFoodsOfAnEntry_AreSentWithThem()
    {
        CarbIntake Reported(string id) =>
            new() { Timestamp = _at.UtcDateTime, Carbs = 25, LegacyId = id, SyncIdentifier = id, DataSource = "tandem" };
        await WithTenantScopeAsync(async services =>
        {
            var carbs = services.GetRequiredService<ICarbIntakeRepository>();
            var entry = await carbs.CreateAsync(Reported("meal"), WriteOrigin.Backfill);
            await carbs.CreateAsync(Reported("bolus-1"), WriteOrigin.Backfill);
            return await services.GetRequiredService<ITreatmentFoodRepository>().CreateAsync(
                new TreatmentFood { CarbIntakeId = entry.Id, Portions = 1, Carbs = 25, Note = "soup" });
        });
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var row = db.CarbIntakes.Single(c => c.LegacyId == "bolus-1").Id;
            await V4Async(HttpMethod.Put, $"{Carbs}/{row}", CarbsOf(26));
            await db.CarbIntakes.ExecuteUpdateAsync(u => u.SetProperty(c => c.EditedFields, (string[]?)null));
        }

        (await FoodsUpstreamAsync()).Should().Equal((string?)null);

        MealEntry meal = new("meal", 25, Deleted: false, [new MealBolus("bolus-1", NamesCarbs: true, Deleted: false)]);
        await using (var scope = OpenScope())
            (await scope.ServiceProvider.GetRequiredService<IConnectorPublisher>().Treatments
                .PublishMealCarbsAsync([], [meal], "tandem", WriteOrigin.Live)).Should().BeTrue();

        var sent = await TreatmentUpstreamAsync();
        ((string?)sent["foodType"], Number(sent, "carbs")).Should().Be(("soup", 26));
        await AssertPullsBackAsEchoAsync();
    }
}
