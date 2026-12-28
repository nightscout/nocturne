using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using BolusType = Nocturne.Core.Models.V4.BolusType;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>Which values of its source's record a stored copy takes, and which were settled here.</summary>
[Trait("Category", "Unit")]
public class CopiedValuesTests
{
    private static readonly DateTime At = new(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);

    private static void Takes<T>(T stored, T served, params Func<T, object?>[] values) where T : class, IV4Record
    {
        stored.Timestamp = At;
        served.Timestamp = At.AddMinutes(5);

        CopiedValues.Take(stored, served).Should().BeTrue();

        foreach (var value in values.Append(record => record.Timestamp))
            value(stored).Should().Be(value(served));
        CopiedValues.Take(stored, served).Should().BeFalse("nothing is left to correct");
    }

    [Fact]
    public void A_bolus_takes_its_amounts_and_keeps_its_insulin_and_links()
    {
        var insulin = new TreatmentInsulinContext { PatientInsulinId = Guid.CreateVersion7(), InsulinName = "Rapid" };
        var stored = new Bolus { Insulin = 4, InsulinContext = insulin, BolusCalculationId = Guid.CreateVersion7() };
        var calculation = stored.BolusCalculationId;

        Takes(
            stored,
            new Bolus
            {
                Insulin = 5,
                Programmed = 6,
                Delivered = 5,
                BolusType = BolusType.Square,
                Duration = 30,
                ImmediateInsulin = 2,
                Unabsorbed = 1,
            },
            b => b.Insulin, b => b.Programmed, b => b.Delivered, b => b.BolusType, b => b.Duration, b => b.ImmediateInsulin, b => b.Unabsorbed);

        stored.InsulinContext.Should().BeSameAs(insulin);
        stored.BolusCalculationId.Should().Be(calculation);
    }

    [Fact]
    public void A_temp_basal_takes_its_rate_and_span_and_keeps_an_end_the_source_has_not_yet()
    {
        Takes(
            new TempBasal { Rate = 1, EndTimestamp = At.AddMinutes(10) },
            new TempBasal { Rate = 2, Percent = 150, EndTimestamp = At.AddMinutes(30) },
            b => b.Rate, b => b.Percent, b => b.EndTimestamp);

        var ended = new TempBasal { StartTimestamp = At, Rate = 1, EndTimestamp = At.AddMinutes(10) };
        CopiedValues.Take(ended, new TempBasal { StartTimestamp = At, Rate = 1 }).Should().BeFalse();
    }

    [Fact]
    public void Every_other_type_takes_what_it_measures_or_says()
    {
        Takes(new CarbIntake { Carbs = 40 },
            new CarbIntake { Carbs = 45, CarbTime = 5, AbsorptionTime = 180, FatGrams = 1, ProteinGrams = 2, FoodType = "Bread" },
            c => c.Carbs, c => c.CarbTime, c => c.AbsorptionTime, c => c.FatGrams, c => c.ProteinGrams, c => c.FoodType);
        Takes(new BGCheck { Glucose = 100, Units = GlucoseUnit.MgDl },
            new BGCheck { Glucose = 6, Units = GlucoseUnit.Mmol, GlucoseType = GlucoseType.Finger },
            c => c.Glucose, c => c.Units, c => c.GlucoseType);
        Takes(new DeviceEvent { EventType = DeviceEventType.SiteChange },
            new DeviceEvent { EventType = DeviceEventType.SensorStart, Notes = "left arm" }, e => e.EventType, e => e.Notes);
        Takes(new BasalInjection { Units = 10 }, new BasalInjection { Units = 12, Notes = "late" }, i => i.Units, i => i.Notes);
        Takes(new Note { Text = "a" }, new Note { Text = "b", EventType = "Note", IsAnnouncement = true },
            n => n.Text, n => n.EventType, n => n.IsAnnouncement);
        Takes(new BolusCalculation { CarbInput = 10 },
            new BolusCalculation
            {
                CarbInput = 20,
                BloodGlucoseInput = 120,
                InsulinOnBoard = 1,
                InsulinRecommendation = 2,
                InsulinRecommendationForCorrection = 3,
                InsulinRecommendationForCarbs = 4,
                CarbRatio = 5,
                InsulinProgrammed = 6,
                EnteredInsulin = 7,
                SplitNow = 8,
                SplitExt = 9,
                PreBolus = 10,
            },
            c => c.CarbInput, c => c.BloodGlucoseInput, c => c.InsulinOnBoard, c => c.InsulinRecommendation,
            c => c.InsulinRecommendationForCorrection, c => c.InsulinRecommendationForCarbs, c => c.CarbRatio, c => c.InsulinProgrammed,
            c => c.EnteredInsulin, c => c.SplitNow, c => c.SplitExt, c => c.PreBolus);
    }

    /// <summary>The connector stores a reading as smoothed or not by its own setting, and the copy of the value there moves with it.</summary>
    [Fact]
    public void A_reading_takes_its_value_and_the_copy_of_it_that_smoothing_left()
    {
        var stored = new SensorGlucose { Mgdl = 100, SmoothedMgdl = 100, UnsmoothedMgdl = 90 };

        Takes(stored, new SensorGlucose { Mgdl = 110, Direction = GlucoseDirection.Flat, TrendRate = 1, Delta = 2 },
            g => g.Mgdl, g => g.Direction, g => g.TrendRate, g => g.Delta);

        (stored.SmoothedMgdl, stored.UnsmoothedMgdl).Should().Be((110d, 90d));
    }

    /// <summary>The source has no schedule, or another one, so its rate is not the rate here.</summary>
    [Theory]
    [InlineData(0.8, 2.0, 2.8)]
    [InlineData(null, 2.0, 2.0)]
    public void An_extended_bolus_takes_its_own_rate_and_keeps_the_schedule_of_this_store(double? scheduled, double extended, double rate)
    {
        TempBasal Part(double own) => new() { StartTimestamp = At, Rate = own + 0.3, ExtendedBolusRate = own, Origin = TempBasalOrigin.ExtendedBolus };
        var stored = Part(1);
        (stored.ScheduledRate, stored.Rate) = (scheduled, (scheduled ?? 0) + 1);

        CopiedValues.Take(stored, Part(1)).Should().BeFalse("only its schedule differs");
        CopiedValues.Take(stored, Part(extended)).Should().BeTrue();
        (stored.ExtendedBolusRate, stored.Rate, stored.ScheduledRate).Should().Be((extended, rate, scheduled));
    }
}
