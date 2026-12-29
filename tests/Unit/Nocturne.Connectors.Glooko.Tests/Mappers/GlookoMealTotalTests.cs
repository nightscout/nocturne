using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>
/// The carbs of a food are read as those of all its servings, unless the total of its meal fits only when each
/// serving holds them.
/// </summary>
public class GlookoMealTotalTests
{
    private readonly Mock<ILogger> _logger = new();

    private List<GlookoFoodEntryImport> Map(double? total, params GlookoV3HistoryFood[] foods) =>
        new GlookoV4TreatmentMapper(
                "glooko-connector",
                OneZoneGlookoTime.Unzoned(new GlookoConnectorConfiguration()),
                _logger.Object)
            .MapV3HistoryMealsToConnectorEntries(new GlookoV3HistoriesResponse
            {
                Histories =
                [
                    new GlookoV3HistoryEntry
                    {
                        Type = "meals",
                        Item = new GlookoV3HistoryMeal
                        {
                            Guid = "meal", Timestamp = "2026-07-20T12:00:00.000Z", Carbs = total, Foods = foods,
                        },
                    },
                ],
            });

    private static GlookoV3HistoryFood Food(string name, double? carbs, double? servings) => new()
    {
        Guid = name,
        Name = name,
        Carbs = carbs,
        Fat = 8,
        ServingQuantity = 150,
        ServingUnit = "g",
        NumberOfServings = servings,
    };

    private void VerifyWarned(Times times) => _logger.Verify(l => l.Log(
        LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception>(),
        It.IsAny<Func<It.IsAnyType, Exception?, string>>()), times);

    [Theory]
    [InlineData(50.0, 20, 4)] // 40 g for both servings, and 10 g of bread
    [InlineData(50.4, 20, 4)]
    [InlineData(null, 20, 4)]
    [InlineData(70.0, 20, 4)] // fits neither
    [InlineData(89.0, 20, 4)]
    [InlineData(90.0, 40, 8)] // 40 g for each serving, and 10 g of bread
    [InlineData(90.4, 40, 8)]
    public void The_total_of_the_meal_tells_what_one_portion_holds(double? total, double carbs, double fat)
    {
        var entries = Map(total, Food("Rice", 40, 2), Food("Bread", 10, 1));

        var rice = entries[0].Entry;
        (rice.Carbs, rice.Servings).Should().Be((40m, 2m));
        (rice.Food!.Carbs, rice.Food.Fat).Should().Be((carbs.ToDecimal(), fat.ToDecimal()));
        entries[1].Entry.Food!.Carbs.Should().Be(10);
        VerifyWarned(carbs == 40 ? Times.Once() : Times.Never());
    }

    [Fact]
    public void A_total_that_fits_both_ways_leaves_the_carbs_for_all_the_servings()
    {
        Map(40.3, Food("Rice", 40, 1.01)).Single().Entry.Food!.Carbs.Should().Be(39.604m);

        VerifyWarned(Times.Never());
    }

    [Theory]
    [InlineData(1e300)]
    [InlineData(double.PositiveInfinity)]
    public void A_food_of_an_amount_nobody_eats_leaves_the_carbs_of_its_meal_unknown(double carbs)
    {
        var mapper = new GlookoV4TreatmentMapper(
            "glooko-connector", OneZoneGlookoTime.Unzoned(new GlookoConnectorConfiguration()), _logger.Object);
        GlookoV3HistoriesResponse Meal(params GlookoV3HistoryFood[] foods) => new()
        {
            Histories =
            [
                new GlookoV3HistoryEntry
                {
                    Type = "meals",
                    Item = new GlookoV3HistoryMeal { Guid = "meal", Timestamp = "2026-07-20T12:00:00.000Z", Foods = foods },
                },
            ],
        };

        mapper.MealRecords(Meal(Food("Rice", 40, 1), Food("Bread", carbs, 1)), new GlookoV3GraphResponse(), storesFoods: false)
            .Should().ContainSingle();
        mapper.MapV3HistoryMealsToCarbIntakes(Meal(Food("Rice", 40, 1), Food("Bread", carbs, 1))).Should().BeEmpty();
        mapper.MapV3HistoryMealsToCarbIntakes(Meal(Food("Rice", 40, 1), Food("Bread", 10, 1))).Single().Carbs.Should().Be(50);
    }

    [Fact]
    public void A_deleted_food_is_not_part_of_the_total()
    {
        var deleted = Food("Deleted", 40, 1);
        deleted.SoftDeleted = true;

        Map(80, Food("Rice", 40, 2), deleted).Single().Entry.Food!.Carbs.Should().Be(40);
    }
}
