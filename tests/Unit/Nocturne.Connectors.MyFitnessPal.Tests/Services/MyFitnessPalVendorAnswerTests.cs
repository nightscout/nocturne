using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.MyFitnessPal.Tests.Services;

/// <summary>What is stored for the answers MyFitnessPal's two hosts give, as they give them.</summary>
public class MyFitnessPalVendorAnswerTests
{
    private const string LoggedFood =
        """
        {
          "node": {
            "__typename": "ActiveFoodDiaryEntry", "id": "entry-1", "date": "2026-07-18",
            "consumedAt": null, "loggedAt": "2026-07-18T19:20:21Z", "quantity": 2.5,
            "servingSize": { "amount": 100, "nutritionMultiplier": 1, "isFraction": false, "unit": "g" },
            "consumedNutrientSet": { "calories": 300, "protein": 10, "totalCarbohydrates": 31.25, "fat": 15, "fiber": 5 },
            "food": {
              "__typename": "IndividualFood", "id": "food-1", "description": "Granola", "brand": "Example",
              "nutrientSet": { "calories": 120, "protein": 4, "totalCarbohydrates": 12.5, "fat": 6, "fiber": 2 }
            }
          },
          "syncEdgeInfo": { "operation": "UPSERT", "lastModifiedAt": "2026-07-18T19:20:21Z" }
        }
        """;

    [Fact]
    public async Task An_entry_keeps_its_total_carbs_and_its_food_the_values_of_one_serving()
    {
        var import = await SyncOneAsync(LoggedFood);

        import.Carbs.Should().Be(31.25m, "fiber is part of the total");
        import.Servings.Should().Be(2.5m);
        import.LoggedAt.Should().Be(new DateTimeOffset(2026, 7, 18, 19, 20, 21, TimeSpan.Zero));
        import.ExternalFoodId.Should().Be("food-1");
        var food = import.Food!;
        (food.ExternalId, food.Name, food.BrandName).Should().Be(("food-1", "Granola", "Example"));
        (food.Carbs, food.Protein, food.Fat, food.Portion, food.Unit).Should().Be((12.5m, 4m, 6m, 100m, "g"));
    }

    /// <summary>The day lists more than its meals, and only the meals have a name and a share of the food.</summary>
    [Fact]
    public async Task A_meal_is_named_on_a_day_that_also_lists_exercise()
    {
        var import = await SyncOneAsync(LoggedFood);

        import.MealName.Should().Be("Dinner");
        import.ConsumedAt.Should().Be(new DateTimeOffset(2026, 7, 18, 18, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task A_meal_is_named_for_an_account_that_counts_in_kilojoules()
    {
        var import = await SyncOneAsync(LoggedFood, """{"unit":"kilojoules","value":1255.2}""");

        import.MealName.Should().Be("Dinner");
    }

    [Fact]
    public async Task A_food_logged_in_another_serving_is_stored_with_the_listed_one_its_nutrients_are_for()
    {
        var import = await SyncOneAsync(LoggedFood
            .Replace("\"quantity\": 2.5", "\"quantity\": 0.125")
            .Replace(
                """{ "amount": 100, "nutritionMultiplier": 1, "isFraction": false, "unit": "g" }""",
                """{ "amount": 1, "nutritionMultiplier": 20, "isFraction": false, "unit": "box" }""")
            .Replace(
                "\"nutrientSet\"",
                """
                "servingSizes": [
                  { "amount": 1, "nutritionMultiplier": 20, "isFraction": false, "unit": "box" },
                  { "amount": 1, "nutritionMultiplier": 1, "isFraction": false, "unit": "bowl" }],
                "nutrientSet"
                """));

        (import.Food!.Portion, import.Food.Unit, import.Servings).Should().Be((1m, "bowl", 2.5m));
    }

    [Fact]
    public async Task A_food_logged_without_a_serving_size_is_one_portion()
    {
        var start = LoggedFood.IndexOf("\"servingSize\"", StringComparison.Ordinal);
        var end = LoggedFood.IndexOf("\"consumedNutrientSet\"", StringComparison.Ordinal);

        (await SyncOneAsync(LoggedFood.Remove(start, end - start))).Food!.Portion.Should().Be(1);
    }

    private static async Task<ConnectorFoodEntryImport> SyncOneAsync(
        string edge, string mealEnergy = """{"unit":"calories","value":300}""")
    {
        var source = new FakeHttpHandler()
            .On("/oauth2/token", _ => FakeHttpHandler.Json(
                """{"access_token":"token","refresh_token":"refresh","expires_in":7200,"user_id":"u1"}"""))
            .On("/graphql", _ => FakeHttpHandler.Json(
                """{"data":{"batchSync":{"foodDiaryEntries":{"edges":[EDGE],"pageInfo":{"hasPreviousPage":false}}}}}"""
                    .Replace("EDGE", edge)))
            .On("/v2/diary?entry_date=2026-07-18", _ => FakeHttpHandler.Json(
                """
                {"items":[
                  {"type":"steps_aggregate","date":"2026-07-18"},
                  {"type":"exercise_entry","date":"2026-07-18","nutritional_contents":{"energy":{"unit":"calories","value":250}}},
                  {"type":"diary_meal","date":"2026-07-18","diary_meal":"Dinner",
                   "nutritional_contents":{"energy":ENERGY,"protein":10}}]}
                """.Replace("ENERGY", mealEnergy)));
        var fixture = new MyFitnessPalClockTests.Fixture(
            new FakeTimeProvider(new DateTimeOffset(2026, 7, 20, 10, 0, 0, TimeSpan.Zero)), [], source: source);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        return fixture.Imported.Should().ContainSingle().Subject;
    }
}
