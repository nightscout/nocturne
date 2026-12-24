using FluentAssertions;
using Nocturne.Connectors.MyFitnessPal.Mappers;
using Nocturne.Connectors.MyFitnessPal.Models;
using Xunit;

namespace Nocturne.Connectors.MyFitnessPal.Tests;

/// <summary>
///     Production returns itemised entries with no meal, and meal totals with no items, so the
///     assignment has to be recovered by reconciling the two. The first case below is a real day
///     from a live account.
/// </summary>
public class MyFitnessPalMealAttributorTests
{
    private static MfpFoodDiaryEntryNode Item(
        string id, decimal calories, decimal protein, decimal carbs = 0, string? foodId = null) => new()
        {
            Id = id,
            Date = "2025-05-23",
            ConsumedNutrientSet =
            new MfpNutrientSet { Calories = calories, Protein = protein, Carbs = carbs },
            Food = new MfpFood { Id = foodId ?? id, Description = id },
        };

    private static MfpDiaryItem Meal(
        string name, decimal calories, decimal protein, string? unit = "calories") => new()
        {
            Type = "diary_meal",
            Date = "2025-05-23",
            DiaryMeal = name,
            NutritionalContents = new MfpDiaryNutrition
            {
                Energy = new MfpDiaryEnergy { Unit = unit, Value = calories },
                Protein = protein,
            },
        };

    [Fact]
    public void Attribute_RecoversTheMealOfEveryEntry()
    {
        List<MfpFoodDiaryEntryNode> entries =
        [
            Item("muesli-bar", 140, 2),
            Item("cereal-1", 171, 4),
            Item("cereal-2", 171, 4),
            Item("chips", 500, 6),
            Item("pork-chop", 147.6m, 24),
            Item("shapes", 120, 2),
            Item("pear", 140, 1),
            Item("gravy-chips", 500, 8),
            Item("dagwood-dog", 285.17m, 9),
            Item("apple-juice", 100, 0.5m),
            Item("m-and-ms", 105.6m, 1),
        ];

        List<MfpDiaryItem> meals =
        [
            Meal("Breakfast", 482, 10),
            Meal("Lunch", 647.6m, 30),
            Meal("Dinner", 925.17m, 18),
            Meal("Snacks", 325.6m, 3.5m),
        ];

        var result = MyFitnessPalMealAttributor.Attribute(entries, meals);

        result["muesli-bar"].Should().Be("Breakfast");
        result["cereal-1"].Should().Be("Breakfast");
        result["cereal-2"].Should().Be("Breakfast");
        result["chips"].Should().Be("Lunch");
        result["pork-chop"].Should().Be("Lunch");
        result["pear"].Should().Be("Dinner");
        result["gravy-chips"].Should().Be("Dinner");
        result["dagwood-dog"].Should().Be("Dinner");
        result["shapes"].Should().Be("Snacks");
        result["apple-juice"].Should().Be("Snacks");
        result["m-and-ms"].Should().Be("Snacks");
    }

    [Theory]
    [InlineData(9, 2, "Lunch", "Breakfast")]
    [InlineData(2, 9, "Breakfast", "Lunch")]
    public void Attribute_UsesProteinToBreakACalorieTie(
        int breakfastProtein, int lunchProtein, string mealOfA, string mealOfB)
    {
        // Both items have the same calories, so calories alone cannot say which meal they went to.
        List<MfpFoodDiaryEntryNode> entries = [Item("a", 100, 2), Item("b", 100, 9)];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 100, breakfastProtein), Meal("Lunch", 100, lunchProtein)];

        var result = MyFitnessPalMealAttributor.Attribute(entries, meals);

        result["a"].Should().Be(mealOfA);
        result["b"].Should().Be(mealOfB);
    }

    [Fact]
    public void Attribute_ReturnsNothing_WhenTheDayIsAmbiguous()
    {
        // Distinguishable entries that fit two different ways round: {a,b} and {c} matches the
        // totals just as well as {c} and {a,b}, so which meal each belongs to is unknowable.
        List<MfpFoodDiaryEntryNode> entries =
            [Item("a", 100, 1), Item("b", 200, 2), Item("c", 300, 3)];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 300, 3), Meal("Lunch", 300, 3)];

        MyFitnessPalMealAttributor.Attribute(entries, meals).Should().BeEmpty();
    }

    [Fact]
    public void Attribute_ReturnsNothing_WhenTheTwoSourcesDisagree()
    {
        // The meal totals do not account for the logged entries, so there is nothing to solve.
        List<MfpFoodDiaryEntryNode> entries = [Item("a", 100, 5), Item("b", 250, 10)];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 100, 5)];

        MyFitnessPalMealAttributor.Attribute(entries, meals).Should().BeEmpty();
    }

    [Fact]
    public void Attribute_ToleratesIndependentRoundingBetweenTheEndpoints()
    {
        List<MfpFoodDiaryEntryNode> entries = [Item("a", 100.4m, 5.2m)];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 100, 5)];

        MyFitnessPalMealAttributor.Attribute(entries, meals)["a"].Should().Be("Breakfast");
    }

    /// <summary>Each meal's total may be off by the rounding, so a day of many meals may be off by more.</summary>
    [Theory]
    [InlineData(1, 70)]
    [InlineData(4, 30)]
    public void Attribute_ToleratesTheRoundingOfEachMeal(int meals, int hundredthsOff)
    {
        var entries = Enumerable.Range(1, meals).Select(i => Item($"e{i}", i * 100 + hundredthsOff / 100m, 5)).ToList();
        var totals = Enumerable.Range(1, meals).Select(i => Meal($"Meal {i}", i * 100, 5)).ToList();

        MyFitnessPalMealAttributor.Attribute(entries, totals).Should().Equal(
            Enumerable.Range(1, meals).ToDictionary(i => $"e{i}", i => $"Meal {i}"));
    }

    [Fact]
    public void Attribute_NamesEntriesWithNoEnergyOrNoProtein()
    {
        List<MfpFoodDiaryEntryNode> entries = [Item("oil", 90, 0), Item("protein", 0, 20), Item("bread", 180, 8)];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 180, 28), Meal("Lunch", 90, 0)];

        MyFitnessPalMealAttributor.Attribute(entries, meals).Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["oil"] = "Lunch",
            ["protein"] = "Breakfast",
            ["bread"] = "Breakfast",
        });
    }

    [Fact]
    public void Attribute_CountsANutrientWithNoValueAsZero()
    {
        var quickAdd = Item("quick-add", 300, 0, carbs: 40);
        quickAdd.ConsumedNutrientSet!.Protein = null;
        var shake = Item("shake", 0, 5);
        shake.ConsumedNutrientSet!.Calories = null;

        MyFitnessPalMealAttributor.Attribute([quickAdd, shake], [Meal("Dinner", 300, 0), Meal("Snacks", 0, 5)])
            .Should().Equal(new Dictionary<string, string> { ["quick-add"] = "Dinner", ["shake"] = "Snacks" });
    }

    [Theory]
    [InlineData(5, 30)]
    [InlineData(30, 10)]
    public void Attribute_ReturnsNothing_WhenOnlyTheEnergyAddsUp(int breakfastProtein, int lunchProtein)
    {
        List<MfpFoodDiaryEntryNode> entries = [Item("a", 100, 5), Item("b", 250, 10)];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 100, breakfastProtein), Meal("Lunch", 250, lunchProtein)];

        MyFitnessPalMealAttributor.Attribute(entries, meals).Should().BeEmpty();
    }

    /// <summary>Which of the two was eaten when cannot be known, though their nutrients are the same.</summary>
    [Theory]
    [InlineData("bar-nut", "bar-berry", "2025-05-23T08:00:00Z", "2025-05-23T08:00:00Z")]
    [InlineData("bar-nut", "bar-nut", "2025-05-23T08:00:00Z", "2025-05-23T18:00:00Z")]
    public void Attribute_ReturnsNothing_WhenOnlyTheFoodOrTheLoggedTimeDiffers(
        string firstFood, string secondFood, string firstLogged, string secondLogged)
    {
        var first = Item("a", 200, 10, carbs: 25, foodId: firstFood);
        var second = Item("b", 200, 10, carbs: 25, foodId: secondFood);
        first.LoggedAt = firstLogged;
        second.LoggedAt = secondLogged;

        MyFitnessPalMealAttributor.Attribute([first, second], [Meal("Breakfast", 200, 10), Meal("Dinner", 200, 10)])
            .Should().BeEmpty();
    }

    /// <summary>
    /// Each entry is twice the one after it, so one split alone fits. Without skipping a meal that has no room
    /// left, the search would need more steps than its limit.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Attribute_NamesADayOfManyEntries_ThatOnlyTheEnergyOrOnlyTheProteinTellsApart(bool byEnergy)
    {
        string[] names = ["Breakfast", "Lunch", "Dinner", "Snacks"];
        var entries = Enumerable.Range(0, 20)
            .Select(i => byEnergy ? Item($"e{i}", 4194304 >> i, 0) : Item($"e{i}", 100, 4194304 >> i))
            .ToList();
        var meals = names.Select((name, m) =>
        {
            var eaten = entries.Where((_, i) => i % names.Length == m).Select(e => e.ConsumedNutrientSet!).ToList();
            return Meal(name, eaten.Sum(n => n.Calories!.Value), eaten.Sum(n => n.Protein!.Value));
        }).ToList();

        MyFitnessPalMealAttributor.Attribute(entries, meals).Should().Equal(
            Enumerable.Range(0, entries.Count).ToDictionary(i => $"e{i}", i => names[i % names.Length]));
    }

    /// <summary>The energy fits in more ways than can be tried, and the protein fits in none.</summary>
    [Fact(Timeout = 30_000)]
    public async Task Attribute_GivesUp_OnADayWithTooManyWaysToTry()
    {
        var entries = Enumerable.Range(0, 24).Select(i => Item($"e{i}", 10, 1)).ToList();
        var meals = Enumerable.Range(0, 6).Select(i => Meal($"Meal {i}", 40, 6)).ToList();

        (await Task.Run(() => MyFitnessPalMealAttributor.Attribute(entries, meals))).Should().BeEmpty();
    }

    /// <summary>
    /// x, y and z fit either meal, so the day has more than one answer. The doubling entries between
    /// them make the search reach its limit after the first answer and before the second, which holds
    /// while the limit is under 2,097,178 steps.
    /// </summary>
    [Fact]
    public void Attribute_ReturnsNothing_WhenTheSearchStopsBeforeItProvedItsAnswerTheOnlyOne()
    {
        var doubling = Enumerable.Range(0, 21).Select(i => 8m * (1 << i)).ToList();
        List<MfpFoodDiaryEntryNode> entries =
        [
            Item("x", 4, 0), Item("y", 4, 0),
            .. doubling.Select((calories, i) => Item($"d{i}", calories, 0)),
            Item("z", 4, 0),
        ];
        List<MfpDiaryItem> meals =
            [Meal("Breakfast", 8 + doubling.SkipLast(1).Sum(), 0), Meal("Dinner", 4 + doubling[^1], 0)];

        MyFitnessPalMealAttributor.Attribute(entries, meals).Should().BeEmpty();
    }

    [Fact]
    public void Attribute_ReturnsNothing_WhenTheDayHasNoMeals()
    {
        MyFitnessPalMealAttributor.Attribute([Item("a", 100, 5)], []).Should().BeEmpty();
    }

    [Fact]
    public void Attribute_ReturnsNothing_ForADayTooLargeToSolve()
    {
        var entries = Enumerable.Range(0, 30).Select(i => Item($"item-{i}", 10, 1)).ToList();
        List<MfpDiaryItem> meals = [Meal("Breakfast", 300, 30)];

        MyFitnessPalMealAttributor.Attribute(entries, meals).Should().BeEmpty();
    }

    [Fact]
    public void Attribute_LeavesZeroNutrientEntriesUnnamed_WithoutLosingTheRestOfTheDay()
    {
        // Water or black coffee fits every meal equally. Treating it as solvable would make any
        // day containing one ambiguous; it carries no carbs, so it is simply left unnamed.
        List<MfpFoodDiaryEntryNode> entries =
            [Item("toast", 200, 6), Item("steak", 500, 40), Item("water", 0, 0)];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 200, 6), Meal("Dinner", 500, 40)];

        var result = MyFitnessPalMealAttributor.Attribute(entries, meals);

        result["toast"].Should().Be("Breakfast");
        result["steak"].Should().Be("Dinner");
        result.Should().NotContainKey("water");
    }

    [Fact]
    public void Attribute_ResolvesDaysContainingIdenticalEntries()
    {
        // Two servings of the same banana in different meals are two assignment vectors but one
        // outcome, since both publish identical imports, so the day is answerable.
        List<MfpFoodDiaryEntryNode> entries =
        [
            Item("banana-1", 100, 1, carbs: 27, foodId: "banana"),
            Item("toast", 200, 6, carbs: 30),
            Item("banana-2", 100, 1, carbs: 27, foodId: "banana"),
        ];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 300, 7), Meal("Snacks", 100, 1)];

        var result = MyFitnessPalMealAttributor.Attribute(entries, meals);

        result["toast"].Should().Be("Breakfast");
        new[] { result["banana-1"], result["banana-2"] }
            .Should().BeEquivalentTo(["Breakfast", "Snacks"]);
    }

    [Fact]
    public void Attribute_ReturnsNothing_WhenEntriesMatchOnEnergyButDifferInCarbs()
    {
        // An apple and a cordial can agree on calories and protein — the two dimensions the
        // search uses — while carrying very different carbs. Treating them as interchangeable
        // would put 25g of carbs at the wrong time of day on a coin flip.
        List<MfpFoodDiaryEntryNode> entries =
        [
            Item("apple", 95, 0.5m, carbs: 25),
            Item("cordial", 95, 0.5m, carbs: 0),
            Item("toast", 200, 6, carbs: 30),
        ];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 295, 6.5m), Meal("Lunch", 95, 0.5m)];

        MyFitnessPalMealAttributor.Attribute(entries, meals).Should().BeEmpty();
    }

    [Fact]
    public void Attribute_ReturnsNothing_WhenOnlyTheCarbsDiffer_OnADayThatAlsoHoldsEqualEntries()
    {
        List<MfpFoodDiaryEntryNode> entries =
        [
            Item("banana-1", 100, 1, carbs: 27, foodId: "banana"),
            Item("banana-2", 100, 1, carbs: 27, foodId: "banana"),
            Item("apple", 95, 0.5m, carbs: 25),
            Item("cordial", 95, 0.5m, carbs: 0),
        ];

        MyFitnessPalMealAttributor.Attribute(entries, [Meal("Breakfast", 195, 1.5m), Meal("Lunch", 195, 1.5m)])
            .Should().BeEmpty();
    }

    /// <summary>The ids run against the order of the meals, which is how equal entries are given out.</summary>
    [Theory]
    [InlineData(300, 10, 500, 10)]
    [InlineData(300, 5, 300, 20)]
    public void Attribute_NamesEntriesOfOneFoodByTheirOwnEnergyAndProtein(
        int breakfastCalories, int breakfastProtein, int dinnerCalories, int dinnerProtein)
    {
        var breakfast = Item("b", breakfastCalories, breakfastProtein, carbs: 25, foodId: "stew");
        var dinner = Item("a", dinnerCalories, dinnerProtein, carbs: 25, foodId: "stew");

        MyFitnessPalMealAttributor.Attribute(
                [breakfast, dinner],
                [Meal("Breakfast", breakfastCalories, breakfastProtein), Meal("Dinner", dinnerCalories, dinnerProtein)])
            .Should().Equal(new Dictionary<string, string> { ["b"] = "Breakfast", ["a"] = "Dinner" });
    }

    /// <summary>Either could be the one eaten at breakfast, and the import carries the difference.</summary>
    [Theory]
    [InlineData("carbs")]
    [InlineData("fat")]
    [InlineData("quantity")]
    [InlineData("serving amount")]
    [InlineData("serving unit")]
    public void Attribute_ReturnsNothing_WhenEntriesOfOneFoodDifferInOneValue(string differing)
    {
        static MfpFoodDiaryEntryNode Milk(string id)
        {
            var entry = Item(id, 200, 10, carbs: 25, foodId: "milk");
            entry.Quantity = 1;
            entry.ConsumedNutrientSet!.Fat = 5;
            entry.ServingSize = new MfpServingSize { Amount = 1, Unit = "cup", NutritionMultiplier = 1 };
            return entry;
        }

        var other = Milk("b");
        switch (differing)
        {
            case "carbs": other.ConsumedNutrientSet!.Carbs = 45; break;
            case "fat": other.ConsumedNutrientSet!.Fat = 8; break;
            case "quantity": other.Quantity = 2; break;
            case "serving amount": other.ServingSize!.Amount = 2; break;
            case "serving unit": other.ServingSize!.Unit = "glass"; break;
        }

        List<MfpDiaryItem> meals = [Meal("Breakfast", 200, 10), Meal("Dinner", 200, 10)];

        MyFitnessPalMealAttributor.Attribute([Milk("a"), Milk("b")], meals).Should().HaveCount(2);
        MyFitnessPalMealAttributor.Attribute([Milk("a"), other], meals).Should().BeEmpty();
    }

    [Theory]
    [InlineData("08:00:00", "18:00:00", false)]
    [InlineData("08:00:00", "08:00:00", true)]
    public void Attribute_NamesEqualEntriesInTwoMeals_OnlyWhenTheyWereEatenAtTheSameTime(
        string firstEaten, string secondEaten, bool named)
    {
        var first = Item("bar-2", 200, 5, carbs: 25, foodId: "bar");
        first.ConsumedAt = firstEaten;
        var second = Item("bar-1", 200, 5, carbs: 25, foodId: "bar");
        second.ConsumedAt = secondEaten;

        var result = MyFitnessPalMealAttributor.Attribute([first, second], [Meal("Breakfast", 200, 5), Meal("Dinner", 200, 5)]);

        result.Should().HaveCount(named ? 2 : 0);
    }

    [Fact]
    public void Attribute_ReturnsNothing_WhenEqualEntriesDifferInTheServingMultiplier()
    {
        var first = Item("bar-1", 200, 5, foodId: "bar");
        first.ServingSize = new MfpServingSize { Amount = 1, Unit = "bar", NutritionMultiplier = 1 };
        var second = Item("bar-2", 200, 5, foodId: "bar");
        second.ServingSize = new MfpServingSize { Amount = 1, Unit = "bar", NutritionMultiplier = 2 };

        MyFitnessPalMealAttributor.Attribute([first, second], [Meal("Breakfast", 200, 5), Meal("Dinner", 200, 5)])
            .Should().BeEmpty();
    }

    [Fact]
    public void Attribute_IsStableAcrossRunsForInterchangeableEntries()
    {
        // The same diary must always produce the same answer, or an entry's meal time would
        // flip between syncs.
        List<MfpFoodDiaryEntryNode> entries =
        [
            Item("banana-b", 100, 1, carbs: 27, foodId: "banana"),
            Item("toast", 200, 6, carbs: 30),
            Item("banana-a", 100, 1, carbs: 27, foodId: "banana"),
        ];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 300, 7), Meal("Snacks", 100, 1)];

        var first = MyFitnessPalMealAttributor.Attribute(entries, meals);
        var reordered = MyFitnessPalMealAttributor.Attribute(
            [entries[2], entries[0], entries[1]], meals);
        var otherFoodFirst = MyFitnessPalMealAttributor.Attribute(
            [entries[1], entries[2], entries[0]], meals);

        first.Should().HaveCount(3);
        reordered.Should().BeEquivalentTo(first);
        otherFoodFirst.Should().BeEquivalentTo(first);
    }

    [Fact]
    public void Attribute_ToleratesAMealRowWithNoTotals()
    {
        // An empty meal slot is inert rather than fatal: no solvable entry can be assigned to it.
        List<MfpFoodDiaryEntryNode> entries = [Item("toast", 200, 6, carbs: 30)];
        List<MfpDiaryItem> meals =
        [
            Meal("Breakfast", 200, 6),
            new() { Type = "diary_meal", DiaryMeal = "Snacks", NutritionalContents = null },
        ];

        MyFitnessPalMealAttributor.Attribute(entries, meals)["toast"].Should().Be("Breakfast");
    }

    [Fact]
    public void Attribute_ReadsAMealTotalWithNoUnitAsCalories()
    {
        MyFitnessPalMealAttributor.Attribute([Item("toast", 200, 6, carbs: 30)], [Meal("Breakfast", 200, 6, unit: null)])
            ["toast"].Should().Be("Breakfast");
    }

    [Theory]
    [InlineData("kilojoules")]
    [InlineData("Kilojoules")]
    [InlineData("kJ")]
    public void Attribute_ConvertsKilojouleUnitVariants(string unit)
    {
        List<MfpFoodDiaryEntryNode> entries = [Item("toast", 200, 6, carbs: 30)];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 836.8m, 6, unit: unit)];

        MyFitnessPalMealAttributor.Attribute(entries, meals)["toast"].Should().Be("Breakfast");
    }

    [Fact]
    public void Attribute_ReturnsNothing_WhenInterchangeableExceptForServingSize()
    {
        // Same food and nutrients but different serving descriptions: swapping them would swap
        // what each meal reports having been eaten.
        var cup = Item("cup", 100, 1, carbs: 27, foodId: "milk");
        cup.ServingSize = new MfpServingSize { Amount = 1, Unit = "cup" };
        var millilitres = Item("ml", 100, 1, carbs: 27, foodId: "milk");
        millilitres.ServingSize = new MfpServingSize { Amount = 250, Unit = "ml" };

        List<MfpFoodDiaryEntryNode> entries = [cup, millilitres, Item("toast", 200, 6, carbs: 30)];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 300, 7), Meal("Snacks", 100, 1)];

        MyFitnessPalMealAttributor.Attribute(entries, meals).Should().BeEmpty();
    }

    [Fact]
    public void Attribute_TreatsNumericallyEqualNutrientsAsInterchangeable()
    {
        // decimal keeps its scale, so 100 and 100.0 are equal but do not render alike.
        List<MfpFoodDiaryEntryNode> entries =
        [
            Item("banana-1", 100m, 1m, carbs: 27m, foodId: "banana"),
            Item("banana-2", 100.0m, 1.0m, carbs: 27.0m, foodId: "banana"),
            Item("toast", 200, 6, carbs: 30),
        ];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 300, 7), Meal("Snacks", 100, 1)];

        var result = MyFitnessPalMealAttributor.Attribute(entries, meals);

        result["toast"].Should().Be("Breakfast");
        new[] { result["banana-1"], result["banana-2"] }
            .Should().BeEquivalentTo(["Breakfast", "Snacks"]);
    }

    [Fact]
    public void Attribute_CountsOnlySolvableEntriesTowardsTheSizeLimit()
    {
        // A long day of mostly water is still cheap to solve.
        var entries = Enumerable.Range(0, 20).Select(i => Item($"water-{i}", 0, 0)).ToList();
        entries.Add(Item("toast", 200, 6, carbs: 30));
        List<MfpDiaryItem> meals = [Meal("Breakfast", 200, 6)];

        MyFitnessPalMealAttributor.Attribute(entries, meals)["toast"].Should().Be("Breakfast");
    }

    [Fact]
    public void Attribute_ConvertsKilojouleMealTotals()
    {
        // The legacy diary reports energy in the account's unit; the graph always reports calories.
        List<MfpFoodDiaryEntryNode> entries = [Item("toast", 200, 6)];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 836.8m, 6, unit: "kilojoules")];

        MyFitnessPalMealAttributor.Attribute(entries, meals)["toast"].Should().Be("Breakfast");
    }

    [Fact]
    public void Attribute_ReturnsNothing_WhenAMealRowHasNoName()
    {
        // Its entries still count towards the day, so they cannot be told apart from the rest.
        List<MfpFoodDiaryEntryNode> entries = [Item("a", 100, 5), Item("b", 200, 8)];
        List<MfpDiaryItem> meals =
        [
            Meal("Breakfast", 100, 5),
            new()
            {
                Type = "diary_meal",
                DiaryMeal = null,
                NutritionalContents = new MfpDiaryNutrition
                {
                    Energy = new MfpDiaryEnergy { Unit = "calories", Value = 200 }, Protein = 8,
                },
            },
        ];

        MyFitnessPalMealAttributor.Attribute(entries, meals).Should().BeEmpty();
    }

    [Fact]
    public void Attribute_ReturnsNothing_ForNegativeNutrients()
    {
        // The search prunes on partial sums, which is only sound while contributions cannot shrink.
        List<MfpFoodDiaryEntryNode> entries = [Item("a", -50, 5), Item("b", 150, 5)];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 100, 10)];

        MyFitnessPalMealAttributor.Attribute(entries, meals).Should().BeEmpty();
    }

    [Fact]
    public void Attribute_ReturnsNothing_ForAPartialDay()
    {
        // An incremental feed would deliver a day a meal at a time; the totals cover the whole day,
        // so a partial set must not be attributed against them.
        List<MfpFoodDiaryEntryNode> entries = [Item("lunch-item", 400, 20)];
        List<MfpDiaryItem> meals = [Meal("Breakfast", 300, 10), Meal("Lunch", 400, 20)];

        MyFitnessPalMealAttributor.Attribute(entries, meals).Should().BeEmpty();
    }
}
