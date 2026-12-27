using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Twiist.Mappers;
using Nocturne.Connectors.Twiist.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Connectors.Twiist.Tests.Mappers;

public class TwiistDoseAndMealMapperTests
{
    private static readonly DateTime At = new(2026, 6, 16, 22, 42, 0, DateTimeKind.Utc);

    [Fact]
    public void MapBoluses_TakesTheWholeDoseAtItsStart()
    {
        var bolus = Boluses(new TwiistInsulinDose
        {
            DoseType = "Bolus",
            StartDate = At,
            EndDate = At.AddMinutes(3),
            Value = 0.35m,
        }).Should().ContainSingle().Subject;

        bolus.Timestamp.Should().Be(At);
        bolus.Insulin.Should().Be(0.35);
        bolus.Programmed.Should().Be(0.35);
        bolus.Delivered.Should().Be(0.35);
        bolus.BolusType.Should().Be(BolusType.Normal);
        bolus.Kind.Should().Be(BolusKind.Manual);
    }

    [Theory]
    [InlineData("Basal", 2)]
    [InlineData("TempBasal", 2)]
    [InlineData("Suspend", 0)]
    [InlineData("Resume", 0)]
    [InlineData(null, 2)]
    [InlineData("Bolus", null)]
    public void MapBoluses_ADoseThatIsNoBolusOrHasNoAmount_IsLeftOut(string? doseType, int? value) =>
        Boluses(new TwiistInsulinDose { DoseType = doseType, StartDate = At, Value = value }).Should().BeEmpty();

    [Theory]
    [InlineData(10800, 180)]
    [InlineData(null, null)]
    public void MapMeals_ReadsTheAbsorptionTimeInMinutes(int? seconds, int? minutes) =>
        Meals(new TwiistMeal { StartDate = At, Grams = 12.5m, AbsorptionTimeSeconds = seconds })
            .Should().ContainSingle().Which.AbsorptionTime.Should().Be(minutes);

    [Fact]
    public void MapMeals_AMealStandsWhenItWasEaten_OrWhenItWasEnteredIfThatIsAllThereIs() =>
        Meals(
                new TwiistMeal { StartDate = At, AddedDate = At.AddMinutes(40), Grams = 12.5m },
                new TwiistMeal { AddedDate = At.AddHours(2), Grams = 20m })
            .Select(c => (c.Timestamp, c.Carbs))
            .Should().Equal((At, 12.5), (At.AddHours(2), 20));

    [Fact]
    public void MapMeals_AMealWithoutCarbs_IsLeftOut() =>
        Meals(new TwiistMeal { StartDate = At, Grams = 0m }, new TwiistMeal { StartDate = At }).Should().BeEmpty();

    [Fact]
    public void MapMeals_LessThanAGram_IsStillAMeal() =>
        Meals(new TwiistMeal { StartDate = At, Grams = 0.5m }).Should().ContainSingle().Which.Carbs.Should().Be(0.5);

    /// <summary>A person changed the 30 g to 15 g. The meal of 15 g keeps its own row, and theirs stays the one of 30 g.</summary>
    [Fact]
    public void MapMeals_CarbsAPersonChanged_AreNotTakenForAnotherMeal()
    {
        List<TwiistMeal> meals =
        [
            new() { StartDate = At, AddedDate = At, Grams = 30m },
            new() { StartDate = At, AddedDate = At.AddMinutes(1), Grams = 15m },
        ];
        var mapper = new TwiistMealMapper(NullLogger.Instance);
        var ids = mapper.StoredIds(meals);

        mapper.MapMeals(meals, new Dictionary<string, CarbIntake>
        {
            [ids[0]] = new() { Carbs = 15, EditedFields = [nameof(CarbIntake.Carbs)] },
            [ids[1]] = new() { Carbs = 15 },
        })
            .Select(meal => (meal.LegacyId, meal.Carbs)).Should().BeEquivalentTo([(ids[0], 30.0), (ids[1], 15.0)]);
    }

    /// <summary>A person changed the second meal from 45 g to 30 g, and twiist the first from 15 g to 25 g.</summary>
    [Fact]
    public void MapMeals_AsManyStoredAsSent_KeepTheirOrderBesideAChangeOfAPerson()
    {
        List<TwiistMeal> meals =
        [
            new() { StartDate = At, AddedDate = At, Grams = 25m },
            new() { StartDate = At, AddedDate = At.AddMinutes(1), Grams = 45m },
        ];
        var mapper = new TwiistMealMapper(NullLogger.Instance);
        var ids = mapper.StoredIds(meals);

        mapper.MapMeals(meals, new Dictionary<string, CarbIntake>
        {
            [ids[0]] = new() { Carbs = 15 },
            [ids[1]] = new() { Carbs = 30, EditedFields = [nameof(CarbIntake.Carbs)] },
        })
            .Select(meal => (meal.LegacyId, meal.Carbs)).Should().BeEquivalentTo([(ids[0], 25.0), (ids[1], 45.0)]);
    }

    /// <summary>A person changed the first stored meal from 45 g to 30 g, and the second is one of 15 g or none.</summary>
    [Theory]
    [InlineData(new[] { 45 }, true, "1:45")]
    [InlineData(new[] { 45, 20 }, false, "1:45 2:20")]
    public void MapMeals_AMealWhoseCarbsAPersonChanged_IsNotAddedBesideThem(int[] sent, bool second, string expected)
    {
        List<TwiistMeal> meals = [.. sent.Select((grams, i) => new TwiistMeal { StartDate = At, AddedDate = At.AddMinutes(i), Grams = grams })];
        var mapper = new TwiistMealMapper(NullLogger.Instance);
        var ids = mapper.StoredIds(meals).ToList();
        var stored = new Dictionary<string, CarbIntake> { [ids[0]] = new() { Carbs = 30, EditedFields = [nameof(CarbIntake.Carbs)] } };
        if (second)
            stored[ids[1]] = new() { Carbs = 15 };

        string.Join(' ', mapper.MapMeals(meals, stored).Select(meal => $"{ids.IndexOf(meal.LegacyId!) + 1}:{meal.Carbs}").Order())
            .Should().Be(expected);
    }

    /// <summary>The ids are those of one start time, in order, and the stored carbs are under the first ones. 0 is a meal that a person deleted.</summary>
    [Theory]
    [InlineData(new[] { 45 }, new[] { 30 }, "1:30")]
    [InlineData(new[] { 45, 15 }, new[] { 15, 30 }, "1:30 2:15")]
    [InlineData(new[] { 45 }, new[] { 45, 15 }, "1:45 2:15")]
    [InlineData(new[] { 45 }, new[] { 30, 15 }, "2:30")]
    [InlineData(new[] { 45, 15 }, new[] { 20 }, "3:20")]
    [InlineData(new[] { 45, 15, 10 }, new[] { 10, 20 }, "3:10 4:20")]
    [InlineData(new[] { 0, 15 }, new[] { 45 }, "1:45")]
    [InlineData(new[] { 45, 15 }, new[] { 15 }, "2:15")]
    public void MapMeals_AMealIsWrittenOverAnother_OnlyWhenAsManyAreStoredAsSent(int[] stored, int[] sent, string expected)
    {
        List<TwiistMeal> meals = [.. sent.Select((grams, i) => new TwiistMeal { StartDate = At, AddedDate = At.AddMinutes(i), Grams = grams })];
        var mapper = new TwiistMealMapper(NullLogger.Instance);
        var ids = mapper.StoredIds(meals).ToList();

        var mapped = mapper.MapMeals(
            meals, stored.Select((grams, i) => (ids[i], grams)).Where(row => row.grams > 0).ToDictionary(row => row.Item1, row => new CarbIntake { Carbs = row.grams }));

        string.Join(' ', mapped.Select(meal => $"{ids.IndexOf(meal.LegacyId!) + 1}:{meal.Carbs}").Order()).Should().Be(expected);
    }

    /// <summary>The cases of no amount that are passed over have no end that has passed, so the bolus can still run.</summary>
    [Theory]
    [InlineData(true, null, -1, true)]
    [InlineData(true, null, 0, true)]
    [InlineData(true, null, 1, null)]
    [InlineData(true, null, null, null)]
    [InlineData(true, -2, null, true)]
    [InlineData(true, 0, null, false)]
    [InlineData(true, 2, null, false)]
    [InlineData(false, 2, null, true)]
    [InlineData(false, 0, null, false)]
    [InlineData(false, null, null, true)]
    public void BolusRecords_TellABolusThatWasReadFromOneThatWasNot(bool timed, int? value, int? endsIn, bool? isUnread)
    {
        var now = At.AddMinutes(10);
        var records = new TwiistInsulinMapper(NullLogger.Instance).BolusRecords(
            [
                new TwiistInsulinDose
                {
                    Identifier = "dose-1", DoseType = "Bolus", StartDate = timed ? At : null, Value = value,
                    EndDate = endsIn is { } minutes ? now.AddMinutes(minutes) : null,
                },
                new TwiistInsulinDose { DoseType = "Suspend", StartDate = At },
            ],
            now);

        records.Select(record => (bool?)record.IsUnread).Should().Equal(isUnread is null ? [] : [isUnread]);
        records.Should().OnlyContain(record => record.Key == "bolus:dose-1" && record.At == (timed ? At : null));
    }

    [Theory]
    [InlineData(59, null, 0)]
    [InlineData(59, 1, 0)]
    [InlineData(60, null, 1)]
    [InlineData(60, 1, 0)]
    public void BolusRecords_ABolusWithNoAmountIsNotTakenToRunForever(int startedAgo, int? endsIn, int reported)
    {
        var dose = new TwiistInsulinDose
        {
            Identifier = "dose-1",
            DoseType = "Bolus",
            StartDate = At,
            EndDate = At.AddMinutes(startedAgo + endsIn ?? 0),
        };
        if (endsIn is null)
            dose.EndDate = null;

        new TwiistInsulinMapper(NullLogger.Instance).BolusRecords([dose], At.AddMinutes(startedAgo))
            .Count(record => record.IsUnread).Should().Be(reported);
    }

    /// <summary>
    /// As the meals: the stored amounts are under the first ids of one start time, 0 is a bolus that a person deleted, and
    /// a person changed those that are negative.
    /// </summary>
    [Theory]
    [InlineData(new[] { 4 }, new[] { 3 }, "1:3")]
    [InlineData(new[] { 4, 1 }, new[] { 1, 3 }, "1:3 2:1")]
    [InlineData(new[] { 4 }, new[] { 4, 1 }, "1:4 2:1")]
    [InlineData(new[] { 4 }, new[] { 3, 1 }, "2:3")]
    [InlineData(new[] { 0, 1 }, new[] { 4 }, "1:4")]
    [InlineData(new[] { -3, 1 }, new[] { 4 }, "1:4")]
    [InlineData(new[] { -3 }, new[] { 4, 3 }, "1:4 2:3")]
    public void MapBoluses_ABolusWithoutIdentifier_IsWrittenOverAnother_OnlyWhenAsManyAreStoredAsSent(int[] stored, int[] sent, string expected)
    {
        List<TwiistInsulinDose> doses = [.. sent.Select((units, i) => new TwiistInsulinDose { DoseType = "Bolus", StartDate = At, EndDate = At.AddSeconds(i), Value = units })];
        var mapper = new TwiistInsulinMapper(NullLogger.Instance);
        var ids = mapper.StoredIds(doses).ToList();

        var mapped = mapper.MapBoluses(doses, stored.Select((units, i) => (Id: ids[i], units)).Where(row => row.units != 0)
            .ToDictionary(row => row.Id, row => new Bolus { Insulin = Math.Abs(row.units), EditedFields = row.units < 0 ? [nameof(Bolus.Insulin)] : null }));

        string.Join(' ', mapped.Select(bolus => $"{ids.IndexOf(bolus.LegacyId!) + 1}:{bolus.Insulin}").Order()).Should().Be(expected);
    }

    private static List<Bolus> Boluses(params TwiistInsulinDose[] doses) =>
        [.. new TwiistInsulinMapper(NullLogger.Instance).MapBoluses([.. doses])];

    private static List<CarbIntake> Meals(params TwiistMeal[] meals) =>
        [.. new TwiistMealMapper(NullLogger.Instance).MapMeals([.. meals])];
}
