using Nocturne.Core.Contracts.Audit;
using Nocturne.API.Services.Audit;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.API.Services.Health.GoogleHealth;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.GoogleHealth.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Health;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;
using Npgsql;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// The v4 write routes and a connector's publish tell the clients of the legacy <c>treatments</c> collection what reads
/// serve since, through the services as they are registered.
/// </summary>
[Collection(ApiIntegrationShards.One)]
[Trait("Category", "Integration")]
public class TreatmentRecordBroadcastIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string Source = DataSources.GlookoConnector;

    private readonly DateTimeOffset _at = DateTimeOffset.UtcNow.AddMinutes(-30);

    private BroadcastLog Log => Fixture.Services.GetRequiredService<BroadcastLog>();

    [Fact]
    public async Task A_dose_created_edited_and_given_foods_through_v4_is_told_of_each_time()
    {
        Log.Clear();
        var bolus = await PostAsync("insulin/boluses", new { timestamp = _at, insulin = 2.5 });
        var carbs = await PostAsync("nutrition/carbs", new { timestamp = _at, carbs = 30 });

        Log.Served.Select(s => (s.Action, s.Treatment.RecordId)).Should().Equal(("create", bolus), ("create", carbs));

        Log.Clear();
        (await AuthenticatedClient.PutAsJsonAsync($"/api/v4/insulin/boluses/{bolus}", new { timestamp = _at, insulin = 3.5 }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        Told().Should().Be(("update", bolus));
        Log.Served.Single().Treatment.Insulin.Should().Be(3.5);

        Log.Clear();
        (await AuthenticatedClient.PostAsJsonAsync(
            $"/api/v4/nutrition/carbs/{carbs}/foods", new { portions = 1, carbs = 30, note = "soup" })).StatusCode.Should().Be(HttpStatusCode.OK);
        Told().Should().Be(("update", carbs));
    }

    [Fact]
    public async Task Carbs_that_an_edit_moves_into_a_meal_leave_their_document()
    {
        var bolus = await PostAsync("insulin/boluses", new { timestamp = _at, insulin = 2.5 });
        var carbs = await PostAsync("nutrition/carbs", new { timestamp = _at, carbs = 30 });
        var meal = await AuthenticatedClient.GetFromJsonAsync<JsonElement>($"/api/v4/insulin/boluses/{bolus}");
        Log.Clear();

        (await AuthenticatedClient.PutAsJsonAsync(
            $"/api/v4/nutrition/carbs/{carbs}",
            new { timestamp = _at, carbs = 30, correlationId = meal.GetProperty("correlationId").GetGuid() })).StatusCode.Should().Be(HttpStatusCode.OK);

        Log.Served.Select(s => (s.Action, s.Treatment.RecordId)).Should().Equal(("delete", carbs), ("update", bolus));
        Log.Served[1].Treatment.Carbs.Should().Be(30);
    }

    [Theory]
    [InlineData(WriteOrigin.Live)]
    [InlineData(WriteOrigin.Backfill)]
    public async Task A_connectors_publish_is_told_of_for_its_recent_doses(WriteOrigin origin)
    {
        var now = DateTime.UtcNow;
        Log.Clear();

        await PublishAsync(
            [Dose("recent", now.AddHours(-1), 2), Dose("old", now.AddDays(-30), 9)], origin);

        Log.Served.Select(s => (s.Action, s.Treatment.Insulin)).Should().Equal(("create", 2.0));
    }

    [Fact]
    public async Task The_deletes_a_mirror_follows_are_told_of_for_its_recent_doses()
    {
        var now = DateTime.UtcNow;
        await PublishAsync([Dose("followed", now.AddHours(-1), 2), Dose("followed-old", now.AddDays(-30), 9)], WriteOrigin.Live);
        Log.Clear();

        await InSyncAsync(async p => await p.Copied.DeleteAsync<Bolus>(Source, ["followed", "followed-old"]) == 2);

        Log.Served.Select(s => (s.Action, s.Treatment.Insulin)).Should().Equal(("delete", 2.0));
    }

    [Fact]
    public async Task The_temp_basals_a_reconcile_deletes_are_told_of()
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(_at.AddHours(-3).ToUnixTimeMilliseconds()).UtcDateTime;
        List<TempBasal> Reported(string key) =>
            [.. Enumerable.Range(0, 3).Select(i => new TempBasal
            {
                StartTimestamp = start.AddMinutes(30 * i), EndTimestamp = start.AddMinutes(30 * (i + 1)), Rate = 1, DataSource = Source, LegacyId = $"{key}-{i}",
            })];
        await InSyncAsync(p => p.Treatments.PublishTempBasalsAsync(Reported("a"), Source, WriteOrigin.Live));
        Log.Clear();

        await InSyncAsync(p => p.Treatments.PublishTempBasalsAsync(Reported("b"), Source, WriteOrigin.Live));

        Log.Served.Select(s => s.Action).Should().BeEquivalentTo(["delete", "delete", "delete", "create", "create", "create"]);
    }

    private (string Action, Guid? Row) Told()
    {
        var told = Log.Served.Should().ContainSingle().Subject;
        return (told.Action, told.Treatment.RecordId);
    }

    /// <summary>
    /// The food line is written after the carbs, so a write that ends between the two leaves it to the next one, whether that
    /// sends the treatment as new or compares it with what is stored first.
    /// </summary>
    [Theory]
    [InlineData(WriteOrigin.Live, false, false)]
    [InlineData(WriteOrigin.Backfill, false, false)]
    [InlineData(WriteOrigin.Live, true, false)]
    [InlineData(WriteOrigin.Live, false, true)]
    public async Task A_food_line_that_a_sync_failed_to_store_is_stored_and_told_of_by_the_next(WriteOrigin origin, bool compared, bool edited)
    {
        async Task PublishAsync(string food, bool succeeds)
        {
            Log.Clear();
            Treatment[] sent =
            [
                new()
                {
                    Id = "6a1f0000000000000000f001", EventType = "Carb Correction", Carbs = 30, FoodType = food, EnteredBy = "synthetic", DataSource = DataSources.NightscoutConnector,
                    Mills = _at.ToUnixTimeMilliseconds(), Created_at = _at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                },
            ];
            await InSyncAsync(async publisher => (compared && succeeds
                ? await publisher.Treatments.PublishRecentTreatmentsAsync(sent, DataSources.NightscoutConnector, origin) is not null
                : await publisher.Treatments.PublishTreatmentsAsync(sent, DataSources.NightscoutConnector, origin)) == succeeds);
        }

        if (edited)
            await PublishAsync("rice", succeeds: true);
        await using (await RowRefusal.OfAsync(
            Fixture.MigratorConnectionString, "INSERT", "treatment_foods", "TRUE", PostgresErrorCodes.TooManyConnections))
            await PublishAsync("soup", succeeds: false);

        await PublishAsync("soup", succeeds: true);

        Log.Served.Select(s => (s.Action, s.Treatment.Carbs, s.Treatment.FoodType)).Should().Equal(("update", 30, "soup"));
        await PublishAsync("soup", succeeds: true);
        Log.Served.Should().BeEmpty();
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        db.TreatmentFoods.Select(line => line.Note).Should().Equal("soup");
        db.CarbIntakes.Single().AdditionalPropertiesJson.Should().NotContain("ending");
    }

    /// <summary>What a person did to the food of carbs, whose own line failed or was stored, stands at the next sync.</summary>
    [Theory]
    [InlineData("their line beside a failed one", "Lasagne")]
    [InlineData("a line removed after a second document with its sync key", null)]
    [InlineData("a failed line whose food the app dropped and named again", "stew")]
    public async Task The_next_sync_leaves_the_food_as_it_stands(string history, string? food)
    {
        Task<bool> PublishAsync(IConnectorPublisher publisher, string id, string? label) => publisher.Treatments.PublishTreatmentsAsync(
            [
                new Treatment
                {
                    Id = $"6a1f0000000000000000f0{id}", EventType = "Carb Correction", Carbs = 30, FoodType = label, EnteredBy = "synthetic",
                    SyncIdentifier = "one-meal", DataSource = DataSources.NightscoutConnector,
                    Mills = _at.ToUnixTimeMilliseconds(), Created_at = _at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                },
            ],
            DataSources.NightscoutConnector, WriteOrigin.Live);
        Task SyncAsync(string id, string? label) => InSyncAsync(publisher => PublishAsync(publisher, id, label));
        async Task FailAsync(string label)
        {
            await using var refusal = await RowRefusal.OfAsync(
                Fixture.MigratorConnectionString, "INSERT", "treatment_foods", "TRUE", PostgresErrorCodes.TooManyConnections);
            await InSyncAsync(async publisher => !await PublishAsync(publisher, "11", label));
        }

        async Task<string> FoodsAsync()
        {
            await using var db = Fixture.CreateDbContext(Fixture.TenantId);
            return $"/api/v4/nutrition/carbs/{db.CarbIntakes.Single().Id}/foods";
        }

        switch (history)
        {
            case "their line beside a failed one":
                await FailAsync("soup");
                (await AuthenticatedClient.PostAsJsonAsync(await FoodsAsync(), new { carbs = 30, note = "Lasagne" })).IsSuccessStatusCode.Should().BeTrue();
                break;
            case "a line removed after a second document with its sync key":
                await SyncAsync("11", "soup");
                await SyncAsync("12", "soup");
                Guid line;
                await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
                    line = db.TreatmentFoods.Single().Id;
                (await AuthenticatedClient.DeleteAsync($"{await FoodsAsync()}/{line}")).IsSuccessStatusCode.Should().BeTrue();
                break;
            default:
                await FailAsync("soup");
                await SyncAsync("11", null);
                break;
        }

        await SyncAsync("11", food == "stew" ? "stew" : "soup");
        await SyncAsync("11", food == "stew" ? "stew" : "soup");

        await using var after = Fixture.CreateDbContext(Fixture.TenantId);
        after.TreatmentFoods.Select(l => l.Note).ToList().Should().Equal(food is null ? [] : [food]);
        after.CarbIntakes.Single().AdditionalPropertiesJson.Should().NotContain("ending");
    }

    /// <summary>A source that names no amount at first makes no food of the catalog, so the line names none until it does.</summary>
    [Fact]
    public async Task A_food_that_an_import_gives_a_line_is_told_of()
    {
        const string connector = DataSources.MyFitnessPalConnector;
        async Task<ConnectorFoodEntry> ImportAsync(decimal? carbs)
        {
            ConnectorFoodEntry? stored = null;
            await InSyncAsync(async p => (stored = (await p.Metadata.PublishConnectorFoodEntriesAsync(
                [
                    new ConnectorFoodEntryImport
                    {
                        ConnectorSource = connector, ExternalEntryId = "eaten", ExternalFoodId = "food", ConsumedAt = _at, Carbs = carbs, Servings = 1,
                        MealName = "Lunch", Food = new ConnectorFoodImport { ExternalId = "food", Name = "soup", Fat = 4, Carbs = carbs, Portion = 1, Unit = "g" },
                    },
                ],
                connector, WriteOrigin.Live))?.Single()) is not null);
            return stored!;
        }

        var entry = await ImportAsync(carbs: null);
        var carbs = await PostAsync("nutrition/carbs", new { timestamp = _at, carbs = 30 });
        await using (var scope = TenantJobScope.Open(
            Fixture.Services, new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false), "test:link"))
            (await scope.ServiceProvider.GetRequiredService<IMealMatchLinker>().LinkAsync(entry.Id, carbs, null, 0)).Should().Be(AcceptMatchOutcome.Linked);
        Log.Clear();

        await ImportAsync(carbs: 30);

        Told().Should().Be(("update", carbs));
        Log.Served.Single().Treatment.Fat.Should().Be(4);
    }

    /// <summary>The line of an entry has its id, so the carbs of an earlier match lose it, and with it their food.</summary>
    [Fact]
    public async Task Carbs_that_lose_their_food_to_a_later_match_are_told_of_too()
    {
        var entry = new ConnectorFoodEntryEntity
        {
            Id = Guid.CreateVersion7(),
            ConnectorSource = DataSources.MyFitnessPalConnector,
            ExternalEntryId = "eaten",
            ExternalFoodId = "food",
            FoodName = "soup",
            MealName = "Lunch",
            ConsumedAt = _at,
            Carbs = 30,
            Servings = 1,
        };
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            db.Add(entry);
            await db.SaveChangesAsync();
        }

        async Task AcceptAsync(Guid carbs) => (await AuthenticatedClient.PostAsJsonAsync(
            "/api/v4/meal-matching/accept", new { foodEntryId = entry.Id, carbIntakeId = carbs, carbs = 30, timeOffsetMinutes = 0 })).IsSuccessStatusCode.Should().BeTrue();
        var first = await PostAsync("nutrition/carbs", new { timestamp = _at, carbs = 30 });
        var second = await PostAsync("nutrition/carbs", new { timestamp = _at.AddMinutes(-10), carbs = 30 });
        await AcceptAsync(first);
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
        {
            var stored = db.Set<ConnectorFoodEntryEntity>().Single();
            (stored.Status, stored.MatchedCarbIntakeId, stored.ResolvedAt) = (ConnectorFoodEntryStatus.Pending, null, null);
            await db.SaveChangesAsync();
        }

        Log.Clear();
        await AcceptAsync(second);

        Log.Served.Select(s => (s.Action, s.Treatment.RecordId, s.Treatment.FoodType))
            .Should().BeEquivalentTo([("update", (Guid?)first, null), ("update", (Guid?)second, "soup")]);
    }

    /// <summary>Carbs that take the place of an entry are stored first and get its foods after it.</summary>
    [Theory]
    [InlineData(WriteOrigin.Live, 0, true)]
    [InlineData(WriteOrigin.Backfill, 0, true)]
    [InlineData(WriteOrigin.Live, 58, true)]
    [InlineData(WriteOrigin.Live, 61, false)]
    public async Task Carbs_that_a_connector_gives_the_foods_of_an_entry_are_told_of_with_them(WriteOrigin origin, int hoursAgo, bool told)
    {
        var at = _at.AddHours(-hoursAgo).UtcDateTime;
        CarbIntake Carbs(string id, double grams) =>
            new() { Timestamp = at, Carbs = grams, LegacyId = id, SyncIdentifier = id, DataSource = Source };
        MealEntry entry = new("meal", 25, Deleted: false, [new MealBolus("bolus-1", NamesCarbs: true, Deleted: false)]);
        await InSyncAsync(p => p.Treatments.PublishMealCarbsAsync([Carbs("meal", 25)], [entry], Source, WriteOrigin.Live));
        Guid replaced;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            replaced = db.CarbIntakes.Single().Id;
        (await AuthenticatedClient.PostAsJsonAsync($"/api/v4/nutrition/carbs/{replaced}/foods", new { portions = 1, carbs = 25, note = "soup" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        Log.Clear();

        await InSyncAsync(p => p.Treatments.PublishMealCarbsAsync([Carbs("bolus-1", 30)], [entry], Source, origin));

        await using var after = Fixture.CreateDbContext(Fixture.TenantId);
        var successor = after.CarbIntakes.Single().Id;
        successor.Should().NotBe(replaced);
        after.TreatmentFoods.Single().CarbIntakeId.Should().Be(successor);
        Log.Served.Where(s => s.Action != "delete").Select(s => (s.Action, s.Treatment.RecordId, s.Treatment.Carbs, s.Treatment.FoodType))
            .Should().Equal(told ? [("create", successor, 30, null), ("update", successor, 30, "soup")] : []);
        Log.Served.Where(s => s.Action == "delete").Select(s => s.Treatment.RecordId).Should().Equal(told ? [replaced] : []);
    }

    /// <summary>The replacement waits for the write before it, here the one a person edits the entry with.</summary>
    [Fact]
    public async Task An_entry_that_a_person_edits_while_its_replacement_waits_stays_with_its_foods()
    {
        CarbIntake Carbs(string id, double grams) =>
            new() { Timestamp = _at.UtcDateTime, Carbs = grams, LegacyId = id, SyncIdentifier = id, DataSource = Source };
        MealEntry entry = new("meal", 25, Deleted: false, [new MealBolus("bolus-1", NamesCarbs: true, Deleted: false)]);
        await InSyncAsync(p => p.Treatments.PublishMealCarbsAsync([Carbs("meal", 25)], [entry], Source, WriteOrigin.Live));
        Guid row;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            row = db.CarbIntakes.Single().Id;
        (await AuthenticatedClient.PostAsJsonAsync($"/api/v4/nutrition/carbs/{row}/foods", new { portions = 1, carbs = 25, note = "soup" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var replacing = Task.CompletedTask;
        await WithTenantScopeAsync(services => services.GetRequiredService<ITreatmentService>().AnnouncingRowsAsync(
            typeof(CarbIntake), () => Task.FromResult<IReadOnlyCollection<Guid>>([row]), async () =>
            {
                using (ExecutionContext.SuppressFlow())
                    replacing = Task.Run(() => InSyncAsync(p => p.Treatments.PublishMealCarbsAsync([Carbs("bolus-1", 30)], [entry], Source, WriteOrigin.Live)));
                await using var db = Fixture.CreateDbContext(Fixture.TenantId);
                while (!replacing.IsCompleted && await db.CarbIntakes.CountAsync() < 2)
                    await Task.Delay(20);
                await Task.Delay(TimeSpan.FromSeconds(1));
                await db.CarbIntakes.Where(c => c.Id == row).ExecuteUpdateAsync(u => u
                    .SetProperty(c => c.Carbs, 40).SetProperty(c => c.EditedFields, new[] { nameof(CarbIntake.Carbs) }));
                return true;
            }));
        await replacing;

        await using var after = Fixture.CreateDbContext(Fixture.TenantId);
        after.CarbIntakes.Single(c => c.Id == row).Carbs.Should().Be(40);
        after.TreatmentFoods.Single().CarbIntakeId.Should().Be(row);
    }

    /// <summary>What a write of a food does to the name of the carbs that have it.</summary>
    public static TheoryData<string, string?> FoodWrites => new()
    {
        { "renamed over v1", "stew" },
        { "renamed over v3", "stew" },
        { "deleted over v1", null },
        { "deleted over v1 by a find", null },
        { "deleted over v4", null },
        { "deleted over v4 with its lines", null },
        { "renamed by a connector", "stew" },
    };

    [Theory]
    [MemberData(nameof(FoodWrites))]
    public async Task A_write_of_a_food_is_told_of_for_the_carbs_of_the_last_two_days(string write, string? name)
    {
        const string connector = DataSources.MyFitnessPalConnector;
        ConnectorFoodEntryImport Eaten(string food) => new()
        {
            ConnectorSource = connector,
            ExternalEntryId = "eaten",
            ExternalFoodId = "food",
            ConsumedAt = _at,
            Carbs = 30,
            Servings = 1,
            Food = new ConnectorFoodImport { ExternalId = "food", Name = food, Carbs = 30, Portion = 1, Unit = "g" },
        };
        Task ImportAsync(string food) => InSyncAsync(async p => await p.Metadata.PublishConnectorFoodEntriesAsync([Eaten(food)], connector, WriteOrigin.Live) is not null);

        await ImportAsync("soup");
        Guid food;
        await using (var db = Fixture.CreateDbContext(Fixture.TenantId))
            food = db.Foods.Single().Id;
        var recent = await CarbsWithAsync(food, _at);
        await CarbsWithAsync(food, DateTimeOffset.UtcNow.AddHours(-49));
        await PostAsync("nutrition/carbs", new { timestamp = _at.AddMinutes(-10), carbs = 5 });
        Log.Clear();

        var document = new { _id = food, type = "food", name = "stew", portion = 1, carbs = 30, unit = "g" };
        if (write == "renamed by a connector")
            await ImportAsync("stew");
        else
            (await (write switch
            {
                "renamed over v1" => AuthenticatedClient.PutAsJsonAsync("/api/v1/food", document),
                "renamed over v3" => AuthenticatedClient.PatchAsJsonAsync($"/api/v3/food/{food}", new { name = "stew" }),
                "deleted over v1 by a find" => AuthenticatedClient.DeleteAsync("/api/v1/food?find[name]=soup"),
                "deleted over v1" => AuthenticatedClient.DeleteAsync($"/api/v1/food/{food}"),
                "deleted over v4" => AuthenticatedClient.DeleteAsync($"/api/v4/foods/{food}"),
                _ => AuthenticatedClient.DeleteAsync($"/api/v4/foods/{food}?attributionMode=remove"),
            })).IsSuccessStatusCode.Should().BeTrue();

        Log.Served.Select(s => (s.Action, s.Treatment.RecordId, s.Treatment.Carbs, s.Treatment.FoodType))
            .Should().Equal(("update", recent, 30, name));
    }

    /// <summary>The window of the writer hides the older carbs, and every client is told.</summary>
    [Fact]
    public async Task A_food_deleted_by_a_person_limited_to_a_day_is_told_of_for_two()
    {
        var food = await PostFoodAsync("soup");
        var yesterday = await CarbsWithAsync(food, DateTimeOffset.UtcNow.AddHours(-30));
        using var clamped = await CreateHistoryClampedClientAsync("Clamped");
        Log.Clear();

        (await clamped.DeleteAsync($"/api/v1/food/{food}")).IsSuccessStatusCode.Should().BeTrue();

        Told().Should().Be(("update", yesterday));
        Log.Served.Single().Treatment.FoodType.Should().BeNull();
    }

    /// <summary>v1 and v3 serve a meal of Google Health only when it reaches loops, so nothing is told of any other.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_google_health_meal_is_told_of_with_its_food_and_when_only_that_changes(bool toLoops)
    {
        var eaten = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();
        async Task<List<(string, double?, string?)>> ToldOfAsync(string foodName, WriteOrigin origin)
        {
            Log.Clear();
            await using var scope = TenantJobScope.Open(
                Fixture.Services, new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false), "test:google");
            await scope.ServiceProvider.GetRequiredService<GoogleHealthNutritionWriter>().WriteAsync(
                [
                    new GoogleHealthNutritionLog
                    {
                        OriginalId = "meal", StartMills = eaten, EndMills = eaten,
                        FoodName = foodName, ServingAmount = 1, ServingUnit = "cup", CarbsGrams = 30,
                    },
                ],
                asCarbs: true, toLoops, origin, CancellationToken.None);
            return [.. Log.Served.Select(s => (s.Action, s.Treatment.Carbs, s.Treatment.FoodType))];
        }

        var stored = await ToldOfAsync("soup", WriteOrigin.Live);
        var again = await ToldOfAsync("soup", WriteOrigin.Live);
        var renamed = await ToldOfAsync("stew", WriteOrigin.Live);
        var backfilled = await ToldOfAsync("rice", WriteOrigin.Backfill);

        stored.Should().Equal(toLoops ? [("create", 30, null), ("update", 30, "soup")] : []);
        again.Should().BeEmpty();
        renamed.Should().Equal(toLoops ? [("update", 30, "stew")] : []);
        backfilled.Should().BeEmpty();
    }

    private async Task<Guid> PostFoodAsync(string name)
    {
        (await AuthenticatedClient.PostAsJsonAsync("/api/v1/food", new { type = "food", name, portion = 1, carbs = 30, unit = "g" }))
            .IsSuccessStatusCode.Should().BeTrue();
        await using var db = Fixture.CreateDbContext(Fixture.TenantId);
        return db.Foods.Single(f => f.Name == name).Id;
    }

    private async Task<Guid> CarbsWithAsync(Guid food, DateTimeOffset at)
    {
        var carbs = await PostAsync("nutrition/carbs", new { timestamp = at, carbs = 30 });
        (await AuthenticatedClient.PostAsJsonAsync($"/api/v4/nutrition/carbs/{carbs}/foods", new { foodId = food, portions = 1 }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        return carbs;
    }

    private async Task<Guid> PostAsync(string route, object body)
    {
        var answer = await AuthenticatedClient.PostAsJsonAsync($"/api/v4/{route}", body);
        answer.StatusCode.Should().Be(HttpStatusCode.Created, await answer.Content.ReadAsStringAsync());
        return (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static Bolus Dose(string id, DateTime at, double insulin) =>
        new() { Timestamp = at, Insulin = insulin, DataSource = Source, LegacyId = id };

    private Task PublishAsync(IReadOnlyList<Bolus> doses, WriteOrigin origin) =>
        InSyncAsync(p => p.Treatments.PublishBolusesAsync(doses, Source, origin));

    private async Task InSyncAsync(Func<IConnectorPublisher, Task<bool>> publish)
    {
        await using var scope = TenantJobScope.Open(
            Fixture.Services,
            new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false),
            "test:treatment-records");
        using var system = SystemAuditScope.Push(scope.ServiceProvider.GetRequiredService<IAuditContext>());
        (await publish(scope.ServiceProvider.GetRequiredService<IConnectorPublisher>())).Should().BeTrue();
    }
}
