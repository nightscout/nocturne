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
    public void A_bolus_is_followed_to_its_stored_row_and_a_meal_whose_bolus_has_no_id_waits()
    {
        var boluses = At("b", (0, 60), (60, 45), (120, 30));
        foreach (var bolus in boluses)
            bolus.SyncIdentifier = bolus.LegacyId;
        var meals = At("m", (0, 60), (60, 45), (120, 30));
        var pairs = Pair(meals, boluses);
        boluses[1].LegacyId = null;
        List<CarbIntake> carbs = [boluses[0], boluses[1], .. meals];

        var followed = pairs.FollowStored(carbs, [new CarbIntake { SyncIdentifier = "b0", LegacyId = "first" }]);

        followed.BolusOfMeal.Should().Equal(new Dictionary<string, string> { ["m0"] = "first" });
        boluses[0].LegacyId.Should().Be("first");
        carbs.Should().Equal(boluses[0], boluses[1], meals[0]);
    }

    [Fact]
    public void Pairs_that_cannot_be_settled_leave_the_run_with_both_halves()
    {
        var (meals, boluses) = (At("m", (0, 60), (60, 45)), At("b", (0, 60), (60, 30)));
        List<CarbIntake> carbs = [.. boluses, .. meals];

        Pair(meals, boluses).TakeOut(carbs).BolusOfMeal.Should().BeEmpty();

        carbs.Should().Equal(boluses[1], meals[1]);
    }

    /// <summary>A partner nearer than the one that is seen can lie outside what was read.</summary>
    [Fact]
    public void Carbs_in_the_margin_belong_to_another_window_unless_their_partner_is_in_this_one()
    {
        static IReadOnlySet<string> Margin(List<CarbIntake> meals, List<CarbIntake> boluses) =>
            GlookoMealBoluses.Pair(meals, boluses, Noon, Noon.AddHours(1)).InTheMargin;

        Margin(At("m", (-5, 60), (5, 20)), At("b", (65, 45), (55, 45))).Should().BeEquivalentTo("m0", "b0");
        Margin(At("m", (-5, 60)), At("b", (5, 60))).Should().BeEmpty();
        Margin(At("m", (5, 60)), At("b", (-5, 60))).Should().BeEmpty();
        Margin(At("m", (-5, 60)), At("b", (-10, 60))).Should().BeEquivalentTo("m0", "b0");
    }
}
