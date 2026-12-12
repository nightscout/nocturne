using Nocturne.Core.Constants;
using Nocturne.Services.Demo.Services;

namespace Nocturne.API.Tests.Services.Seeding;

[Trait("Category", "Unit")]
public class DemoDeviceLifecyclePhaseTests
{
    private static readonly DateTime FirstDay = new(2026, 10, 1);

    private static List<DateTime> ChangeDays(string eventType, DemoArchetype? archetype) =>
        [.. Enumerable.Range(0, 60).Select(d => FirstDay.AddDays(d))
            .Where(day => DemoDeviceLifecycle.ChangeTimeOn(day, eventType, archetype) is not null)];

    [Theory]
    [InlineData(TreatmentTypes.SensorStart, 10)]
    [InlineData(TreatmentTypes.SiteChange, 3)]
    public void Each_person_changes_on_the_same_cycle_as_the_host_from_a_phase_of_their_own(string eventType, int cycleDays)
    {
        var host = ChangeDays(eventType, null);
        var phases = DemoArchetypes.All.Select(a => ChangeDays(eventType, a)).ToList();

        phases.Should().OnlyContain(days => days.Count == host.Count || Math.Abs(days.Count - host.Count) == 1);
        phases.Should().OnlyContain(days => days.Zip(days.Skip(1)).All(pair => (pair.Second - pair.First).Days == cycleDays));
        phases.Select(days => days[0].DayOfYear % cycleDays).Distinct().Should().HaveCountGreaterThan(1);
    }

    [Fact]
    public void People_change_sensors_on_several_different_days_of_the_cycle()
    {
        var firstDays = DemoArchetypes.All.Select(a => ChangeDays(TreatmentTypes.SensorStart, a)[0]).Distinct().ToList();

        firstDays.Should().HaveCountGreaterThanOrEqualTo(4);
    }

    [Fact]
    public void The_hosts_own_phase_is_unchanged()
    {
        ChangeDays(TreatmentTypes.SensorStart, null).Should().OnlyContain(day => PhaseOf(day, 10) == 3);
        ChangeDays(TreatmentTypes.SiteChange, null).Should().OnlyContain(day => PhaseOf(day, 3) == 1);
        ChangeDays(TreatmentTypes.PumpBatteryChange, null).Should().OnlyContain(day => PhaseOf(day, 21) == 8);
    }

    [Fact]
    public void A_persons_site_and_reservoir_still_change_on_the_same_days()
    {
        foreach (var person in DemoArchetypes.All.Where(a => a.HasPump))
        {
            ChangeDays(TreatmentTypes.InsulinChange, person).Should().Equal(
                ChangeDays(TreatmentTypes.SiteChange, person), person.Key);
        }
    }

    private static int PhaseOf(DateTime day, int cycleDays) => (int)(day.Ticks / TimeSpan.TicksPerDay % cycleDays);
}
