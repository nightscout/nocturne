using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Seeding;
using Nocturne.Services.Demo.Services;
using Xunit;

namespace Nocturne.API.Tests.Services.Seeding;

/// <summary>
/// The demo host's generated history, which no archetype may change: the host is the person a dev
/// seed and the demo show with no archetype, and the live feed continues from this history. Each
/// digest pins what a seed with no archetype generates, so a change made for an archetype that
/// reaches the host shows here. A deliberate change to the host's own model takes new digests.
/// </summary>
public class DemoHostTimelineTests
{
    private static readonly FakeTimeProvider Time = new(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));

    private static readonly DemoClock Sydney = new(Time, TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney"));

    private static readonly DateTime End = new(2026, 10, 20, 8, 0, 0, DateTimeKind.Utc);

    private static List<DemoTimeStep> Timeline() => new DemoDataGenerator(
            Options.Create(SampleDataSeeder.ConfigurationFor(5)),
            Sydney,
            NullLogger<DemoDataGenerator>.Instance,
            NullLoggerFactory.Instance)
        .GenerateHistoricalTimeline(End)
        .ToList();

    [Fact]
    public void The_host_timeline_of_a_seed_is_the_pinned_one()
    {
        var text = new StringBuilder();
        foreach (var step in Timeline())
        {
            text.Append(CultureInfo.InvariantCulture, $"{step.Entry.Mills}|{step.Entry.Sgv}|{step.Entry.Direction}|{step.Loop}|{step.Scenario};");
            foreach (var treatment in step.Treatments)
            {
                text.Append(CultureInfo.InvariantCulture,
                    $"{treatment.EventType}|{treatment.Mills}|{treatment.Insulin}|{treatment.Carbs}|{treatment.Rate};");
            }
        }

        Digest(text).Should().Be("5B842024520BB0CE51919033031ECC3BFC2F3F422D9D16D4DAA9842BAB094BC5");
    }

    [Fact]
    public void The_host_records_of_a_seed_are_the_pinned_ones()
    {
        var config = SampleDataSeeder.ConfigurationFor(5);
        var clock = SeedingClock.Resolve("Australia/Sydney", Time);
        var text = new StringBuilder();
        foreach (var step in Timeline())
        {
            var records = SampleDataSeeder.RecordsOf(step, clock, config, "demo-service");
            foreach (var entry in records.Entries)
                text.Append(CultureInfo.InvariantCulture, $"{entry.Id}|{entry.Type}|{entry.Device}|{entry.Mills}|{entry.Sgv}|{entry.DataSource};");
            foreach (var treatment in records.Treatments)
                text.Append(CultureInfo.InvariantCulture, $"{treatment.EventType}|{treatment.Mills}|{treatment.DataSource};");
            if (records.Status is { } status)
            {
                text.Append(CultureInfo.InvariantCulture,
                    $"{status.Id}|{status.Mills}|{status.Pump?.Reservoir}|{status.Pump?.Battery?.Percent}|{status.OpenAps?.Suggested?.Bg};");
            }
        }

        Digest(text).Should().Be("626CAB948638EB7AEE9290F5A11F7CB53E91A234CD1A5B22C4B09D94321EFF71");
    }

    [Fact]
    public void The_host_days_are_the_pinned_ones()
    {
        var text = new StringBuilder();
        var first = new DateTime(2026, 6, 1);
        for (var d = 0; d < 120; d++)
            text.Append(CultureInfo.InvariantCulture, $"{DayScenarios.For(first.AddDays(d))};");

        for (var d = 0; d < 8; d++)
        {
            var day = first.AddDays(d);
            var (heartRates, steps) = DemoHealthDataGenerator.GenerateDailyActivity(day, "demo-service", Sydney);
            var (workoutStart, workoutEnd) = DemoHealthDataGenerator.WorkoutWindowFor(day);
            text.Append(CultureInfo.InvariantCulture, $"{workoutStart:o}|{workoutEnd:o};");
            foreach (var heartRate in heartRates)
                text.Append(CultureInfo.InvariantCulture, $"{heartRate.Timestamp:o}|{heartRate.Bpm};");
            foreach (var step in steps)
                text.Append(CultureInfo.InvariantCulture, $"{step.Timestamp:o}|{step.Metric};");

            var sleep = DemoHealthDataGenerator.GenerateSleepSession(day, "demo-service", Sydney);
            text.Append(CultureInfo.InvariantCulture,
                $"{sleep.StartTime:o}|{sleep.EndTime:o}|{sleep.DeepSleepMs}|{sleep.LightSleepMs}|{sleep.RemSleepMs}|{sleep.AvgHeartRate};");
        }

        foreach (var change in DemoDeviceLifecycle.GenerateSchedule(End, 30, Sydney))
            text.Append(CultureInfo.InvariantCulture, $"{change.EventType}|{change.TimestampUtc:o};");
        foreach (var span in DemoLifestyleSeeds.BuildSpans(End.Date, 30, End))
            text.Append(CultureInfo.InvariantCulture, $"{span.Category}|{span.State}|{span.StartLocal:o}|{span.EndLocal:o};");
        foreach (var interruption in Enumerable.Range(0, 10).SelectMany(d => DemoLoopInterruptions.On(End.Date.AddDays(-d), End)))
            text.Append(CultureInfo.InvariantCulture, $"{interruption.State}|{interruption.Start:o}|{interruption.End:o};");

        Digest(text).Should().Be("A2867F0C5C4FF0CAAF4AFE4160A3D875262366555494169D439F67DCD94F91E6");
    }

    [Fact]
    public void The_hosts_insulin_and_carbs_on_board_keep_acting_past_each_local_midnight()
    {
        var steps = Timeline();
        var midnights = steps.Zip(steps.Skip(1))
            .Where(pair => pair.Second.Time.TimeOfDay == TimeSpan.Zero && pair.First.Time.Date < pair.Second.Time.Date)
            .ToList();

        midnights.Should().HaveCount(5);
        midnights.Should().Contain(pair => pair.First.Iob > 0.5, "a late-evening bolus is still on board at 23:55");
        midnights.Should().Contain(pair => pair.First.Cob > 1, "a late snack is still being absorbed at 23:55");
        foreach (var (before, after) in midnights)
        {
            after.Iob.Should().BeGreaterThanOrEqualTo(before.Iob * 0.85 - 0.05, $"at {after.Time:u}");
            after.Cob.Should().BeGreaterThanOrEqualTo(before.Cob * 0.7 - 1, $"at {after.Time:u}");
        }
    }

    private static string Digest(StringBuilder text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
}
