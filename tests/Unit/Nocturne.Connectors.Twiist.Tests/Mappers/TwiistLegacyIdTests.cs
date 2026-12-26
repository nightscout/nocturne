using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Twiist.Mappers;
using Nocturne.Connectors.Twiist.Models;
using Nocturne.Connectors.Twiist.Utilities;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Twiist.Tests.Mappers;

/// <summary>
/// The stored legacy id of every Twiist record type, as exact strings.
/// Why the keys must not change: <see cref="Nocturne.Connectors.Core.Utilities.ConnectorLegacyIds"/>.
/// </summary>
public class TwiistLegacyIdTests
{
    private static readonly DateTime At = new(2026, 6, 16, 22, 42, 0, DateTimeKind.Utc);

    [Fact]
    public void Glucose()
    {
        new TwiistGlucoseMapper(NullLogger.Instance).MapGlucoseRecords([new GlucoseRecord(At, 120)])
            .Single().LegacyId.Should().Be("twiist_glucose_1781649720000");
    }

    [Fact]
    public void Bolus()
    {
        var mapper = new TwiistInsulinMapper(NullLogger.Instance);
        List<TwiistInsulinDose> doses =
        [
            new() { Identifier = "dose-1", DoseType = "Bolus", StartDate = At, Value = 1.5m },
            new() { DoseType = "Bolus", StartDate = At.AddMinutes(5), Value = 2m },
        ];

        mapper.MapBoluses(doses).Select(b => b.LegacyId).Should().Equal("twiist_bolus_dose-1", "twiist_bolus_639172468200000000");
    }

    [Fact]
    public void Boluses_with_one_start_and_no_identifier_are_told_apart_by_the_order_they_ended_in()
    {
        TwiistInsulinDose Ended(int second, decimal units, string? identifier = null) =>
            new() { DoseType = "Bolus", StartDate = At, EndDate = At.AddSeconds(second), Value = units, Identifier = identifier };

        new TwiistInsulinMapper(NullLogger.Instance)
            .MapBoluses([Ended(90, 1.5m), Ended(1, 0m), Ended(20, 3m), Ended(90, 1.5m), Ended(90, 1.5m, "dose-1"), Ended(100, 1.5m, "")])
            .Select(bolus => (bolus.LegacyId, bolus.Insulin))
            .Should().BeEquivalentTo(
            [
                ("twiist_bolus_dose-1", 1.5), ("twiist_bolus_639172465200000000", 3.0),
                ("twiist_bolus_639172465200000000_2", 1.5), ("twiist_bolus_639172465200000000_3", 1.5),
            ]);
    }

    [Fact]
    public void Meal()
    {
        new TwiistMealMapper(NullLogger.Instance)
            .MapMeals([new TwiistMeal { StartDate = At, Grams = 30m }])
            .Single().LegacyId.Should().Be("twiist_meal_1781649720000");
    }

    [Fact]
    public void Meals_with_one_start_are_told_apart_by_the_order_they_were_entered_in()
    {
        TwiistMeal Entered(int minute, decimal grams, string? food = null) =>
            new() { StartDate = At, AddedDate = At.AddMinutes(minute), Grams = grams, FoodType = food };

        new TwiistMealMapper(NullLogger.Instance)
            .MapMeals([Entered(9, 15m), Entered(1, 0m), Entered(2, 30m), Entered(9, 15m), Entered(9, 15m, "pizza")])
            .Select(meal => (meal.LegacyId, meal.Carbs))
            .Should().Equal(
                ("twiist_meal_1781649720000", 30), ("twiist_meal_1781649720000_2", 15), ("twiist_meal_1781649720000_3", 15));
    }

    /// <summary>The older version stored the first meal listed, which can be the later one.</summary>
    [Theory]
    [InlineData(15.0, null, "30:_2,15:")]
    [InlineData(30.0, null, "30:,15:_2")]
    [InlineData(15.0, 30.0, "30:_2,15:")]
    // The stored meal was changed at the source: the other one still keeps its row.
    [InlineData(40.0, 15.0, "30:,15:_2")]
    public void A_meal_that_is_stored_keeps_the_id_it_has_whatever_the_order_of_the_meals(
        double bare, double? second, string expected)
    {
        const string id = "twiist_meal_1781649720000";
        var stored = new Dictionary<string, CarbIntake> { [id] = new() { Carbs = bare } };
        if (second is { } carbs)
            stored[$"{id}_2"] = new CarbIntake { Carbs = carbs };

        var mapped = new TwiistMealMapper(NullLogger.Instance).MapMeals(
        [
            new TwiistMeal { StartDate = At, AddedDate = At.AddMinutes(9), Grams = 15m },
            new TwiistMeal { StartDate = At, AddedDate = At.AddMinutes(1), Grams = 30m },
        ], stored);

        string.Join(',', mapped.Select(meal => $"{meal.Carbs}:{meal.LegacyId![id.Length..]}")).Should().Be(expected);
    }

    [Fact]
    public void Meals_with_no_time_of_entry_are_never_taken_for_one()
    {
        var meal = new TwiistMeal { StartDate = At, Grams = 15m };

        new TwiistMealMapper(NullLogger.Instance)
            .MapMeals([meal, new TwiistMeal { StartDate = At, Grams = 15m }])
            .Select(m => m.LegacyId)
            .Should().Equal("twiist_meal_1781649720000", "twiist_meal_1781649720000_2");
    }

    [Fact]
    public void TempBasal()
    {
        var blob = TwiistTempBasalMapperTests.BuildBlob((At, At.AddMinutes(5), 0.5));

        new TwiistTempBasalMapper(NullLogger.Instance).MapTempBasals(blob, 0.4)
            .Single().LegacyId.Should().Be("twiist_tempbasal_639172465200000000");
    }

    [Fact]
    public void Suspension()
    {
        List<TwiistInsulinDose> doses =
        [
            new() { DoseType = "Suspend", StartDate = At },
            new() { DoseType = "Resume", StartDate = At.AddMinutes(20) },
        ];

        new TwiistTempBasalMapper(NullLogger.Instance).MapSuspensions(doses)
            .Single().LegacyId.Should().Be("twiist_suspend_639172465200000000");
    }
}
