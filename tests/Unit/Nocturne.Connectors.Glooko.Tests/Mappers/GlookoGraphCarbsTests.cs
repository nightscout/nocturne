using FluentAssertions;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>Which carbs a point of the Glooko graph belongs to, as minutes from noon and grams.</summary>
public class GlookoGraphCarbsTests
{
    private static List<CarbIntake> At(params (double Minute, double Grams)[] carbs) =>
        [.. carbs.Select(c => new CarbIntake { Timestamp = new DateTime(2026, 7, 20, 12, 0, 0, DateTimeKind.Utc).AddMinutes(c.Minute), Carbs = c.Grams })];

    private static (double[] Meals, double[] Boluses, double[] Alone) Sort(
        List<CarbIntake> points, List<CarbIntake> meals, List<CarbIntake> boluses)
    {
        var sorted = GlookoGraphCarbs.Sort(points, meals, boluses);
        return ([.. sorted.OfMeals.Select(p => p.Carbs)], [.. sorted.OfBoluses.Select(p => p.Carbs)], [.. sorted.Alone.Select(p => p.Carbs)]);
    }

    [Theory]
    [InlineData(15, 60, true)]
    [InlineData(-15, 60, true)]
    [InlineData(15.1, 60, false)]
    [InlineData(-15.1, 60, false)]
    [InlineData(0, 61, true)]
    [InlineData(0, 61.1, false)]
    [InlineData(0, 20, true)]
    public void A_point_near_a_meal_is_the_meal_when_its_grams_fit(double minute, double grams, bool ofMeal)
    {
        var (meals, _, alone) = Sort(At((minute, grams)), At((0, 60)), []);

        (meals.Length, alone.Length).Should().Be(ofMeal ? (1, 0) : (0, 1));
    }

    [Fact]
    public void A_snack_on_top_of_the_grams_of_a_meal_is_alone_whether_it_comes_before_or_after()
    {
        Sort(At((0, 60), (10, 15)), At((0, 60)), []).Alone.Should().Equal(15);
        Sort(At((-10, 15), (0, 60)), At((0, 60)), []).Alone.Should().Equal(15);
    }

    [Fact]
    public void Points_that_split_a_meal_are_all_the_meal() =>
        Sort(At((0, 40), (5, 20)), At((0, 60)), []).Meals.Should().BeEquivalentTo([40, 20]);

    [Fact]
    public void A_point_can_be_the_carbs_of_a_bolus_or_of_a_meal_and_a_bolus_together()
    {
        Sort(At((3, 45)), [], At((0, 45))).Boluses.Should().Equal(45);
        Sort(At((0, 60)), At((0, 40)), At((2, 20))).Boluses.Should().Equal(60);
        Sort(At((0, 60), (1, 45)), At((0, 60)), At((1, 45))).Should().BeEquivalentTo((new[] { 60.0 }, new[] { 45.0 }, Array.Empty<double>()));
    }

    [Fact]
    public void With_no_known_carbs_every_point_is_alone() =>
        Sort(At((0, 60), (10, 15)), [], []).Alone.Should().Equal(60, 15);
}
