using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Mappers;

/// <summary>
/// The V2 meter reading and the V3 history meal Glooko sends without a guid are keyed by the time it sent, so a
/// time zone history edit moves their time and not their id.
/// </summary>
public class GlookoRawTimeIdTests
{
    private const string NewYork = "America/New_York";
    private const string London = "Europe/London";
    private const string Ten = "2026-12-03T10:00:00Z";
    private const string Eleven = "2026-12-03T11:00:00Z";

    private static BGCheck Meter(string zone, string timestamp, string? guid = null) =>
        new GlookoSensorGlucoseMapper(new GlookoConnectorConfiguration(), "glooko-connector", OneZoneGlookoTime.In(zone), NullLogger.Instance)
            .TransformBatchDataToBGChecks(new GlookoBatchData
            {
                MeterReadings = [new GlookoMeterReading { Timestamp = timestamp, Value = 11000, Guid = guid }],
            }).Single();

    private static (CarbIntake Carbs, GlookoFoodEntryImport Food) Meal(string zone, string timestamp, string? guid = null)
    {
        var mapper = new GlookoV4TreatmentMapper("glooko-connector", OneZoneGlookoTime.In(zone), NullLogger.Instance);
        var histories = new GlookoV3HistoriesResponse
        {
            Histories =
            [
                new GlookoV3HistoryEntry
                {
                    Type = "meals",
                    Item = new GlookoV3HistoryMeal
                    {
                        Timestamp = timestamp, Carbs = 35, Guid = guid, Foods = [new GlookoV3HistoryFood { Name = "Toast", Carbs = 35 }],
                    },
                },
            ],
        };
        return (mapper.MapV3HistoryMealsToCarbIntakes(histories).Single(), mapper.MapV3HistoryMealsToConnectorEntries(histories).Single());
    }

    private static DateTime Utc(int hour) => new(2026, 12, 3, hour, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_meter_reading_has_one_id_and_two_times_under_two_histories()
    {
        var (before, after) = (Meter(NewYork, Ten), Meter(London, Ten));

        after.LegacyId.Should().Be(before.LegacyId).And.Be($"glooko_meter_raw_{Utc(10).Ticks}");
        before.Timestamp.Should().Be(Utc(15));
        after.Timestamp.Should().Be(Utc(10));
    }

    [Fact]
    public void Two_meter_readings_at_different_raw_times_have_different_ids() =>
        Meter(NewYork, Ten).LegacyId.Should().NotBe(Meter(NewYork, Eleven).LegacyId);

    [Fact]
    public void A_meter_reading_with_a_guid_is_keyed_by_it() =>
        Meter(NewYork, Ten, "m-1").LegacyId.Should().Be("glooko_meter_m-1");

    [Fact]
    public void A_meal_and_its_foods_have_one_id_and_two_times_under_two_histories()
    {
        var (before, after) = (Meal(NewYork, Ten), Meal(London, Ten));

        new[] { before.Food.CarbIntakeLegacyId, after.Carbs.LegacyId, after.Food.CarbIntakeLegacyId }
            .Should().AllBe(before.Carbs.LegacyId);
        before.Carbs.Timestamp.Should().Be(Utc(15));
        before.Food.Entry.ConsumedAt.Should().Be(new DateTimeOffset(Utc(15)));
        after.Carbs.Timestamp.Should().Be(Utc(10));
        after.Food.Entry.ConsumedAt.Should().Be(new DateTimeOffset(Utc(10)));
    }

    [Fact]
    public void Two_meals_at_different_raw_times_have_different_ids() =>
        Meal(NewYork, Ten).Carbs.LegacyId.Should().NotBe(Meal(NewYork, Eleven).Carbs.LegacyId);

    [Fact]
    public void A_meal_with_a_guid_and_its_foods_are_keyed_by_it()
    {
        var meal = Meal(NewYork, Ten, "meal-1");

        meal.Carbs.LegacyId.Should().Be("glooko_v3meal_meal-1");
        meal.Food.CarbIntakeLegacyId.Should().Be("glooko_v3meal_meal-1");
    }

    [Fact]
    public void A_v2_or_pen_dose_has_the_time_of_the_pump_and_not_the_other_one_beside_it()
    {
        var mapper = new GlookoV4TreatmentMapper("glooko-connector", OneZoneGlookoTime.In(London), NullLogger.Instance);
        GlookoBatchData Batch(bool deleted) => new()
        {
            NormalBoluses = [new GlookoBolus { Timestamp = Eleven, PumpTimestamp = Ten, InsulinDelivered = 4, SoftDeleted = deleted }],
        };
        var pen = new GlookoInjectionInsulin { Timestamp = Eleven, PumpTimestamp = Ten, InsulinDelivered = 4 };
        var extended = new GlookoExtendedBolus { Timestamp = Eleven, PumpTimestamp = Ten, InsulinDelivered = 4 };

        var (penBasals, penBoluses) = mapper.MapSsv2InjectionInsulin([pen], [pen]);

        new[]
        {
            mapper.MapBatchData(Batch(deleted: false)).boluses.Single().Timestamp,
            mapper.LeftOutRows(Batch(deleted: true)).boluses.Single().Timestamp,
            penBasals.Single().Timestamp,
            penBoluses.Single().Timestamp,
            mapper.MapSsv2ExtendedBoluses([extended]).boluses.Single().Timestamp,
        }.Should().AllBeEquivalentTo(Utc(10));
    }
}
