using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

[Trait("Category", "Unit")]
public class PreBolusSplitTests
{
    private static Treatment Meal(double? insulin, double? preBolus) => new()
    {
        EventType = "Meal Bolus",
        Mills = 1_790_000_000_000,
        Carbs = 30,
        Insulin = insulin,
        PreBolus = preBolus,
    };

    [Fact]
    public void A_split_meal_as_its_bolus_is_stored_holds_no_carbs_and_the_meal_keeps_them()
    {
        var meal = Meal(insulin: 2, preBolus: 15);

        var bolus = PreBolusSplit.AsBolusStored(meal);

        bolus.Carbs.Should().BeNull();
        bolus.Insulin.Should().Be(2);
        meal.Carbs.Should().Be(30);
    }

    [Theory]
    [InlineData(2d, 2)]
    [InlineData(null, 1)]
    public void A_meal_splits_off_its_carbs_only_when_it_has_insulin(double? insulin, int records) =>
        PreBolusSplit.Split(Meal(insulin, preBolus: 15), meal => meal.Id = "m1").Should().HaveCount(records);

    [Theory]
    [InlineData(null, 15d)]
    [InlineData(0d, 15d)]
    [InlineData(2d, null)]
    public void A_meal_whose_bolus_keeps_its_carbs_is_compared_as_sent(double? insulin, double? preBolus)
    {
        var meal = Meal(insulin, preBolus);

        PreBolusSplit.AsBolusStored(meal).Should().BeSameAs(meal);
    }
}
