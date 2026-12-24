using FluentAssertions;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>Which carbs a point of the Glooko graph belongs to, as minutes from noon and grams.</summary>
public class GlookoGraphCarbsTests
{
    private static readonly DateTime Noon = new(2026, 7, 20, 12, 0, 0, DateTimeKind.Utc);

    private static List<CarbIntake> At(params (double Minute, double Grams)[] carbs) =>
        [.. carbs.Select(c => new CarbIntake { Timestamp = Noon.AddMinutes(c.Minute), Carbs = c.Grams })];

    private static (double[] Meals, double[] Boluses, double[] Alone) Sort(
        List<CarbIntake> points, List<CarbIntake> meals, List<CarbIntake> boluses)
    {
        var sorted = GlookoGraphCarbs.Sort(points, meals, boluses, Noon.AddDays(-1), Noon.AddDays(1));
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
    public void The_point_with_the_grams_of_a_bolus_is_its_point_before_a_nearer_one() =>
        Sort(At((1, 15), (3, 45)), [], At((0, 45))).Alone.Should().Equal(15);

    [Fact]
    public void A_point_sent_twice_is_one_point() =>
        Sort(At((0, 45), (0, 45)), [], At((0, 45))).Should().BeEquivalentTo((Array.Empty<double>(), new[] { 45.0 }, Array.Empty<double>()));

    [Fact]
    public void A_small_point_beside_a_meal_that_is_used_up_is_alone() =>
        Sort(At((0, 60), (5, 1)), At((0, 60)), []).Alone.Should().Equal(1);

    /// <summary>The bolus or meal it draws can be on the other side of the edge.</summary>
    [Theory]
    [InlineData(14, true)]
    [InlineData(15, false)]
    [InlineData(46, true)]
    [InlineData(45, false)]
    public void An_unknown_point_near_an_edge_of_the_window_is_kept_apart(double minute, bool edge)
    {
        var sorted = GlookoGraphCarbs.Sort(At((minute, 45)), [], [], Noon, Noon.AddHours(1));

        (sorted.AtTheEdge.Count, sorted.Alone.Count).Should().Be(edge ? (1, 0) : (0, 1));
    }

    [Fact]
    public void With_no_known_carbs_every_point_is_alone() =>
        Sort(At((0, 60), (10, 15)), [], []).Alone.Should().Equal(60, 15);
}
