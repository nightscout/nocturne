using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

public class GlookoV2FoodMappingTests
{
    private static GlookoV4TreatmentMapper Mapper(ILogger? logger = null) => new(
        "glooko-connector",
        OneZoneGlookoTime.Unzoned(new GlookoConnectorConfiguration { TimezoneOffset = 2 }),
        logger ?? NullLogger.Instance);

    [Theory]
    [InlineData(20, 30, 20)]
    [InlineData(1, 30, 1)]
    [InlineData(0, 30, 30)]
    [InlineData(-1, 30, 30)]
    public void Both_outputs_use_the_pump_time_and_selected_carbs(double carbs, double fallback, double expected)
    {
        var batch = new GlookoBatchData
        {
            Foods = [new GlookoFood
            {
                Guid = "food-1", Name = "Toast", Timestamp = "2026-04-28T09:00:00Z",
                PumpTimestamp = "2026-04-28T10:00:00Z", Carbs = carbs, CarbohydrateGrams = fallback,
            }],
        };
        var mapper = Mapper();

        var intake = mapper.MapBatchData(batch).carbs.Should().ContainSingle().Subject;
        var import = mapper.MapFoodsToConnectorEntries(batch).Should().ContainSingle().Subject;

        intake.Timestamp.Should().Be(new DateTime(2026, 4, 28, 8, 0, 0, DateTimeKind.Utc));
        import.Entry.ConsumedAt.UtcDateTime.Should().Be(intake.Timestamp);
        intake.Carbs.Should().Be(expected);
        import.Entry.Carbs.Should().Be((decimal)expected);
        import.Entry.Food!.Carbs.Should().Be((decimal)expected);
        import.CarbIntakeLegacyId.Should().Be(intake.LegacyId);
    }

    [Theory]
    [InlineData("""{"guid":"f1","name":"Toast","carbs":30,"timestamp":"2026-04-28T10:00:00Z"}""", "Toast", "Toast")]
    [InlineData("""{"guid":"f1","name":"Toast","description":" ","carbs":30,"timestamp":"2026-04-28T10:00:00Z"}""", "Toast", "Toast")]
    [InlineData("""{"guid":"f1","name":"","description":"Breakfast","carbs":30,"timestamp":"2026-04-28T10:00:00Z"}""", "Breakfast", "Breakfast")]
    [InlineData("""{"guid":"f1","name":"Toast","description":"Breakfast","carbs":30,"timestamp":"2026-04-28T10:00:00Z"}""", "Breakfast", "Toast")]
    public void A_food_with_one_of_its_two_texts_takes_it_as_its_name(string food, string meal, string catalog)
    {
        var entry = Mapper().MapFoodsToConnectorEntries(
            new GlookoBatchData { Foods = [JsonSerializer.Deserialize<GlookoFood>(food)!] }).Single().Entry;

        (entry.MealName, entry.Food!.Name).Should().Be((meal, catalog));
    }

    [Theory]
    [InlineData(true, 20, 30)]
    [InlineData(false, 0, 0)]
    [InlineData(false, -1, -2)]
    public void Both_outputs_skip_deleted_or_nonpositive_foods(bool deleted, double carbs, double fallback)
    {
        var batch = new GlookoBatchData
        {
            Foods = [new GlookoFood
            {
                Timestamp = "2026-04-28T10:00:00Z", SoftDeleted = deleted,
                Carbs = carbs, CarbohydrateGrams = fallback,
            }],
        };
        var mapper = Mapper();

        mapper.MapBatchData(batch).carbs.Should().BeEmpty();
        mapper.MapFoodsToConnectorEntries(batch).Should().BeEmpty();
    }

    [Fact]
    public void Both_outputs_skip_malformed_foods_and_continue_with_valid_records()
    {
        var batch = new GlookoBatchData
        {
            Foods = [null!,
                new GlookoFood { Timestamp = "invalid", Carbs = 20 },
                new GlookoFood { Guid = "valid", Timestamp = "2026-04-28T10:00:00Z", Carbs = 30 }],
        };
        var logger = new Mock<ILogger>();
        var mapper = Mapper(logger.Object);

        mapper.MapBatchData(batch).carbs.Should().ContainSingle().Which.LegacyId.Should().Be("glooko_food_valid");
        mapper.MapFoodsToConnectorEntries(batch).Should().ContainSingle().Which.CarbIntakeLegacyId.Should().Be("glooko_food_valid");
        logger.Verify(l => l.Log(
            LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((value, _) => LoggedState.Text(value).Contains("Skipped malformed V2 food")),
            It.IsAny<Exception>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Exactly(2));
    }

    /// <summary>The import skips an entry with no source, and keeps one catalogue food for each food id.</summary>
    [Theory]
    [InlineData("f1", "x1", "Toast", "x1", true)]
    [InlineData("f1", null, "Toast", "f1", true)]
    [InlineData(null, null, null, "", false)]
    public void A_v2_entry_names_its_source_and_its_food(string? guid, string? externalId, string? name, string foodId, bool hasFood)
    {
        var entry = Mapper().MapFoodsToConnectorEntries(new GlookoBatchData
        {
            Foods = [new GlookoFood { Timestamp = "2026-04-28T10:00:00Z", Carbs = 30, Guid = guid, ExternalId = externalId, Name = name }],
        }).Single().Entry;

        (entry.ConnectorSource, entry.ExternalFoodId, entry.Food?.ExternalId)
            .Should().Be(("glooko-connector", foodId, hasFood ? foodId : null));
    }

    /// <summary>The V2 twin of a V3 food has the catalogue id that the V3 history leaves out.</summary>
    [Theory]
    [InlineData("f1", "own", "Toast", "x1", true)]
    [InlineData("f2", "own", "Toast", "own", true)]
    [InlineData("f2", null, "Toast", "Toast", true)]
    [InlineData("deleted", null, "Toast", "Toast", true)]
    [InlineData("f2", "own", null, "own", false)]
    public void A_v3_entry_names_its_source_and_the_food_of_its_v2_twin(
        string guid, string? externalId, string? name, string foodId, bool hasFood)
    {
        GlookoFood[] v2Foods =
        [
            new() { Guid = "f1", ExternalId = "x1", SoftDeleted = false },
            new() { Guid = "deleted", ExternalId = "x2", SoftDeleted = true },
        ];

        var entry = Mapper().MapV3HistoryMealsToConnectorEntries(
            Meal(new GlookoV3HistoryFood { Guid = guid, ExternalId = externalId, Name = name, Carbs = 30 }), v2Foods).Single().Entry;

        (entry.ConnectorSource, entry.ExternalFoodId, entry.Food?.ExternalId)
            .Should().Be(("glooko-connector", foodId, hasFood ? foodId : null));
    }

    [Theory]
    [InlineData(null, null, 1)]
    [InlineData(null, 0.0, 1)]
    [InlineData(null, 0.5, 0.5)]
    [InlineData(0.0, null, 1)]
    public void An_entry_with_no_known_number_of_portions_has_one_and_half_a_serving_stays_half(
        double? quantity, double? servings, double expected) =>
        Entries(quantity, servings).Select(entry => entry.Servings).Should().Equal(expected.ToDecimal(), expected.ToDecimal());

    [Fact]
    public void A_food_with_no_serving_quantity_has_a_portion_of_1() =>
        Entries(quantity: null, servings: null).Select(entry => entry.Food!.Portion).Should().Equal(1, 1);

    /// <summary>The entry of one food as V2 sends it and as the V3 history does.</summary>
    private static ConnectorFoodEntryImport[] Entries(double? quantity, double? servings) =>
    [
        Mapper().MapFoodsToConnectorEntries(new GlookoBatchData
        {
            Foods = [new GlookoFood { Timestamp = "2026-04-28T10:00:00Z", Carbs = 30, Name = "Toast", ServingQuantity = quantity, NumberOfServings = servings }],
        }).Single().Entry,
        Mapper().MapV3HistoryMealsToConnectorEntries(
            Meal(new GlookoV3HistoryFood { Carbs = 30, Name = "Toast", ServingQuantity = quantity, NumberOfServings = servings })).Single().Entry,
    ];

    private static GlookoV3HistoriesResponse Meal(GlookoV3HistoryFood food) => new()
    {
        Histories =
        [
            new GlookoV3HistoryEntry
            {
                Type = "meals",
                Item = new GlookoV3HistoryMeal { Guid = "meal-1", Timestamp = "2026-04-28T10:00:00Z", Carbs = 30, Foods = [food] },
            },
        ],
    };
}
