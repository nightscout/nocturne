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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, null)]
    [InlineData(null, null)]
    public void The_carbs_of_a_deleted_meal_are_deleted_and_those_of_a_valid_one_say_nothing(bool? sent, bool? carbs)
    {
        var meal = Meal(insulin: 2, preBolus: 15);
        meal.IsValid = sent;

        var records = PreBolusSplit.Split(meal, m => m.Id = "m1");

        records.Select(r => r.IsValid).Should().Equal(sent, carbs);
    }

    [Fact]
    public void A_split_meal_keeps_the_fat_and_protein_with_the_carbs()
    {
        var meal = Meal(insulin: 2, preBolus: 15);
        meal.EnteredBy = "Trio";
        meal.Fat = 12;
        meal.Protein = 8;

        var records = PreBolusSplit.Split(meal, m => m.Id = "m1");

        (records[0].Fat, records[0].Protein).Should().Be(((double?)null, (double?)null));
        (records[1].EnteredBy, records[1].Fat, records[1].Protein).Should().Be(("Trio", 12d, 8d));
    }

    [Fact]
    public void A_split_meal_as_its_bolus_is_stored_holds_no_carbs_and_the_meal_keeps_them()
    {
        var meal = Meal(insulin: 2, preBolus: 15);

        var bolus = PreBolusSplit.AsStored(meal);

        (bolus.Mills, bolus.Carbs, bolus.Insulin, bolus.PreBolus).Should().Be((meal.Mills, (double?)null, 2d, 15d));
        meal.Carbs.Should().Be(30);
    }

    [Fact]
    public void A_meal_with_no_insulin_is_stored_at_its_carbs_time_without_its_preBolus()
    {
        var meal = Meal(insulin: null, preBolus: 15);

        var stored = PreBolusSplit.AsStored(meal);

        (stored.Mills, stored.Carbs, stored.PreBolus).Should().Be((meal.Mills + 15 * 60_000, 30d, (double?)null));
        (meal.Mills, meal.PreBolus).Should().Be((1_790_000_000_000, 15d));
    }

    [Theory]
    [InlineData(2d, 2)]
    [InlineData(null, 1)]
    public void A_meal_splits_off_its_carbs_only_when_it_has_insulin(double? insulin, int records) =>
        PreBolusSplit.Split(Meal(insulin, preBolus: 15), meal => meal.Id = "m1").Should().HaveCount(records);

    [Theory]
    [InlineData(1440d)]
    [InlineData(-1440d)]
    public void Carbs_eaten_up_to_a_whole_day_from_the_bolus_are_stored_at_the_time_they_were_eaten(double preBolus)
    {
        var records = PreBolusSplit.Split(Meal(insulin: 2, preBolus), meal => meal.Id = "m1");

        records.Select(r => (r.Mills, r.Insulin, r.Carbs)).Should().Equal(
            (1_790_000_000_000, 2d, null),
            (1_790_000_000_000 + (long)preBolus * 60_000, null, 30d));
    }

    [Theory]
    [InlineData(2d, null)]
    [InlineData(2d, 0d)]
    [InlineData(2d, 1441d)]
    [InlineData(2d, -1441d)]
    public void A_meal_split_does_not_change_is_compared_as_sent(double? insulin, double? preBolus)
    {
        var meal = Meal(insulin, preBolus);

        PreBolusSplit.AsStored(meal).Should().BeSameAs(meal);
    }

    [Theory]
    [InlineData(2.0, 15.0, 2)]
    [InlineData(null, 15.0, 2)]
    [InlineData(2.0, null, 1)]
    public void A_meal_is_stored_or_matched_at_its_own_time_and_its_carbs_time(double? insulin, double? preBolus, int count)
    {
        const long at = 1_790_000_000_000;
        var meal = new Treatment { EventType = "Meal Bolus", Mills = at, Carbs = 30, Insulin = insulin, PreBolus = preBolus };

        PreBolusSplit.TimesOf(meal).Should().Equal(new[] { at, at + (15 * 60_000) }.Take(count));
    }
}
