using FluentAssertions;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>Which history meal is the carbs of which bolus, as minutes from noon and grams.</summary>
public class GlookoMealBolusesTests
{
    private static readonly DateTime Noon = new(2026, 7, 20, 12, 0, 0, DateTimeKind.Utc);

    private static List<CarbIntake> At(string kind, params (double Minute, double Grams)[] carbs) =>
        [.. carbs.Select((c, i) => new CarbIntake { LegacyId = $"{kind}{i}", Timestamp = Noon.AddMinutes(c.Minute), Carbs = c.Grams })];

    private static GlookoMealBoluses Pair(List<CarbIntake> meals, List<CarbIntake> boluses) =>
        GlookoMealBoluses.Pair(meals, boluses, Noon.AddDays(-1), Noon.AddDays(1));

    [Theory]
    [InlineData(0, 60, true)]
    [InlineData(15, 60, true)]
    [InlineData(-15, 60, true)]
    [InlineData(15.1, 60, false)]
    [InlineData(0, 55, false)]
    [InlineData(0, 60.5, false)]
    public void Equal_grams_within_a_quarter_of_an_hour_are_one_entry(double minute, double grams, bool one) =>
        Pair(At("m", (0, 60)), At("b", (minute, grams))).BolusOfMeal.Should().HaveCount(one ? 1 : 0);

    [Fact]
    public void One_bolus_is_one_meal_and_the_nearest_one()
    {
        Pair(At("m", (10, 60), (2, 60)), At("b", (0, 60))).BolusOfMeal.Should().Equal(new Dictionary<string, string> { ["m1"] = "b0" });
        Pair(At("m", (0, 60)), At("b", (10, 60), (2, 60))).BolusOfMeal.Should().Equal(new Dictionary<string, string> { ["m0"] = "b1" });
    }

    [Fact]
    public void Carbs_near_an_edge_are_undecided_until_their_partner_is_in_the_window()
    {
        GlookoMealBoluses Window(List<CarbIntake> meals, List<CarbIntake> boluses) => GlookoMealBoluses.Pair(meals, boluses, Noon, Noon.AddHours(1));

        Window(At("m", (5, 60), (30, 20)), At("b", (50, 45))).Undecided.Should().BeEquivalentTo("m0", "b0");
        Window(At("m", (5, 60)), At("b", (8, 60))).Undecided.Should().BeEmpty();
    }
}
