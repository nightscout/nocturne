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
        var food = import.Food!;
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
    public async Task A_food_logged_without_a_serving_size_is_one_portion()
    {
        var start = LoggedFood.IndexOf("\"servingSize\"", StringComparison.Ordinal);
        var end = LoggedFood.IndexOf("\"consumedNutrientSet\"", StringComparison.Ordinal);

        (await SyncOneAsync(LoggedFood.Remove(start, end - start))).Food!.Portion.Should().Be(1);
    }

    /// <summary>The carbs do not need the field, and nothing says that MyFitnessPal never leaves one empty.</summary>
    [Theory]
    [InlineData("\"quantity\": 2.5", "\"quantity\": null", 0, null, false)]
    [InlineData("\"amount\": 100", "\"amount\": null", 2.5, null, true)]
    [InlineData("\"nutritionMultiplier\": 1", "\"nutritionMultiplier\": null", 0, "2.5 x 100 g", false)]
    [InlineData("\"nutritionMultiplier\": 1", "\"nutritionMultiplier\": 0", 0, "2.5 x 100 g", false)]
    [InlineData("\"isFraction\": false", "\"isFraction\": null", 2.5, "2.5 x 100 g", true)]
    [InlineData("\"description\": \"Granola\"", "\"description\": \"Granola\", \"isVerified\": null", 2.5, "2.5 x 100 g", true)]
    public async Task A_null_field_costs_no_entry_its_carbs(
        string field, string withNull, double servings, string? description, bool hasFood)
    {
        // The food lists a serving of its own, which says nothing of how much of it was eaten.
        var food = LoggedFood.Replace(
            "\"brand\": \"Example\",",
            """ "brand": "Example", "servingSizes": [{ "amount": 50, "unit": "ml", "nutritionMultiplier":  1 }],""");
        food.Should().Contain(field);
        var broken = food.Replace(field, withNull);
        var other = food.Replace("entry-1", "entry-2");

        var imports = await SyncAsync($"{broken},{other}");

        imports.Select(i => (i.ExternalEntryId, i.Carbs)).Should().Equal(("entry-1", 31.25m), ("entry-2", 31.25m));
        (imports[0].Servings, imports[0].ServingDescription).Should().Be(((decimal)servings, description));
        (imports[0].Food!.Carbs is not null).Should().Be(hasFood);
        imports[1].Food.Should().NotBeNull();
    }

    /// <summary>A meal with no energy is an empty one, as one with no totals at all is.</summary>
    [Fact]
    public async Task A_meal_with_a_null_energy_does_not_cost_the_day_its_meal_names()
    {
        var imports = await SyncAsync(LoggedFood,
            """{"type":"diary_meal","date":"2026-07-18","diary_meal":"Lunch","nutritional_contents":{"energy":{"unit":"calories","value":null}}}""");

        imports.Should().ContainSingle().Which.MealName.Should().Be("Dinner");
    }

    private static async Task<ConnectorFoodEntryImport> SyncOneAsync(string edge) =>
        (await SyncAsync(edge)).Should().ContainSingle().Subject;

    private static async Task<List<ConnectorFoodEntryImport>> SyncAsync(
        string edges, string otherItem = """{"type":"steps_aggregate","date":"2026-07-18"}""")
    {
        var source = new FakeHttpHandler()
            .On("/oauth2/token", _ => FakeHttpHandler.Json(
                """{"access_token":"token","refresh_token":"refresh","expires_in":7200,"user_id":"u1"}"""))
            .On("/graphql", _ => FakeHttpHandler.Json(
                """{"data":{"batchSync":{"foodDiaryEntries":{"edges":[EDGE],"pageInfo":{"hasPreviousPage":false}}}}}"""
                    .Replace("EDGE", edges)))
            .On("/v2/diary?entry_date=2026-07-18", _ => FakeHttpHandler.Json(
                """
                {"items":[
                  OTHER,
                  {"type":"exercise_entry","date":"2026-07-18","nutritional_contents":{"energy":{"unit":"calories","value":250}}},
                  {"type":"diary_meal","date":"2026-07-18","diary_meal":"Dinner",
                   "nutritional_contents":{"energy":{"unit":"calories","value":300},"protein":10}}]}
                """.Replace("OTHER", otherItem)));
        var fixture = new MyFitnessPalClockTests.Fixture(
            new FakeTimeProvider(new DateTimeOffset(2026, 7, 20, 10, 0, 0, TimeSpan.Zero)), [], source: source);

        var result = await fixture.Service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Food] }, fixture.Config, CancellationToken.None);

        result.Success.Should().BeTrue(string.Join("; ", result.Errors));
        return fixture.Imported;
    }
}
