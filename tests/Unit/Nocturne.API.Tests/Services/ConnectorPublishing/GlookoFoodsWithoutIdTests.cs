using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Treatments;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Logging;
using Nocturne.Tests.Shared.Mocks;
using GlookoUserData = Nocturne.Connectors.Glooko.Services.GlookoUserData;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// Foods and meals that Glooko sends without an id, synced through the connector into the real stores. Each day counts
/// every food once, whichever sync brings it.
/// </summary>
[Trait("Category", "Unit")]
public sealed class GlookoFoodsWithoutIdTests : IDisposable
{
    private const string Source = DataSources.GlookoConnector;
    private static readonly DateTime Noon = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTreatmentStore _store = new();
    private readonly InMemoryConnectorStateStore _state = new();
    private readonly HashSet<string> _down = [];
    private readonly ListLogger<GlookoConnectorService> _log = new();
    private readonly Mock<IMealMatchingService> _matching = new();
    private readonly GlookoConnectorService _service;
    private readonly ConnectorFoodEntryRepository _entries;
    private readonly MealMatchLinker _linker;
    private object[] _foods = [];
    private object[] _meals = [];
    private bool _foodsLastPage = true;
    private string? _sessionEndsAt;
    private int _reads;

    public GlookoFoodsWithoutIdTests()
    {
        var contexts = _store.Context.AsFactory();
        _entries = new ConnectorFoodEntryRepository(
            contexts, NullLogger<ConnectorFoodEntryRepository>.Instance, TimeProvider.System);
        var owner = new Mock<Nocturne.Core.Contracts.Identity.ITenantOwnerResolver>();
        owner.Setup(o => o.GetOwnerSubjectIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync("owner");
        var metadata = PurifyingMetadataPublisher.Create(
            connectorFoodEntries: new ConnectorFoodEntryService(
                _entries, _matching.Object, TimeProvider.System, NullLogger<ConnectorFoodEntryService>.Instance),
            tenantOwner: owner.Object);
        var carbs = new CarbIntakeRepository(
            contexts, Mock.Of<IDuplicateLinker>(), new Nocturne.API.Services.Audit.AuditContext { IsSystem = true },
            NullLogger<CarbIntakeRepository>.Instance, _store.Changes);

        _linker = new MealMatchLinker(_entries, carbs, new TreatmentFoodRepository(contexts), UnannouncedFoods.Create(), NullLogger<MealMatchLinker>.Instance);

        var publisher = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        publisher.SetupGet(p => p.Treatments).Returns(Breakable<ITreatmentPublisher>.Over(_store.Publisher, _down));
        publisher.SetupGet(p => p.Metadata).Returns(Breakable<IMetadataPublisher>.Over(metadata, _down));
        publisher.SetupGet(p => p.State).Returns(_state);
        _service = new GlookoConnectorService(
            new HttpClient(new FakeHttpHandler(Answer)),
            new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            _log,
            Mock.Of<IRetryDelayStrategy>(),
            new SignedIn(),
            new FakeTimeProvider(new DateTimeOffset(Noon.AddDays(1))),
            publisher.Object,
            mealMatchLinker: _linker,
            endpointPause: TimeSpan.Zero);
    }

    public void Dispose() => _store.Dispose();

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        if (request.RequestUri!.AbsolutePath != _sessionEndsAt)
            return Page(request);
        _sessionEndsAt = null;
        return FakeHttpHandler.Status(HttpStatusCode.Unauthorized);
    }

    private HttpResponseMessage Page(HttpRequestMessage request) => request.RequestUri!.AbsolutePath switch
    {
        GlookoConstants.FoodsPath when !_foodsLastPage =>
            FakeHttpHandler.Json(JsonSerializer.Serialize(new { foods = _foods, lastPage = false })),
        GlookoConstants.FoodsPath => FakeHttpHandler.Json(JsonSerializer.Serialize(new
        {
            foods = _foods,
            lastPage = true,
            lastUpdatedAt = $"2026-12-04T00:00:{++_reads:00}.000Z",
            lastGuid = $"read-{_reads}",
        })),
        GlookoConstants.V3GraphDataPath => FakeHttpHandler.Json("""{"series":{}}"""),
        GlookoConstants.V3HistoriesPath => FakeHttpHandler.Json(JsonSerializer.Serialize(new
        {
            histories = _meals.Select(meal => new { type = "meals", item = meal }),
        })),
        _ => FakeHttpHandler.Json("""{"lastPage":true}"""),
    };

    private static object Food(string? name, double? carbs = 30, double protein = 0, string? guid = null, int hour = 12, bool deleted = false) => new
    {
        timestamp = $"2026-12-03T{hour:00}:00:00Z",
        pumpTimestamp = $"2026-12-03T{hour:00}:00:00Z",
        carbs,
        protein,
        name,
        guid,
        softDeleted = deleted,
    };

    private static object Meal(int hour, double? carbs, params object[] foods) => new
    {
        timestamp = $"2026-12-03T{hour:00}:00:00Z",
        carbs,
        type = "meal",
        foods,
    };

    private static object MealFood(string name, double? carbs, string? guid = null) => new { name, carbs, guid };

    private Task<SyncResult> CursorAsync(params object[] foods) => SyncAsync(ssv2: true, null, foods);

    private Task<SyncResult> WindowAsync(params object[] foods) =>
        SyncAsync(ssv2: false, [SyncDataType.Food, SyncDataType.CarbIntake], foods);

    private Task<SyncResult> SyncAsync(bool ssv2, SyncDataType[]? types, object[] foods)
    {
        _foods = foods;
        return RunAsync(ssv2, v3: false, types ?? [SyncDataType.Food, SyncDataType.CarbIntake], from: ssv2 ? null : Noon.AddHours(-12));
    }

    private Task<SyncResult> MealsAsync(params object[] meals)
    {
        _meals = meals;
        return RunAsync(ssv2: false, v3: true, [SyncDataType.Food, SyncDataType.CarbIntake], Noon.AddHours(-12));
    }

    private Task<SyncResult> RunAsync(bool ssv2, bool v3, SyncDataType[] types, DateTime? from) =>
        _service.SyncDataAsync(
            new SyncRequest { DataTypes = [.. types], From = from, To = from is null ? null : Noon.AddDays(1) },
            new GlookoConnectorConfiguration
            {
                Email = "user@example.com",
                Password = "secret",
                Server = GlookoConstants.RegionEU,
                UseV3Api = v3,
                UseSsv2Sync = ssv2,
            },
            CancellationToken.None);

    private async Task<double> CarbsOfTheDayAsync() =>
        (await _store.Context.CarbIntakes.AsNoTracking().ToListAsync()).Sum(intake => intake.Carbs);

    private async Task<List<ConnectorFoodEntryEntity>> EntriesAsync() =>
        [.. (await _store.Context.ConnectorFoodEntries.AsNoTracking().ToListAsync()).OrderBy(e => e.ExternalEntryId, StringComparer.Ordinal)];

    private async Task<List<string>> NamesAsync() => [.. (await EntriesAsync()).Select(entry => entry.MealName)];

    private async Task DeleteCarbsAsync(bool byUser = true)
    {
        foreach (var row in await _store.Context.CarbIntakes.ToListAsync())
        {
            row.DeletedAt = DateTime.UtcNow;
            _store.Context.Entry(row).Property("DeletedByUser").CurrentValue = byUser;
        }
        await _store.Context.SaveChangesAsync();
        _store.Context.ChangeTracker.Clear();
    }

    private async Task<string?> CursorOfFoodsAsync() =>
        (await _state.VendorAsync(Source, GlookoConstants.Ssv2CursorKey(GlookoConstants.FoodsPath, SyncDataType.Food)))?.ToJsonString();

    /// <summary>Gives both types the cursor of the one that ran, so the next read holds only what changed for the other one too.</summary>
    private void ReadOnForBothTypes()
    {
        var cursor = _state.Vendor.Single(entry => entry.Key.StartsWith(GlookoConstants.FoodsPath, StringComparison.Ordinal)).Value;
        foreach (var type in new[] { SyncDataType.Food, SyncDataType.CarbIntake })
            _state.Vendor[GlookoConstants.Ssv2CursorKey(GlookoConstants.FoodsPath, type)] = cursor.DeepClone();
    }

    [Fact]
    public async Task Another_food_with_the_same_time_and_carbs_in_a_later_cursor_read_is_stored_beside_the_first()
    {
        await CursorAsync(Food("Rice"));

        var result = await CursorAsync(Food("Bread"));

        (await CarbsOfTheDayAsync()).Should().Be(60);
        (await NamesAsync()).Should().Equal("Rice", "Bread");
        (await EntriesAsync()).Select(entry => entry.MatchedCarbIntakeId).Should().OnlyHaveUniqueItems().And.NotContainNulls();
        result.FoodsNotToldApart.Should().Be(0);
    }

    [Fact]
    public async Task Each_further_food_gets_the_next_number()
    {
        await CursorAsync(Food("Rice"));
        await CursorAsync(Food("Bread"));

        await CursorAsync(Food("Corn"), Food("Dates"));
        await CursorAsync(Food("Eggs"));

        (await CarbsOfTheDayAsync()).Should().Be(150);
        (await NamesAsync()).Should().BeEquivalentTo("Rice", "Bread", "Corn", "Dates", "Eggs");
    }

    [Theory]
    [InlineData("Rice")]
    [InlineData(" rice ")]
    public async Task The_same_food_again_updates_its_entry_and_adds_no_carbs(string name)
    {
        await CursorAsync(Food("Rice"));
        var before = (await EntriesAsync()).Single();

        var result = await CursorAsync(Food(name, protein: 7));

        (await CarbsOfTheDayAsync()).Should().Be(30);
        var entry = (await EntriesAsync()).Should().ContainSingle().Which;
        (entry.Id, entry.Protein, entry.MatchedCarbIntakeId).Should().Be((before.Id, 7m, before.MatchedCarbIntakeId));
        result.FoodsNotToldApart.Should().Be(0);
    }

    [Theory]
    [InlineData("Milk <b>warm</b>")]
    [InlineData("A name that is longer than the fifty characters of its column, by much")]
    public async Task A_name_is_compared_as_it_is_stored(string name)
    {
        await CursorAsync(Food(name));

        await CursorAsync(Food(name));

        (await CarbsOfTheDayAsync()).Should().Be(30);
        (await EntriesAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task Two_foods_with_one_name_in_one_answer_are_two_foods()
    {
        await CursorAsync(Food("Rice"));

        var result = await CursorAsync(Food("Rice"), Food("Rice"));

        (await CarbsOfTheDayAsync()).Should().Be(60);
        result.FoodsNotToldApart.Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task A_food_with_no_name_is_left_out_beside_a_stored_one_and_counted(string? name)
    {
        await CursorAsync(Food("Rice"));

        var result = await CursorAsync(Food(name, protein: 9));

        (await CarbsOfTheDayAsync()).Should().Be(30);
        (await EntriesAsync()).Should().ContainSingle().Which.Protein.Should().Be(0);
        result.FoodsNotToldApart.Should().Be(1);
        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task A_food_is_left_out_and_counted_while_the_name_of_the_stored_one_is_not_known()
    {
        await SyncAsync(ssv2: true, [SyncDataType.CarbIntake], [Food("Rice")]);
        (await EntriesAsync()).Should().BeEmpty();
        ReadOnForBothTypes();

        var result = await CursorAsync(Food("Bread"));

        (await CarbsOfTheDayAsync()).Should().Be(30);
        result.FoodsNotToldApart.Should().Be(1);
    }

    [Fact]
    public async Task A_food_with_no_name_is_left_out_beside_another_one_while_no_carbs_are_synced()
    {
        await SyncAsync(ssv2: true, [SyncDataType.Food], [Food(null)]);

        var result = await SyncAsync(ssv2: true, [SyncDataType.Food], [Food(null, protein: 9)]);

        (await EntriesAsync()).Should().ContainSingle().Which.Protein.Should().Be(0);
        result.FoodsNotToldApart.Should().Be(1);
    }

    [Fact]
    public async Task A_named_food_does_not_take_the_entry_of_one_with_no_name()
    {
        await SyncAsync(ssv2: true, [SyncDataType.Food], [Food(null)]);
        ReadOnForBothTypes();

        var result = await CursorAsync(Food("Bread"));

        (await NamesAsync()).Should().Equal("");
        result.FoodsNotToldApart.Should().Be(1);
    }

    [Fact]
    public async Task Foods_with_no_name_are_all_stored_when_nothing_is_stored_at_their_time()
    {
        var result = await CursorAsync(Food(null), Food("Rice"));

        (await CarbsOfTheDayAsync()).Should().Be(60);
        result.FoodsNotToldApart.Should().Be(0);
    }

    [Fact]
    public async Task A_window_with_both_foods_keeps_each_under_its_own_name_after_two_syncs()
    {
        await CursorAsync(Food("Rice"));
        await CursorAsync(Food("Bread"));
        var before = await EntriesAsync();

        var result = await WindowAsync(Food("Bread", protein: 3), Food("Rice", protein: 5));

        (await CarbsOfTheDayAsync()).Should().Be(60);
        (await EntriesAsync()).Select(entry => (entry.Id, entry.MealName, entry.Protein))
            .Should().Equal((before[0].Id, "Rice", 5m), (before[1].Id, "Bread", 3m));
        result.FoodsNotToldApart.Should().Be(0);
    }

    /// <summary>Neither name can be compared: the food entries are off, or the food has none.</summary>
    [Theory]
    [InlineData("Rice", false)]
    [InlineData(null, true)]
    public async Task A_deleted_twin_does_not_take_the_carbs_of_the_food_that_is_still_there(string? name, bool entries)
    {
        SyncDataType[] types = entries ? [SyncDataType.Food, SyncDataType.CarbIntake] : [SyncDataType.CarbIntake];
        await SyncAsync(ssv2: true, types, [Food(name)]);

        (await SyncAsync(ssv2: true, types, [Food(name, deleted: true), Food(name)])).Success.Should().BeTrue();

        (await CarbsOfTheDayAsync()).Should().Be(30);
    }

    [Fact]
    public async Task Foods_deleted_one_after_the_other_each_take_their_own_carbs_with_them()
    {
        await CursorAsync(Food("Apple"), Food("Bread"), Food("Cake"));

        await CursorAsync(Food("Apple", deleted: true), Food("Bread"), Food("Cake"));
        (await CarbsOfTheDayAsync()).Should().Be(60);

        await CursorAsync(Food("Bread", deleted: true), Food("Cake"));
        (await CarbsOfTheDayAsync()).Should().Be(30);

        await CursorAsync(Food("Cake", deleted: true));
        (await CarbsOfTheDayAsync()).Should().Be(0);
        (await _store.Context.ConnectorFoodEntries.AsNoTracking().ToListAsync())
            .Should().HaveCount(3).And.OnlyContain(entry => entry.Status == ConnectorFoodEntryStatus.Deleted);
    }

    [Fact]
    public async Task A_food_renamed_before_it_was_deleted_takes_the_row_that_still_has_carbs()
    {
        await CursorAsync(Food("Apple"), Food("Bread"));
        await CursorAsync(Food("Apple", deleted: true), Food("Bread"));

        await CursorAsync(Food("Brown bread", deleted: true));

        (await CarbsOfTheDayAsync()).Should().Be(0);
    }

    /// <summary>The entry of a deleted food with no name leaves its number free, so the last food is stored above two free ones.</summary>
    [Fact]
    public async Task A_deleted_food_is_found_above_the_numbers_that_earlier_deletes_left_free()
    {
        await CursorAsync(Food(null), Food(null, protein: 9), Food("Cake"));
        await CursorAsync(Food(null, deleted: true), Food(null, protein: 9, deleted: true), Food("Cake"));
        (await CarbsOfTheDayAsync()).Should().Be(30);

        await CursorAsync(Food("Cake", deleted: true));

        (await CarbsOfTheDayAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_deleted_food_takes_its_own_row_and_a_renamed_one_keeps_what_is_left()
    {
        await CursorAsync(Food("Apple"), Food("Bread"));
        var bread = (await EntriesAsync()).Single(entry => entry.MealName == "Bread").Id;

        await CursorAsync(Food("Apple", deleted: true), Food("Brown bread"));

        (await CarbsOfTheDayAsync()).Should().Be(30);
        (await EntriesAsync()).Single(entry => entry.Status != ConnectorFoodEntryStatus.Deleted)
            .Should().Match<ConnectorFoodEntryEntity>(entry => entry.Id == bread && entry.MealName == "Brown bread");
    }

    [Fact]
    public async Task A_window_gives_a_renamed_food_the_row_it_had()
    {
        await CursorAsync(Food("Rice"));

        await WindowAsync(Food("Brown rice"));

        (await CarbsOfTheDayAsync()).Should().Be(30);
        (await NamesAsync()).Should().Equal("Brown rice");
    }

    [Fact]
    public async Task A_window_that_was_cut_off_is_a_part()
    {
        await CursorAsync(Food("Rice"));
        _foodsLastPage = false;

        await WindowAsync(Food("Bread"));

        (await CarbsOfTheDayAsync()).Should().Be(60);
        (await NamesAsync()).Should().Equal("Rice", "Bread");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Carbs_that_a_person_deleted_stay_deleted_and_a_new_food_at_that_time_is_stored(bool cursor)
    {
        await CursorAsync(Food("Rice"));
        await DeleteCarbsAsync();

        await (cursor ? CursorAsync(Food("Rice")) : WindowAsync(Food("Rice")));
        (await CarbsOfTheDayAsync()).Should().Be(0);

        await (cursor ? CursorAsync(Food("Bread")) : WindowAsync(Food("Bread")));
        (await CarbsOfTheDayAsync()).Should().Be(30);
        (await NamesAsync()).Should().Equal("Rice", "Bread");
    }

    [Fact]
    public async Task Foods_come_back_after_a_delete_that_lets_them()
    {
        await CursorAsync(Food("Rice"), Food("Bread"), Food(null));
        await DeleteCarbsAsync(byUser: false);
        await _store.Context.ConnectorFoodEntries.ExecuteDeleteAsync();
        _store.Context.ChangeTracker.Clear();

        var result = await CursorAsync(Food("Rice"), Food("Bread"), Food(null));

        (await CarbsOfTheDayAsync()).Should().Be(90);
        result.FoodsNotToldApart.Should().Be(0);
    }

    [Theory]
    [InlineData("Rice")]
    [InlineData(null)]
    public async Task An_id_that_a_delete_keeps_out_is_taken_by_a_food_with_no_known_name(string? name)
    {
        await SyncAsync(ssv2: true, [SyncDataType.Food], [Food("Rice")]);
        await _entries.PurgeSourceAsync(Source, keepOut: true);
        _store.Context.ChangeTracker.Clear();
        ReadOnForBothTypes();

        var result = await CursorAsync(Food(name));

        (await EntriesAsync()).Should().BeEmpty();
        (await CarbsOfTheDayAsync()).Should().Be(0);
        result.FoodsNotToldApart.Should().Be(1);
    }

    [Theory]
    [InlineData(nameof(IMetadataPublisher.GetTakenFoodEntryIdsAsync))]
    [InlineData(nameof(ITreatmentPublisher.GetHeldCarbIntakeIdsAsync))]
    public async Task A_failed_read_of_the_stored_ids_stores_no_food_and_keeps_the_cursor(string read)
    {
        await CursorAsync(Food("Rice"));
        var cursor = await CursorOfFoodsAsync();
        _down.Add(read);

        var result = await CursorAsync(Food("Bread"));

        result.Success.Should().BeFalse();
        result.Errors.Should().Contain(error => error.Contains("Food")).And.Contain(error => error.Contains("CarbIntake"));
        (await CarbsOfTheDayAsync()).Should().Be(30);
        (await NamesAsync()).Should().Equal("Rice");
        (await CursorOfFoodsAsync()).Should().Be(cursor);

        _down.Clear();
        await CursorAsync(Food("Bread"));
        (await CarbsOfTheDayAsync()).Should().Be(60);
        (await CursorOfFoodsAsync()).Should().NotBe(cursor);
    }

    [Theory]
    [InlineData(nameof(ITreatmentPublisher.PublishCarbIntakesAsync), "Bread")]
    [InlineData(nameof(IMetadataPublisher.PublishConnectorFoodEntriesAsync), "Bread")]
    [InlineData(nameof(ITreatmentPublisher.PublishCarbIntakesAsync), null)]
    [InlineData(nameof(IMetadataPublisher.PublishConnectorFoodEntriesAsync), null)]
    public async Task The_next_sync_completes_a_batch_that_was_stored_in_part(string write, string? name)
    {
        await CursorAsync(Food("Tea", carbs: 1));
        _down.Add(write);
        (await CursorAsync(Food(name), Food("Rice"), Food("Nuts", guid: "nuts"))).Success.Should().BeFalse();
        _down.Clear();

        var result = await CursorAsync(Food(name), Food("Rice"), Food("Nuts", guid: "nuts"));

        result.Success.Should().BeTrue();
        result.FoodsNotToldApart.Should().Be(0);
        (await CarbsOfTheDayAsync()).Should().Be(91);
        (await NamesAsync()).Should().BeEquivalentTo("Tea", name ?? "", "Rice", "Nuts");
        (await EntriesAsync()).Should().OnlyContain(entry => entry.Status == ConnectorFoodEntryStatus.Matched);
    }

    [Fact]
    public async Task A_window_stores_the_carbs_of_foods_whose_entries_are_refused()
    {
        _down.Add(nameof(IMetadataPublisher.PublishConnectorFoodEntriesAsync));

        (await WindowAsync(Food("Rice"))).Success.Should().BeFalse();

        (await CarbsOfTheDayAsync()).Should().Be(30);
    }

    [Fact]
    public async Task A_food_that_brings_its_carbs_raises_no_match_suggestion()
    {
        await CursorAsync(Food("Rice"));
        _matching.Verify(m => m.ProcessNewFoodEntriesAsync(
            It.IsAny<string>(), It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()), Times.Never);

        await SyncAsync(ssv2: true, [SyncDataType.Food], [Food("Corn", carbs: 8)]);
        _matching.Verify(m => m.ProcessNewFoodEntriesAsync(
            It.IsAny<string>(), It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_food_linked_while_its_carbs_were_unknown_adds_none_once_they_are_sent()
    {
        await CursorAsync(Food("Toast", guid: "toast"), Food("Bread"), Food("Rice", carbs: null));
        _matching.Verify(m => m.ProcessNewFoodEntriesAsync(
            It.IsAny<string>(), It.Is<IEnumerable<Guid>>(ids => ids.Count() == 1), It.IsAny<CancellationToken>()), Times.Once);
        var (rice, toast) = await LinkToCarbsOfAsync("Rice", "Toast");

        for (var sync = 0; sync < 2; sync++)
        {
            var result = await CursorAsync(Food("Rice"));

            result.FoodsNotToldApart.Should().Be(0);
            (await CarbsOfTheDayAsync()).Should().Be(60);
            var entries = await EntriesAsync();
            entries.Should().HaveCount(3);
            var entry = entries.Single(e => e.FoodName == "Rice");
            (entry.Id, entry.Carbs, entry.MatchedCarbIntakeId).Should().Be((rice, 30m, toast));
        }
    }

    [Fact]
    public async Task A_food_linked_while_its_meal_had_no_id_and_no_total_adds_no_carbs_once_the_total_is_sent()
    {
        var dinner = Meal(19, 25, MealFood("Toast", 25));
        await MealsAsync(dinner, Meal(8, null, MealFood("Jam", null)));
        var (jam, toast) = await LinkToCarbsOfAsync("Jam", "Toast");

        for (var sync = 0; sync < 2; sync++)
        {
            await MealsAsync(dinner, Meal(8, 20, MealFood("Jam", 20)));

            (await CarbsOfTheDayAsync()).Should().Be(25);
            var entries = await EntriesAsync();
            entries.Should().HaveCount(2);
            var entry = entries.Single(e => e.FoodName == "Jam");
            (entry.Id, entry.Carbs, entry.MatchedCarbIntakeId).Should().Be((jam, 20m, toast));
        }
    }

    /// <summary>Links a food to the carbs of another one, as a person does.</summary>
    private async Task<(Guid Entry, Guid? CarbIntake)> LinkToCarbsOfAsync(string food, string other)
    {
        var entries = await EntriesAsync();
        var entry = entries.Single(e => e.FoodName == food);
        var carbIntake = entries.Single(e => e.FoodName == other).MatchedCarbIntakeId!.Value;
        (await _linker.LinkAsync(entry.Id, carbIntake, carbs: null, timeOffsetMinutes: 0)).Should().Be(AcceptMatchOutcome.Linked);
        _store.Context.ChangeTracker.Clear();
        return (entry.Id, carbIntake);
    }

    [Fact]
    public async Task Each_same_named_food_of_two_meals_without_an_id_is_linked_to_its_own_meal()
    {
        object[] meals = [Meal(8, 20, MealFood("Toast", 20)), Meal(19, 25, MealFood("Toast", 25))];
        await MealsAsync(meals);
        var first = await EntriesAsync();
        first.Should().HaveCount(2);

        await MealsAsync(meals);

        var intakes = await _store.Context.CarbIntakes.AsNoTracking().ToDictionaryAsync(intake => intake.Id);
        intakes.Should().HaveCount(2);
        var entries = await EntriesAsync();
        entries.Select(entry => (entry.Id, entry.ExternalEntryId, entry.MatchedCarbIntakeId))
            .Should().Equal(first.Select(entry => (entry.Id, entry.ExternalEntryId, entry.MatchedCarbIntakeId)));
        entries.Select(entry => ((decimal)intakes[entry.MatchedCarbIntakeId!.Value].Carbs, intakes[entry.MatchedCarbIntakeId!.Value].Timestamp))
            .Should().BeEquivalentTo([(20m, Noon.AddHours(-4)), (25m, Noon.AddHours(7))]);
    }

    /// <param name="moved">Whether a person gave the carbs another time.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_row_that_two_meals_shared_goes_to_the_meal_of_its_carbs_and_keeps_its_link(bool moved)
    {
        object[] meals = [Meal(8, 20, MealFood("Toast", 20)), Meal(19, 25, MealFood("Toast", 25))];
        await MealsAsync(meals);
        var breakfast = await _store.Context.CarbIntakes.AsNoTracking().SingleAsync(intake => intake.Carbs == 20);
        var row = await _store.Context.ConnectorFoodEntries.SingleAsync(entry => entry.MatchedCarbIntakeId == breakfast.Id);
        await _store.Context.ConnectorFoodEntries.Where(entry => entry.Id != row.Id).ExecuteDeleteAsync();
        row.ExternalEntryId = "v3meal__Toast";
        row.ConsumedAt = Noon.AddHours(7);
        if (moved)
            (await _store.Context.CarbIntakes.SingleAsync(intake => intake.Id == breakfast.Id)).Timestamp = Noon.AddHours(-3.5);
        await _store.Context.SaveChangesAsync();
        _store.Context.ChangeTracker.Clear();

        await MealsAsync(meals);

        var entries = await EntriesAsync();
        entries.Should().HaveCount(2).And.NotContain(entry => entry.ExternalEntryId == "v3meal__Toast");
        var renamed = entries.Single(entry => entry.Id == row.Id);
        (renamed.Status, renamed.MatchedCarbIntakeId, renamed.Carbs, renamed.ConsumedAt.UtcDateTime)
            .Should().Be((ConnectorFoodEntryStatus.Matched, breakfast.Id, 20m, Noon.AddHours(-4)));
    }

    [Theory]
    [InlineData(300)]
    [InlineData(200)]
    public async Task The_carbs_of_a_food_with_a_long_name_and_its_entry_are_linked(int length)
    {
        await MealsAsync(Meal(8, 20, MealFood(new string('x', length), 20)));

        var entry = (await EntriesAsync()).Should().ContainSingle().Which;
        entry.ExternalEntryId.Length.Should().BeLessThanOrEqualTo(255);
        entry.ExternalFoodId.Length.Should().BeLessThanOrEqualTo(255);
        entry.Status.Should().Be(ConnectorFoodEntryStatus.Matched);
        (await _store.Context.Foods.AsNoTracking().SingleAsync()).ExternalId.Should().Be(entry.ExternalFoodId);
    }

    [Fact]
    public async Task The_log_adds_up_the_foods_and_meals_of_every_date_chunk()
    {
        _meals = [Meal(8, 20, MealFood("Toast", 20), MealFood("Jam", 5, guid: "jam"))];

        await RunAsync(ssv2: false, v3: true, [SyncDataType.Food], Noon.AddDays(-20));

        Counts().Should().Contain("Read 4 foods, 2 without an id, and 2 meals, 2 without an id. 0 foods were taken");
    }

    [Fact]
    public async Task The_log_counts_the_foods_taken_as_a_stored_one()
    {
        await CursorAsync(Food("Rice"));
        await CursorAsync(Food("Rice"), Food(null), Food("Nuts", guid: "nuts"));

        Counts().Should().Contain(
            "Read 3 foods, 2 without an id, and 0 meals, 0 without an id. 1 foods were taken as a stored food with the same name, and 1 were left out");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_food_is_counted_once_when_the_session_ends_after_it_was_read(bool cursor)
    {
        await CursorAsync(Food("Rice"));
        _sessionEndsAt = GlookoConstants.Ssv2CarbsEventsPath;
        _foods = [Food(null)];

        var result = await RunAsync(
            ssv2: true, v3: false, [SyncDataType.Food, SyncDataType.CarbIntake], cursor ? null : Noon.AddHours(-12));

        _sessionEndsAt.Should().BeNull();
        result.FoodsNotToldApart.Should().Be(cursor ? 1 : 0);
        Counts().Should().Contain("Read 1 foods, 1 without an id");
    }

    private string Counts() => _log.Messages.Last(message => message.Contains("] Read "));

    /// <summary>A publisher whose named members fail as a store that is down does.</summary>
    public class Breakable<T> : DispatchProxy where T : class
    {
        private T _inner = null!;
        private HashSet<string> _down = null!;

        public static T Over(T inner, HashSet<string> down)
        {
            var proxy = Create<T, Breakable<T>>();
            ((Breakable<T>)(object)proxy)._inner = inner;
            ((Breakable<T>)(object)proxy)._down = down;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (!_down.Contains(method!.Name))
                return method.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
            if (method.ReturnType == typeof(Task<bool>))
                return Task.FromResult(false);
            if (method.ReturnType == typeof(Task<IReadOnlyList<ConnectorFoodEntry>>))
                return Task.FromResult<IReadOnlyList<ConnectorFoodEntry>?>(null);
            throw new ConnectorStoreUnavailableException("down", new InvalidOperationException());
        }
    }

    private sealed class SignedIn() : GlookoAuthTokenProvider(
        new HttpClient(), new ConnectorTokenCache(TimeProvider.System),
        new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null), ResolvedTenant.Accessor(),
        NullLogger<GlookoAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), TimeProvider.System)
    {
        protected override Task<(string? Token, DateTime ExpiresAt, IReadOnlyDictionary<string, string>? Metadata)> AcquireTokenAsync(
            GlookoConnectorConfiguration config, CancellationToken cancellationToken) =>
            Task.FromResult<(string?, DateTime, IReadOnlyDictionary<string, string>?)>((
                "session", DateTime.UtcNow.AddHours(1),
                new Dictionary<string, string>
                {
                    ["SessionCookie"] = "session",
                    ["UserData"] = JsonSerializer.Serialize(
                        new GlookoUserData { User = new GlookoUserLogin { GlookoCode = "eu-test-code" } }),
                }));
    }
}
