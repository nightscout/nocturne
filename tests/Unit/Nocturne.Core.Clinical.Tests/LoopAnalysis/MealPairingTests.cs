using FluentAssertions;
using Nocturne.Core.Clinical.LoopAnalysis;

namespace Nocturne.Core.Clinical.Tests.LoopAnalysis;

public class MealPairingTests
{
    private const long Minute = 60_000;
    private static readonly long Meal = new DateTimeOffset(2024, 6, 10, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static InsulinDose Manual(long at, Guid? correlationId = null) => new(at, 4, false, correlationId);

    [Theory]
    [InlineData(-60, true)]
    [InlineData(-45, true)]
    [InlineData(30, true)]
    [InlineData(-61, false)]
    [InlineData(31, false)]
    [InlineData(40, false)]
    public void ADose_PairsFromAnHourBeforeTheMealToHalfAnHourAfter(long minutes, bool pairs)
    {
        var pairing = new MealPairing([new CarbEvent(Meal, 40)]);

        pairing.MealOf(Manual(Meal + minutes * Minute)).HasValue.Should().Be(pairs);
    }

    [Fact]
    public void ADoseBetweenTwoMeals_PairsWithTheNearerOnly()
    {
        var pairing = new MealPairing([new CarbEvent(Meal, 30), new CarbEvent(Meal + 60 * Minute, 50)]);

        pairing.MealOf(Manual(Meal + 35 * Minute)).Should().Be(1);
        pairing.MealOf(Manual(Meal + 30 * Minute)).Should().Be(0, "a tie goes to the earlier meal");
    }

    [Fact]
    public void ACorrelationId_PairsWhateverTheDistance()
    {
        var link = Guid.NewGuid();
        var pairing = new MealPairing([new CarbEvent(Meal, 30), new CarbEvent(Meal + 3 * 60 * Minute, 50, link)]);

        pairing.MealOf(Manual(Meal, link)).Should().Be(1);
        pairing.MealOf(Manual(Meal, Guid.NewGuid())).Should().Be(0, "an unmatched link falls back to the window");
    }

    [Fact]
    public void ADose_PairsWithTheNearestMealOfItsWindow_WhateverTheSpacing()
    {
        var random = new Random(1);
        var meals = Enumerable.Range(0, 300).Select(_ => Meal + random.Next(0, 3 * 24 * 60) * Minute).Distinct().Order().ToList();
        var pairing = new MealPairing(meals.Select(m => new CarbEvent(m, 10)));

        foreach (var at in Enumerable.Range(-120, 4 * 24 * 60).Select(m => Meal + m * Minute))
        {
            var expected = meals.Select((m, i) => (Distance: Math.Abs(m - at), Index: i, Offset: m - at))
                .Where(c => c.Offset >= -EventAnchors.BolusAfterMealMs && c.Offset <= EventAnchors.BolusBeforeMealMs)
                .OrderBy(c => c.Distance).ThenBy(c => c.Index)
                .Select(c => (int?)c.Index).FirstOrDefault();
            pairing.MealOf(Manual(at)).Should().Be(expected);
        }
    }

    [Fact]
    public void ManyDosesInOneWindowOfManyMeals_ArePairedQuickly()
    {
        const int count = 100_000;
        var pairing = new MealPairing(Enumerable.Range(0, count).Select(i => new CarbEvent(Meal + i, 10)));

        var paired = 0;
        var pair = () => { paired = Enumerable.Range(0, count).Count(i => pairing.MealOf(Manual(Meal + i)) == i); };

        pair.ExecutionTime().Should().BeLessThan(TimeSpan.FromSeconds(10));
        paired.Should().Be(count);
    }

    [Fact]
    public void EntriesAtOneInstant_AreOneMeal()
    {
        var link = Guid.NewGuid();
        var pairing = new MealPairing([new CarbEvent(Meal, 30), new CarbEvent(Meal, 20, link)]);

        pairing.Meals.Should().ContainSingle().Which.Grams.Should().Be(50);
        pairing.MealOf(Manual(Meal - 5 * 60 * Minute, link)).Should().Be(0);
    }

    [Fact]
    public void CorrectionBoluses_AreTheManualDosesPairedWithNoMeal()
    {
        var link = Guid.NewGuid();
        CarbEvent[] carbs = [new(Meal, 40), new(Meal + 5 * 60 * Minute, 30, link)];
        InsulinDose[] doses =
        [
            Manual(Meal - 45 * Minute),
            Manual(Meal + 40 * Minute),
            Manual(Meal + 2 * 60 * Minute, link),
            new(Meal + 3 * 60 * Minute, 0.5, true),
        ];

        EventAnchors.CorrectionBoluses(doses, carbs).Select(a => a.Mills).Should().Equal(Meal + 40 * Minute);
    }
}
