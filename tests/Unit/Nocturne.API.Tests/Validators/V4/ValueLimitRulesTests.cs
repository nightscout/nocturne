using FluentAssertions;
using FluentValidation;
using Nocturne.API.Controllers.V4.Treatments;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Validators.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Validators.V4;

/// <summary>
/// The largest numbers real clients send pass the limits. <see cref="NumberInBodyGuardTests"/> covers the refusals.
/// </summary>
[Trait("Category", "Unit")]
public class ValueLimitRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Hours of offset, from a place at UTC-12 to one at UTC+14.</summary>
    public static TheoryData<int> Offsets => new() { -12 * 60, 0, 345, 14 * 60 };

    [Theory]
    [MemberData(nameof(Offsets))]
    public void Every_offset_from_utc_there_is_passes(int offset) =>
        ShouldPass(new CreateCarbIntakeRequestValidator(), new CreateCarbIntakeRequest { Timestamp = Now, Carbs = 20, UtcOffset = offset });

    [Fact]
    public void A_day_of_pump_insulin_as_one_bolus_passes() =>
        ShouldPass(new CreateBolusRequestValidator(), new CreateBolusRequest
        {
            Timestamp = Now, Insulin = 300, Programmed = 300, Delivered = 300, ImmediateInsulin = 100, Unabsorbed = -2.5, Duration = 8 * 60,
        });

    [Fact]
    public void A_carb_intake_with_a_pre_bolus_and_a_day_of_absorption_passes() =>
        ShouldPass(new CreateCarbIntakeRequestValidator(), new CreateCarbIntakeRequest
        {
            Timestamp = Now, Carbs = 999, FatGrams = 400, ProteinGrams = 400, CarbTime = -60, AbsorptionTime = 24 * 60,
        });

    [Fact]
    public void A_temp_basal_at_the_highest_pump_rate_for_a_day_passes() =>
        ShouldPass(new CreateTempBasalRequestValidator(), new CreateTempBasalRequest
        {
            Timestamp = Now, Rate = 35, ScheduledRate = 35, DurationMinutes = 24 * 60,
        });

    [Fact]
    public void A_raw_sensor_count_passes() =>
        ShouldPass(new UpsertSensorGlucoseRequestValidator(), new UpsertSensorGlucoseRequest
        {
            Timestamp = Now, Mgdl = 401, TrendRate = -20, Delta = -99, Filtered = 250_000, Unfiltered = 300_000,
        });

    [Fact]
    public void A_reading_that_reports_its_trend_as_unavailable_passes() =>
        ShouldPass(new UpsertSensorGlucoseRequestValidator(), new UpsertSensorGlucoseRequest { Timestamp = Now, Mgdl = 100, TrendRate = 127 });

    [Fact]
    public void A_food_sold_by_the_kilogram_passes() =>
        ShouldPass(new FoodValidator(), new Food { Name = "Rice", Carbs = 800, Fat = 10, Protein = 70, Portion = 1000, Energy = 14_600 });

    [Fact]
    public void A_food_line_of_many_portions_passes() =>
        ShouldPass(new CarbIntakeFoodRequestValidator(), new CarbIntakeFoodRequest { Portions = 250, Carbs = 200, TimeOffsetMinutes = -90 });

    [Fact]
    public void A_heavy_person_passes() =>
        ShouldPass(new BodyWeightValidator(), new BodyWeight { Mills = Now.ToUnixTimeMilliseconds(), WeightKg = 635, BodyFatPercent = 70 });

    private static void ShouldPass<T>(IValidator<T> validator, T body) =>
        validator.Validate(body).Errors.Should().BeEmpty();
}
