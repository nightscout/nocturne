using System.Globalization;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.MyFitnessPal.Mappers;
using Nocturne.Connectors.MyFitnessPal.Models;
using Nocturne.Core.Constants;
using Xunit;

namespace Nocturne.Connectors.MyFitnessPal.Tests;

public class MyFitnessPalFoodEntryMapperTests
{
    private static readonly MyFitnessPalClock Clock = ClockOf(0);

    private static MyFitnessPalClock ClockOf(double offsetHours, string? zone = null) => new(offsetHours, new TenantZone(null, zone));

    private static MyFitnessPalFoodEntryMapper Mapper() => new(NullLogger.Instance);

    private static MfpFoodDiaryEntryNode Entry(
        string id = "entry-1",
        string? date = "2026-07-20",
        string? consumedAt = null) => new()
        {
            Id = id,
            Date = date,
            ConsumedAt = consumedAt,
            LoggedAt = "2026-07-20T09:15:00Z",
            Quantity = 2,
            ServingSize = new MfpServingSize { Amount = 1, Unit = "slice", NutritionMultiplier = 1 },
            ConsumedNutrientSet = new MfpNutrientSet { Calories = 180, Protein = 8, Carbs = 30, Fat = 2 },
            Food = new MfpFood
            {
                Id = "food-1",
                Description = "Wholemeal Bread",
                Brand = "Helga",
                NutrientSet = new MfpNutrientSet { Calories = 90, Protein = 4, Carbs = 15, Fat = 1 },
            },
        };

    private static Dictionary<string, string> Breakfast => new() { ["entry-1"] = "Breakfast" };

    private static (DateTimeOffset From, DateTimeOffset To) WholeDay =>
        (new DateTimeOffset(2026, 7, 19, 0, 0, 0, TimeSpan.Zero),
         new DateTimeOffset(2026, 7, 21, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Map_TakesNutrientsFromConsumedSet_NotThePerServingSet()
    {
        var (from, to) = WholeDay;

        var import = Mapper().Map([Entry()], Clock, from, to, Breakfast)
            .Should().ContainSingle().Subject;

        import.Carbs.Should().Be(30);
        import.Protein.Should().Be(8);
        import.Fat.Should().Be(2);
        import.Energy.Should().Be(753.12m);

        // The food record keeps the per-serving values for deduplication.
        import.Food!.Carbs.Should().Be(15);
        import.Food.Energy.Should().Be(376.56m);
    }

    [Fact]
    public void Map_StoresTheGraphsKilocaloriesAsKilojoules()
    {
        var (from, to) = WholeDay;
        var entry = Entry();
        entry.ConsumedNutrientSet = new MfpNutrientSet { Calories = 100, Carbs = 20 };
        entry.Food!.NutrientSet = new MfpNutrientSet { Calories = 250, Carbs = 50 };

        var import = Mapper().Map([entry], Clock, from, to, Breakfast)
            .Should().ContainSingle().Subject;

        import.Energy.Should().Be(418.4m);
        import.Food!.Energy.Should().Be(1046m);
    }

    [Fact]
    public void Map_LeavesOutAnEntryWithNoCarbsValue_AndKeepsTheOthers()
    {
        var (from, to) = WholeDay;
        var noValue = Entry("no-value");
        noValue.ConsumedNutrientSet!.Carbs = null;
        var noSet = Entry("no-set");
        noSet.ConsumedNutrientSet = null;
        var zero = Entry("zero");
        zero.ConsumedNutrientSet!.Carbs = 0;
        var withoutCarbs = new List<string>();

        var imports = Mapper().Map([noValue, noSet, zero, Entry()], Clock, from, to, withoutCarbs: withoutCarbs);

        imports.Select(i => (i.ExternalEntryId, i.Carbs)).Should().Equal(("zero", 0m), ("entry-1", 30m));
        withoutCarbs.Should().Equal("no-value", "no-set");
    }

    [Fact]
    public void Map_DoesNotCountAnEntryWithNoCarbsValueOutsideTheWindow()
    {
        var from = new DateTimeOffset(2026, 7, 21, 0, 0, 0, TimeSpan.Zero);
        var entry = Entry();
        entry.ConsumedNutrientSet = null;
        var withoutCarbs = new List<string>();

        Mapper().Map([entry], Clock, from, from.AddDays(1), withoutCarbs: withoutCarbs).Should().BeEmpty();

        withoutCarbs.Should().BeEmpty();
    }

    [Fact]
    public void Map_WritesNoFoodRecord_WhenTheFoodHasNoCarbsValue()
    {
        var (from, to) = WholeDay;
        var entry = Entry();
        entry.Food!.NutrientSet!.Carbs = null;

        var import = Mapper().Map([entry], Clock, from, to).Should().ContainSingle().Subject;

        import.Food.Should().BeNull();
        import.ExternalFoodId.Should().Be("food-1");
        import.Carbs.Should().Be(30);
    }

    [Fact]
    public void Map_PopulatesIdentityAndServingFields()
    {
        var (from, to) = WholeDay;

        var import = Mapper().Map([Entry()], Clock, from, to, Breakfast)
            .Should().ContainSingle().Subject;

        import.ConnectorSource.Should().Be(DataSources.MyFitnessPalConnector);
        import.ExternalEntryId.Should().Be("entry-1");
        import.ExternalFoodId.Should().Be("food-1");
        import.MealName.Should().Be("Breakfast");
        import.Servings.Should().Be(2);
        import.ServingDescription.Should().Be("2 x 1 slice");
        import.LoggedAt.Should().Be(new DateTimeOffset(2026, 7, 20, 9, 15, 0, TimeSpan.Zero));
        import.Food!.Name.Should().Be("Wholemeal Bread");
        import.Food.BrandName.Should().Be("Helga");
        import.Food.Unit.Should().Be("slice");
    }

    [Fact]
    public void Map_ImportsEntriesTheAttributionCouldNotName()
    {
        var (from, to) = WholeDay;

        // An unattributed day still yields entries; only the meal name and its implied hour are lost.
        var import = Mapper().Map([Entry()], Clock, from, to).Should().ContainSingle().Subject;

        import.MealName.Should().BeNull("an unnamed import keeps the name already stored");
        import.Carbs.Should().Be(30);
        import.ConsumedAt.Should().Be(new DateTimeOffset(2026, 7, 20, 12, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Map_DropsEntriesOutsideTheRequestedWindow()
    {
        var from = new DateTimeOffset(2026, 7, 21, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 7, 22, 0, 0, 0, TimeSpan.Zero);

        Mapper().Map([Entry()], Clock, from, to, Breakfast).Should().BeEmpty();
    }

    [Fact]
    public void Map_KeepsAnEntryExactlyAtEitherEndOfTheWindow()
    {
        var noon = new DateTimeOffset(2026, 7, 20, 12, 0, 0, TimeSpan.Zero);
        var entry = Entry(consumedAt: "12:00:00");

        Mapper().Map([entry], Clock, noon, noon.AddHours(1)).Should().ContainSingle();
        Mapper().Map([entry], Clock, noon.AddHours(-1), noon).Should().ContainSingle();
    }

    [Fact]
    public void Map_SkipsEntriesWithAnUnparseableDate()
    {
        var (from, to) = WholeDay;

        Mapper().Map([Entry(date: "not-a-date")], Clock, from, to, Breakfast).Should().BeEmpty();
    }

    [Fact]
    public void Map_HandlesEntriesWithoutAFood()
    {
        var (from, to) = WholeDay;
        var entry = Entry();
        entry.Food = null;

        var import = Mapper().Map([entry], Clock, from, to, Breakfast)
            .Should().ContainSingle().Subject;

        import.Food.Should().BeNull();
        import.ExternalFoodId.Should().BeEmpty();
    }

    [Theory]
    [InlineData("09:13:00")]
    [InlineData("09:13:00.000")]
    [InlineData("09:13")]
    public void ResolveConsumedAt_CombinesAReportedTimeOfDayWithTheEntryDate(string consumedAt)
    {
        // Production sends consumedAt as a bare local time. Parsing it as an instant would date the
        // entry to the day of the sync, silently moving years of history onto today.
        var resolved = MyFitnessPalFoodEntryMapper.ResolveConsumedAt(
            Entry(consumedAt: consumedAt), new DateOnly(2025, 5, 23), null, ClockOf(10));

        // At +10, 09:13 local on the 23rd is 23:13 UTC on the 22nd — matching the loggedAt instant
        // production reports alongside it.
        // The store takes only a UTC offset, so the exact form counts too.
        resolved.ConsumedAt.Should().BeExactly(new DateTimeOffset(2025, 5, 22, 23, 13, 0, TimeSpan.Zero));
        resolved.IsTimeInferred.Should().BeFalse();
    }

    [Theory]
    [InlineData("2026-01-15", "09:13:00", "2026-01-14T22:13:00Z")]
    [InlineData("2026-07-15", "09:13:00", "2026-07-14T23:13:00Z")]
    [InlineData("2026-01-15", null, "2026-01-15T07:00:00Z")]
    [InlineData("2026-07-15", null, "2026-07-15T08:00:00Z")]
    public void ResolveConsumedAt_WithNoOffset_ReadsTheTimeInTheTenantZoneOnBothSidesOfAClockChange(
        string date, string? consumedAt, string expectedUtc)
    {
        var resolved = MyFitnessPalFoodEntryMapper.ResolveConsumedAt(
            Entry(consumedAt: consumedAt), DateOnly.Parse(date, CultureInfo.InvariantCulture), "Dinner",
            ClockOf(0, "Australia/Sydney"));

        resolved.ConsumedAt.Should().Be(DateTimeOffset.Parse(expectedUtc, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(-3.5, "2026-07-15T12:43:00Z")]
    [InlineData(5.75, "2026-07-15T03:28:00Z")]
    public void ResolveConsumedAt_AnOffsetWinsOverTheTenantZone(double offsetHours, string expectedUtc)
    {
        var resolved = MyFitnessPalFoodEntryMapper.ResolveConsumedAt(
            Entry(consumedAt: "09:13:00"), new DateOnly(2026, 7, 15), null, ClockOf(offsetHours, "Australia/Sydney"));

        resolved.ConsumedAt.Should().Be(DateTimeOffset.Parse(expectedUtc, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Map_LeavesAFieldThatIsAlreadyAnInstantUnchangedByTheTenantZone()
    {
        var (from, to) = WholeDay;

        var import = Mapper().Map([Entry(consumedAt: "2026-07-20T08:30:00Z")], ClockOf(0, "Australia/Sydney"), from, to)
            .Should().ContainSingle().Subject;

        import.ConsumedAt.Should().Be(new DateTimeOffset(2026, 7, 20, 8, 30, 0, TimeSpan.Zero));
        import.LoggedAt.Should().Be(new DateTimeOffset(2026, 7, 20, 9, 15, 0, TimeSpan.Zero));
    }

    [Theory]
    [InlineData("Pacific/Auckland", "2026-07-20T12:00:00Z", "2026-07-20", false)]
    [InlineData("Pacific/Auckland", "2026-07-20T12:00:00Z", "2026-07-21", true)]
    [InlineData("America/Los_Angeles", "2026-07-20T06:00:00Z", "2026-07-19", true)]
    [InlineData("America/Los_Angeles", "2026-07-20T06:00:00Z", "2026-07-18", false)]
    public void Overlaps_JudgesADiaryDayByTheTenantsMidnights(string zone, string from, string day, bool expected)
    {
        var start = DateTimeOffset.Parse(from, CultureInfo.InvariantCulture);

        ClockOf(0, zone).Overlaps(DateOnly.Parse(day, CultureInfo.InvariantCulture), start, start.AddHours(1))
            .Should().Be(expected);
    }

    [Fact]
    public void ResolveConsumedAt_PrefersTheReportedTimestamp()
    {
        // Production leaves consumedAt null, but honour it if MyFitnessPal ever populates it.
        var resolved = MyFitnessPalFoodEntryMapper.ResolveConsumedAt(
            Entry(consumedAt: "2026-07-20T08:30:00Z"), new DateOnly(2026, 7, 20), "Dinner", Clock);

        resolved.ConsumedAt.Should().Be(new DateTimeOffset(2026, 7, 20, 8, 30, 0, TimeSpan.Zero));
        resolved.IsTimeInferred.Should().BeFalse();
    }

    [Theory]
    [InlineData("Breakfast", 8)]
    [InlineData("lunch", 12)]
    [InlineData("Dinner", 18)]
    [InlineData("Snacks", 15)]
    public void ResolveConsumedAt_DerivesTheHourFromTheMealName(string mealName, int expectedHour)
    {
        var resolved = MyFitnessPalFoodEntryMapper.ResolveConsumedAt(
            Entry(), new DateOnly(2026, 7, 20), mealName, Clock);

        resolved.ConsumedAt.Should().Be(new DateTimeOffset(2026, 7, 20, expectedHour, 0, 0, TimeSpan.Zero));
        resolved.IsTimeInferred.Should().BeTrue();
    }

    [Theory]
    [InlineData("Second Breakfast")]
    [InlineData(null)]
    public void ResolveConsumedAt_FallsBackToMidday_ForARenamedOrUnknownMeal(string? mealName)
    {
        var resolved = MyFitnessPalFoodEntryMapper.ResolveConsumedAt(
            Entry(), new DateOnly(2026, 7, 20), mealName, Clock);

        resolved.ConsumedAt.Should().Be(new DateTimeOffset(2026, 7, 20, 12, 0, 0, TimeSpan.Zero));
        resolved.IsTimeInferred.Should().BeTrue();
    }

    [Fact]
    public void FormatServingDescription_OmitsTheMultiplier_ForASingleServing()
    {
        MyFitnessPalFoodEntryMapper
            .FormatServingDescription(new MfpServingSize { Amount = 100, Unit = "g" }, 1)
            .Should().Be("100 g");
    }
}
