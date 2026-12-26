using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>
/// A food Glooko sends with no carbs value is left out and counted, and one it sends with 0 g is not unknown.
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
                (GlookoV4TreatmentMapper.V3FoodEntryExternalId("zero", "meal-1", "Tea"), 0m),
                (GlookoV4TreatmentMapper.V3FoodEntryExternalId("known", "meal-1", "Toast"), 30m));
        _mapper.MapV3HistoryMealsToCarbIntakes(histories).Should().ContainSingle().Which.Carbs.Should().Be(50);
        _mapper.FoodRecords(histories).Count(f => f.IsUnread).Should().Be(2);
    }

    [Fact]
    public void A_v3_food_left_out_does_not_change_the_id_of_a_food_with_the_same_name()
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

        var known = _mapper.MapV3HistoryMealsToConnectorEntries(Meal(20)).Single(e => e.Entry.Carbs == 30);

        _mapper.MapV3HistoryMealsToConnectorEntries(Meal(null)).Should().ContainSingle()
            .Which.Entry.ExternalEntryId.Should().Be(known.Entry.ExternalEntryId);
    }

    [Theory]
    [InlineData("not a time")]
    [InlineData("")]
    [InlineData(null)]
    public void A_food_of_a_meal_with_an_unreadable_time_is_not_counted_for_its_carbs(string? timestamp)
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
        _mapper.FoodRecords(histories).Count(f => f.IsUnread).Should().Be(0);
    }

    [Fact]
    public void A_v2_food_with_neither_carbs_field_is_counted_and_makes_no_record()
    {
        var batch = JsonSerializer.Deserialize<GlookoBatchData>(
            """
            {"foods":[
              {"timestamp":"2026-06-20T12:00:00.000Z","guid":"absent","name":"Jam","softDeleted":false},
              {"timestamp":"2026-06-20T12:00:00.000Z","guid":"null","name":"Juice","carbs":null,"carbohydrateGrams":null},
              {"timestamp":"2026-06-20T12:00:00.000Z","guid":"zero","name":"Tea","carbs":0},
              {"timestamp":"2026-06-20T12:00:00.000Z","guid":"grams","name":"Toast","carbohydrateGrams":30.0}]}
            """)!;

        _mapper.MapFoodsToConnectorEntries(batch).Should().ContainSingle().Which.Entry.Carbs.Should().Be(30m);
        _mapper.MapBatchData(batch).carbs.Should().ContainSingle().Which.Carbs.Should().Be(30);
        _mapper.FoodRecords(batch).Count(f => f.IsUnread).Should().Be(2);
    }
}
