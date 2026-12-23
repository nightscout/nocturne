using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.Services.Demo.Configuration;
using Nocturne.Services.Demo.Services;
using Xunit;

namespace Nocturne.API.Tests.Services.Seeding;

public class DemoPhysiologyTests
{
    private static readonly DemoPhysiologyProfile Profile = new()
    {
        Dia = 5,
        CurrentBasal = 1,
        Sens = 40,
        CarbRatio = 10,
        Peak = 75,
    };

    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0);

    [Fact]
    public void Simulator_OneUnitLowersGlucoseBySensInTotal()
    {
        var simulator = new OrefPhysiologySimulator(NullLogger<OrefPhysiologySimulator>.Instance, Profile);
        simulator.AddInsulinDose(Start, 5);

        var drop = Enumerable.Range(0, 12 * 6)
            .Sum(i => simulator.CalculateInsulinActivity(Start.AddMinutes(5 * i)));

        drop.Should().BeApproximately(5 * 40, 5);
    }

    [Fact]
    public void Simulator_ActivityIsMinusTheSlopeOfIob()
    {
        var simulator = new OrefPhysiologySimulator(NullLogger<OrefPhysiologySimulator>.Instance, Profile);
        simulator.AddInsulinDose(Start, 5);

        foreach (var minutes in new[] { 30, 75, 150, 240 })
        {
            var iobBefore = simulator.CalculateIob(Start.AddMinutes(minutes - 0.5));
            var iobAfter = simulator.CalculateIob(Start.AddMinutes(minutes + 0.5));
            var perFiveMinutes = (iobBefore - iobAfter) * Profile.Sens * 5;

            simulator.CalculateInsulinActivity(Start.AddMinutes(minutes))
                .Should().BeApproximately(perFiveMinutes, perFiveMinutes * 0.1 + 0.05);
        }
    }

    [Fact]
    public void Simulator_OneGramRaisesGlucoseBySensOverCarbRatioInTotal()
    {
        var simulator = new OrefPhysiologySimulator(NullLogger<OrefPhysiologySimulator>.Instance, Profile);
        simulator.AddCarbs(Start, 50, 2);

        var rise = Enumerable.Range(0, 12 * 6)
            .Sum(i => simulator.CalculateCarbAbsorptionRate(Start.AddMinutes(5 * i)));

        rise.Should().BeApproximately(50 * 4.0, 10);
    }

    /// <summary>
    /// The profile a simulator takes when it is given none: 5 hours of action with its peak at
    /// 75 minutes, 0.9 U/hr, 45 mg/dL per unit and 10 grams per unit.
    /// </summary>
    [Fact]
    public void Simulator_WithNoProfileActsAsTheDefaultOne()
    {
        var simulator = new OrefPhysiologySimulator(NullLogger<OrefPhysiologySimulator>.Instance);

        // Half of 0.9 U/hr leaves half of the liver's 1 mg/dL uncovered.
        simulator.SimulateNextGlucose(100, Start, Start, basalRate: 0.45).Should().BeApproximately(100.5, 1e-9);

        simulator.AddInsulinDose(Start, 2);
        simulator.AddCarbs(Start, 20, 2);
        double Activity(int minutes) => simulator.CalculateInsulinActivity(Start.AddMinutes(minutes));

        Enumerable.Range(0, 61).Sum(i => Activity(5 * i)).Should().BeApproximately(2 * 45, 1e-6);
        Enumerable.Range(0, 37).Sum(i => simulator.CalculateCarbAbsorptionRate(Start.AddMinutes(5 * i)))
            .Should().BeApproximately(20 * 45 / 10.0, 2);
        Activity(75).Should().BeGreaterThan(Activity(74)).And.BeGreaterThan(Activity(76));
        Activity(299).Should().BeGreaterThan(0);
        Activity(300).Should().Be(0);
    }

    /// <summary>
    /// Every report is judged against this stream. It has to look like a real
    /// T1D on AID: mostly in range, with real highs and some lows. The seed and
    /// end date pin one timeline, so the bounds hold on every run.
    /// </summary>
    [Fact]
    public void Timeline_GlucoseMixLooksLikeRealType1()
    {
        var generator = new DemoDataGenerator(
            Options.Create(new DemoModeConfiguration { BackfillDays = 28, RandomSeed = 1234 }),
            DemoTestClock.Host,
            NullLogger<DemoDataGenerator>.Instance,
            NullLoggerFactory.Instance);

        var glucose = generator.GenerateHistoricalTimeline(new DateTime(2026, 9, 24, 12, 0, 0, DateTimeKind.Local)).Select(s => s.Entry.Sgv ?? 0).ToList();
        double Percent(Func<double, bool> f) => 100.0 * glucose.Count(f) / glucose.Count;

        Percent(g => g >= 70 && g <= 180).Should().BeInRange(68, 85);
        Percent(g => g > 180).Should().BeGreaterThan(8);
        Percent(g => g > 250).Should().BeGreaterThan(0);
        Percent(g => g < 70).Should().BeInRange(0.5, 10);
    }
}
