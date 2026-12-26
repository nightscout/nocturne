using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>
/// A food Glooko sends with no carbs value is kept with unknown carbs, and one it sends with 0 g has 0 g.
/// </summary>
[Trait("Category", "Unit")]
public class GlookoFoodWithoutCarbsTests
{
    private readonly GlookoV4TreatmentMapper _mapper = new(
        "glooko-connector",
        OneZoneGlookoTime.Unzoned(),
        NullLogger.Instance);

    [Fact]
    public void A_v3_meal_keeps_its_total_and_its_other_foods()
    {
        var histories = JsonSerializer.Deserialize<GlookoV3HistoriesResponse>(
            """
            {"histories":[{"type":"meals","guid":"meal-1","item":{
              "guid":"meal-1","timestamp":"2026-01-10T08:00:00Z","type":"breakfast","carbs":50.0,"softDeleted":false,
              "foods":[
                {"guid":"absent","name":"Jam"},
                {"guid":"null","name":"Juice","carbs":null},
                {"guid":"deleted","name":"Cake","carbs":40.0,"softDeleted":true},
                {"guid":"deleted-absent","name":"Honey","softDeleted":true},
                {"guid":"zero","name":"Tea","carbs":0},
                {"guid":"known","name":"Toast","carbs":30.0,"softDeleted":false}]}},
              {"type":"meals","guid":"meal-2","item":{
              "guid":"meal-2","timestamp":"2026-01-10T09:00:00Z","carbs":20.0,"softDeleted":true,
              "foods":[{"guid":"of-deleted","name":"Jam"}]}}]}
            """)!;

        _mapper.MapV3HistoryMealsToConnectorEntries(histories).Select(e => (e.Entry.ExternalEntryId, e.Entry.Carbs))
            .Should().Equal(
                ("absent", null),
                ("null", null),
                (GlookoV4TreatmentMapper.V3FoodEntryExternalId("zero", "meal-1", "Tea"), 0m),
                (GlookoV4TreatmentMapper.V3FoodEntryExternalId("known", "meal-1", "Toast"), 30m));
        _mapper.MapV3HistoryMealsToCarbIntakes(histories).Should().ContainSingle().Which.Carbs.Should().Be(50);
    }

    [Fact]
    public void A_v3_food_keeps_its_id_when_its_carbs_become_known()
    {
        GlookoV3HistoriesResponse Meal(double? jam) => new()
        {
            Histories =
            [
                new GlookoV3HistoryEntry
                {
                    Type = "meals",
                    Item = new GlookoV3HistoryMeal
                    {
                        Guid = "meal-1", Timestamp = "2026-01-10T08:00:00Z", Carbs = 50,
                        Foods =
                        [
                            new GlookoV3HistoryFood { Name = "Jam", Carbs = jam },
                            new GlookoV3HistoryFood { Name = "Jam", Carbs = 30 },
                        ],
                    },
                },
            ],
        };

        string IdOf(double? jam, decimal? carbs) =>
            _mapper.MapV3HistoryMealsToConnectorEntries(Meal(jam)).Single(e => e.Entry.Carbs == carbs).Entry.ExternalEntryId;

        IdOf(null, null).Should().Be(IdOf(20, 20));
        IdOf(null, 30).Should().Be(IdOf(20, 30));
    }

    /// <summary>The key of a meal with no guid holds its carbs, which the graph can give when the total is missing.</summary>
    [Fact]
    public void A_food_of_a_meal_with_no_guid_names_the_id_it_had_before_the_graph_gave_the_carbs()
    {
        var histories = JsonSerializer.Deserialize<GlookoV3HistoriesResponse>(
            """{"histories":[{"type":"meals","item":{"timestamp":"2026-01-10T08:00:00Z","foods":[{"name":"Jam"}]}}]}""")!;
        var graph = JsonSerializer.Deserialize<GlookoV3GraphResponse>(
            $$$"""{"series":{"carbAll":[{"x":{{{DateTimeOffset.Parse("2026-01-10T08:00:00Z").ToUnixTimeSeconds()}}},"yOrig":40}]}}""")!;

        var before = _mapper.MapV3HistoryMealsToConnectorEntries(histories).Single();
        var now = _mapper.MapV3HistoryMealsToConnectorEntries(histories, graphData: graph).Single();

        before.Entry.UnmeasuredEntryIds.Should().BeEmpty();
        now.Entry.ExternalEntryId.Should().NotBe(before.Entry.ExternalEntryId);
        now.Entry.UnmeasuredEntryIds.Should().Equal(before.Entry.ExternalEntryId);
    }

    [Theory]
    [InlineData("not a time")]
    [InlineData("")]
    [InlineData(null)]
    public void A_food_of_a_meal_with_an_unreadable_time_is_left_out(string? timestamp)
    {
        var histories = new GlookoV3HistoriesResponse
        {
            Histories =
            [
                new GlookoV3HistoryEntry
                {
                    Type = "meals",
                    Item = new GlookoV3HistoryMeal
                    {
                        Guid = "meal-1", Timestamp = timestamp, Carbs = 50,
                        Foods = [new GlookoV3HistoryFood { Name = "Jam" }],
                    },
                },
            ],
        };

        _mapper.MapV3HistoryMealsToConnectorEntries(histories).Should().BeEmpty();
    }

    [Fact]
    public void A_v2_food_makes_an_entry_with_what_is_known_and_a_carb_intake_only_when_it_has_carbs()
    {
        var batch = JsonSerializer.Deserialize<GlookoBatchData>(
            """
            {"foods":[
              {"timestamp":"2026-06-20T12:00:00.000Z","guid":"absent","name":"Jam","fat":0,"softDeleted":false},
              {"timestamp":"2026-06-20T12:00:00.000Z","guid":"null","name":"Juice","carbs":null,"carbohydrateGrams":null},
              {"timestamp":"2026-06-20T12:00:00.000Z","guid":"zero","name":"Tea","carbs":0},
              {"timestamp":"2026-06-20T12:00:00.000Z","guid":"grams","name":"Toast","carbs":0,"carbohydrateGrams":30.0}]}
            """)!;

        var imports = _mapper.MapFoodsToConnectorEntries(batch);

        imports.Select(i => (i.Entry.ExternalEntryId, i.Entry.Carbs, HasIntake: i.CarbIntakeLegacyId is not null))
            .Should().Equal(("absent", null, false), ("null", null, false), ("zero", 0m, false), ("grams", 30m, true));
        var jam = imports[0].Entry;
        (jam.Protein, jam.Fat, jam.Energy, jam.Food!.Name, jam.Food.Carbs).Should().Be((null, 0m, null, "Jam", null));
        _mapper.MapBatchData(batch).carbs.Should().ContainSingle()
            .Which.Should().Match<CarbIntake>(c => c.Carbs == 30 && c.LegacyId == imports[3].CarbIntakeLegacyId);
    }

    [Fact]
    public void A_live_v2_food_is_left_out_only_when_its_time_cannot_be_read()
    {
        var batch = JsonSerializer.Deserialize<GlookoBatchData>(
            """
            {"foods":[
              {"timestamp":"2026-06-20T12:00:00.000Z","guid":"no-carbs","name":"Jam"},
              {"timestamp":"someday","guid":"no-time","name":"Tea","carbs":5},
              {"timestamp":"someday","guid":"deleted","name":"Tea","carbs":5,"softDeleted":true}]}
            """)!;

        _mapper.MapFoodsToConnectorEntries(batch).Should().ContainSingle().Which.Entry.ExternalEntryId.Should().Be("no-carbs");
        _mapper.FoodRecords(batch).Where(f => f.IsUnread).Select(f => f.Key).Should().Equal("food:no-time");
    }

    private IReadOnlyList<ConnectorFoodEntryImport> Guidless(params (string Name, double? Carbs)[] foods) =>
    [
        .. _mapper.MapFoodsToConnectorEntries(new GlookoBatchData
        {
            Foods =
            [
                .. foods.Select(f => new GlookoFood { Timestamp = "2026-06-20T12:00:00.000Z", Name = f.Name, Carbs = f.Carbs }),
            ],
        }).Select(i => i.Entry),
    ];

    [Fact]
    public void A_v2_food_with_no_guid_names_the_id_it_had_while_its_carbs_were_unknown()
    {
        var unknown = Guidless(("Jam", null), ("Soup", null), ("Jam", null));
        string[] stored = [.. unknown.Select(e => e.ExternalEntryId)];
        stored.Should().OnlyHaveUniqueItems();

        var known = Guidless(("Jam", 5), ("Soup", 7), ("Jam", 9));

        known.Select(e => e.ExternalEntryId).Should().OnlyHaveUniqueItems().And.NotIntersectWith(stored);
        known[0].UnmeasuredEntryIds.Should().BeEquivalentTo([stored[0], stored[2]]);
        known[1].UnmeasuredEntryIds.Should().Equal(stored[1]);
    }

    [Fact]
    public void A_v2_food_with_no_guid_never_names_the_id_of_a_twin_whose_carbs_are_still_unknown()
    {
        var foods = Guidless(("Jam", 5), ("Jam", null));

        foods[0].UnmeasuredEntryIds.Should().ContainSingle().Which.Should().NotBe(foods[1].ExternalEntryId);
    }

    [Fact]
    public void Only_a_deleted_v2_food_names_a_stored_carb_intake_to_take_away()
    {
        GlookoFood Food(string guid, double? carbs, bool deleted = false) =>
            new() { Guid = guid, Timestamp = "2026-06-20T12:00:00.000Z", Carbs = carbs, SoftDeleted = deleted };

        var (_, carbs) = _mapper.LeftOutRows(new GlookoBatchData
        {
            Foods = [Food("unknown", null), Food("zero", 0), Food("gone", null, deleted: true)],
        });

        carbs.Should().ContainSingle().Which.LegacyId
            .Should().Be(GlookoV4TreatmentMapper.FoodCarbIntakeLegacyId("gone", default, 0));
    }
}
