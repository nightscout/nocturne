using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Seeding;
using Nocturne.API.Services.SetupHub;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Constants;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Services.Demo.Configuration;
using Nocturne.Services.Demo.Services;
using Xunit;

namespace Nocturne.API.Tests.Services.Seeding;

/// <summary>
/// Tests for the scenario-correlated demo generators backing
/// <see cref="Nocturne.API.Services.Seeding.SampleDataSeeder"/>.
/// </summary>
public class DemoGenerationTests
{
    [Fact]
    public void DayScenarios_AreDeterministicPerDate()
    {
        var date = new DateTime(2026, 3, 17);
        var first = DayScenarios.For(date);

        for (var i = 0; i < 10; i++)
            DayScenarios.For(date).Should().Be(first);
    }

    [Fact]
    public void DayScenarios_NormalIsMostCommonOverAYear()
    {
        var start = new DateTime(2026, 1, 1);
        var counts = Enumerable.Range(0, 365)
            .Select(d => DayScenarios.For(start.AddDays(d)))
            .GroupBy(s => s)
            .ToDictionary(g => g.Key, g => g.Count());

        counts[DayScenario.Normal].Should().BeGreaterThan(
            counts.Where(kv => kv.Key != DayScenario.Normal).Max(kv => kv.Value));
    }

    [Fact]
    public void CoverageSeeds_PinTheCompressionArtifactAndSilenceTheComparisonSensorThroughIt()
    {
        var night = new DateOnly(2026, 3, 17);
        var from = new DateTime(2026, 3, 18, 3, 35, 0, DateTimeKind.Local);
        var steps = Enumerable.Range(0, 13)
            .Select(index =>
            {
                var time = from.AddMinutes(index * 5);
                return new DemoTimeStep
                {
                    Time = time,
                    Utc = time.ToUniversalTime(),
                    Entry = new Entry
                    {
                        Mills = new DateTimeOffset(time).ToUnixTimeMilliseconds(),
                        Date = time,
                        Mgdl = 120,
                        Sgv = 120,
                    },
                    Iob = 0,
                    Cob = 0,
                    EffectiveIsf = 50,
                    EffectiveCarbRatio = 10,
                    Scenario = DayScenario.Normal,
                };
            })
            .ToList();

        var readings = steps.SelectMany(step => DemoCoverageSeeds.CgmReadings(step)).ToList();

        DemoCoverageSeeds.IsCompressionNight(night).Should().BeTrue();
        readings.Where(entry => entry.Device != DemoCoverageSeeds.ComparisonCgmSerial)
            .Select(entry => entry.Sgv)
            .Should().Equal(120, 110, 110, 110, 110, 110, 90, 58, 82, 108, 120, 120, 120);
        var comparison = readings.Should().ContainSingle(
            entry => entry.Device == DemoCoverageSeeds.ComparisonCgmSerial).Subject;
        comparison.Mills.Should().Be(new DateTimeOffset(from.AddMinutes(57)).ToUnixTimeMilliseconds());
        comparison.Sgv.Should().BeInRange(118, 122);

        var nadir = DemoCoverageSeeds.CompressionNadirMills(night, DemoTestClock.Host);
        var detector = new CompressionLowDetectionService(TimeProvider.System, NullLogger<CompressionLowDetectionService>.Instance);
        detector.DetectVShapeCandidates(readings.OrderBy(entry => entry.Mills).ToList())
            .Should().ContainSingle(candidate => candidate.LowestGlucose == DemoCoverageSeeds.CompressionNadirMgdl
                && candidate.RecoveryMinutes == 10
                && candidate.StartMills <= nadir
                && candidate.EndMills >= nadir);
    }

    [Theory]
    [InlineData(2026, 3, 23, 180, false, "Failing", new[] { 14, 3 }, 2)]  // Monday: a false low, generated trace at 180
    [InlineData(2026, 3, 19, 90, true, "Stuck", new[] { 12 }, 1)]        // Thursday: a false high, generated trace at 90
    public void CoverageSeeds_PlantAFailingSensorDayWithFingersticks(
        int year, int month, int day, double real, bool high, string failingPhase, int[] episodes, int alone)
    {
        var date = new DateOnly(year, month, day).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local);
        var error = DemoCoverageSeeds.SensorErrorOn(date)!;
        error.Day.Should().Be(date.DayOfWeek);
        DemoCoverageSeeds.SensorErrorOn(date.AddDays(7)).Should().BeNull("it falls every other week");
        var start = date.Add(error.Start.ToTimeSpan());
        var length = error.Phases.Sum(phase => phase.Minutes);
        var margin = DemoCoverageSeeds.RealLevelRampMinutes / 5 + 1;
        var timeline = Enumerable.Range(-margin, length / 5 + 2 * margin)
            .Select(index =>
            {
                var time = start.AddMinutes(index * 5);
                return new DemoTimeStep
                {
                    Time = time,
                    Utc = time.ToUniversalTime(),
                    Entry = new Entry
                    {
                        Mills = new DateTimeOffset(time).ToUnixTimeMilliseconds(),
                        Date = time,
                        Mgdl = real,
                        Sgv = real,
                    },
                    Iob = 0,
                    Cob = 0,
                    EffectiveIsf = 50,
                    EffectiveCarbRatio = 10,
                    Scenario = DayScenario.Normal,
                };
            })
            .ToList();

        var readings = timeline.SelectMany(step => DemoCoverageSeeds.CgmReadings(step))
            .Where(entry => entry.Device != DemoCoverageSeeds.ComparisonCgmSerial)
            .ToList();
        var sensor = readings.Where(entry => entry.Type != "mbg").ToList();
        bool Flagged(Entry entry) => entry.AdditionalProperties is not null;
        List<Entry> In(DemoCoverageSeeds.SensorErrorPhase phase)
        {
            var from = start.AddMinutes(DemoCoverageSeeds.PhaseStart(error, phase));
            return sensor.Where(entry => entry.Date >= from && entry.Date < from.AddMinutes(phase.Minutes)).ToList();
        }

        sensor.First().Sgv.Should().Be(real);
        sensor.Last().Sgv.Should().Be(real);
        foreach (var phase in error.Phases.Where(p => p.ReadsTrue))
            In(phase).Should().OnlyContain(entry => entry.AdditionalProperties == null);

        var level = error.RealLevel;
        var failing = In(error.Phases.Single(p => p.Name == failingPhase));
        failing.Should().OnlyContain(entry => high ? entry.Sgv >= level + 35 : entry.Sgv <= level - 30,
            "every reading of the failing sensor is false, flagged or not, whatever the generated trace");
        failing.Count(entry => !Flagged(entry)).Should().BePositive("some carry no flag");

        var flagged = sensor.Where(Flagged).ToList();
        flagged.Should().OnlyContain(entry => (string)entry.AdditionalProperties!["quality"] == "Invalid");
        var runs = new List<int>();
        for (var i = 0; i < flagged.Count; i++)
        {
            if (i == 0 || flagged[i].Mills - flagged[i - 1].Mills > ErroneousReadingEpisodes.MergeGapMinutes * 60_000)
                runs.Add(0);
            runs[^1]++;
        }
        runs.Where(n => n >= ErroneousReadingEpisodes.MinInvalidReadings).Should().Equal(episodes);
        runs.Count(n => n < ErroneousReadingEpisodes.MinInvalidReadings).Should().Be(alone);

        var sticks = readings.Where(entry => entry.Type == "mbg").ToList();
        sticks.Should().HaveCount(error.FingerstickMinutes.Length).And.OnlyContain(entry => entry.Mbg == level);
        foreach (var stick in sticks)
        {
            var gap = sensor.Single(entry => entry.Mills == stick.Mills).Sgv!.Value - level;
            (high ? gap : -gap).Should().BeInRange(45, 70, "the finger stick shows how far off the sensor is");
        }
        DemoCoverageSeeds.FingerstickTreatments(readings).Should().HaveCount(error.FingerstickMinutes.Length)
            .And.OnlyContain(treatment => treatment.EventType == "BG Check" && treatment.Glucose == level);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(47)]
    public void CoverageSeeds_FailingSensorDaysShowTheErrorOnlyThroughTheirOwnFingerSticks(int seed)
    {
        var end = new DateTime(2026, 10, 25, 23, 0, 0);
        var generator = new DemoDataGenerator(
            Options.Create(new DemoModeConfiguration { BackfillDays = 14, RandomSeed = seed }),
            DemoTestClock.Host,
            NullLogger<DemoDataGenerator>.Instance,
            NullLoggerFactory.Instance);
        var steps = generator.GenerateHistoricalTimeline(end).ToList();
        var readings = steps.SelectMany(step => DemoCoverageSeeds.CgmReadings(step))
            .Where(entry => entry.Device != DemoCoverageSeeds.ComparisonCgmSerial)
            .ToList();
        var days = steps.Select(step => step.Time.Date).Distinct()
            .Where(day => DemoCoverageSeeds.SensorErrorOn(day) is not null && day < end.Date)
            .ToList();

        days.Should().HaveCount(2, "two weeks hold one false low and one false high");
        DateTime Local(Entry entry) => DemoTestClock.Host.ToLocal(entry.Date!.Value);
        foreach (var day in days)
        {
            var error = DemoCoverageSeeds.SensorErrorOn(day)!;
            var high = error.Phases.Any(p => p.OffsetTo > 0);
            steps.SelectMany(DemoCoverageSeeds.ExtraEntries)
                .Where(e => e.Type == "mbg" && Local(e).Date == day)
                .Select(Local)
                .Should().NotContain(time => DemoCoverageSeeds.IsAnchored(time),
                    "the routine finger sticks keep out of the planted stretch, whose value they don't read");
            foreach (var stick in readings.Where(e => e.Type == "mbg" && Local(e).Date == day))
            {
                var gap = readings.Single(e => e.Type != "mbg" && e.Mills == stick.Mills).Sgv!.Value - stick.Mbg!.Value;
                (high ? gap : -gap).Should().BeGreaterThanOrEqualTo(45, $"the finger stick at {stick.Date} shows the error");
            }
        }
    }

    [Fact]
    public void TheSeeder_DropsARoutineFingerStickFromAPlantedStretch_ForTheHostOnly()
    {
        var day = new DateTime(2026, 10, 19);
        var error = DemoCoverageSeeds.SensorErrorOn(day)!;
        var time = day.Add(error.Start.ToTimeSpan()).AddMinutes(60);
        DemoCoverageSeeds.IsAnchored(time).Should().BeTrue("an hour in, the false low is running");
        var clock = Nocturne.API.Services.Seeding.SeedingClock.Resolve(null, TimeProvider.System);
        DemoTimeStep Step()
        {
            var utc = clock.ToUtc(time);
            var mills = new DateTimeOffset(utc).ToUnixTimeMilliseconds();
            return new DemoTimeStep
            {
                Time = time,
                Utc = utc,
                Entry = new Entry { Type = "sgv", Mills = mills, Date = utc, Mgdl = 120, Sgv = 120 },
                ExtraEntries = [new Entry { Type = "mbg", Device = "routine-meter", Mills = mills, Date = utc, Mbg = 118, Mgdl = 118 }],
                Iob = 0,
                Cob = 0,
                EffectiveIsf = 50,
                EffectiveCarbRatio = 10,
                Scenario = DayScenario.Normal,
            };
        }

        var host = Nocturne.API.Services.Seeding.SampleDataSeeder.RecordsOf(
            Step(), clock, Nocturne.API.Services.Seeding.SampleDataSeeder.ConfigurationFor(5), "demo-service");
        var archetype = Nocturne.API.Services.Seeding.SampleDataSeeder.RecordsOf(
            Step(), clock, Nocturne.API.Services.Seeding.SampleDataSeeder.ConfigurationFor(5, DemoArchetypes.All[0]), "demo-service");

        host.Entries.Should().NotContain(entry => entry.Device == "routine-meter",
            "the routine finger stick reads the generated value, not the planted one");
        archetype.Entries.Should().Contain(entry => entry.Device == "routine-meter",
            "an archetype's readings plant nothing, so its finger sticks stay");
    }

    [Theory]
    [InlineData(9)]
    [InlineData(31)]
    [InlineData(47)]
    [InlineData(50)]
    [InlineData(69)]
    public void CoverageSeeds_CompressionArtifactIsFoundWhateverTheOvernightTrace(int seed)
    {
        var end = new DateTime(2026, 10, 20, 4, 4, 0);
        var generator = new DemoDataGenerator(
            Options.Create(new DemoModeConfiguration { BackfillDays = 14, RandomSeed = seed }),
            DemoTestClock.Host,
            NullLogger<DemoDataGenerator>.Instance,
            NullLoggerFactory.Instance);
        var readings = generator.GenerateHistoricalTimeline(end)
            .SelectMany(step => DemoCoverageSeeds.CgmReadings(step))
            .OrderBy(entry => entry.Mills)
            .ToList();
        var detector = new CompressionLowDetectionService(TimeProvider.System, NullLogger<CompressionLowDetectionService>.Instance);
        var nights = Enumerable.Range(1, 10)
            .Select(daysAgo => DateOnly.FromDateTime(end).AddDays(-daysAgo))
            .Where(DemoCoverageSeeds.IsCompressionNight)
            .ToList();

        nights.Should().HaveCount(4);
        foreach (var night in nights)
        {
            var (windowStart, windowEnd) = TimeZoneHelper.GetOvernightWindow(night, TimeZoneInfo.Local);
            var nadir = DemoCoverageSeeds.CompressionNadirMills(night, DemoTestClock.Host);
            var overnight = readings
                .Where(entry => entry.Mills >= windowStart && entry.Mills <= windowEnd)
                .ToList();

            detector.DetectVShapeCandidates(overnight).Should().Contain(
                candidate => candidate.StartMills <= nadir
                    && candidate.EndMills >= nadir
                    && candidate.LowestGlucose <= DemoCoverageSeeds.CompressionNadirMgdl,
                $"the night of {night} carries the planted compression low");
        }
    }

    [Theory]
    [InlineData(StarterAlertKind.UrgentLow, 54, null)]
    [InlineData(StarterAlertKind.Low, 70, null)]
    [InlineData(StarterAlertKind.High, null, 250)]
    [InlineData(StarterAlertKind.NoReadings, null, null)]
    public void DemoAlertSeeds_EpisodeLevelsAreTheStarterLevels(StarterAlertKind kind, int? below, int? above)
    {
        var seed = DemoAlertSeeds.Defaults.Single(s => s.Kind == kind);

        seed.EpisodeBelow.Should().Be(below);
        seed.EpisodeAbove.Should().Be(above);
    }

    [Fact]
    public void DemoAlertSeeds_NameEveryStarterOnce()
    {
        DemoAlertSeeds.Defaults.Select(s => s.Kind).Should().BeEquivalentTo(Enum.GetValues<StarterAlertKind>());
    }

    [Theory]
    [InlineData(StarterAlertKind.UrgentLow, "Urgent low", "urgent_low", AlertRuleSeverity.Critical, true, true, "Glucose below 54 mg/dL", ">")]
    [InlineData(StarterAlertKind.Low, "Low", "low", AlertRuleSeverity.Warning, false, true, "Glucose below 70 mg/dL", ">")]
    [InlineData(StarterAlertKind.High, "High", "high", AlertRuleSeverity.Warning, false, true, "Glucose above 250 mg/dL", "<")]
    [InlineData(StarterAlertKind.NoReadings, "No readings for 20 minutes", "no_readings", AlertRuleSeverity.Warning, false, false, "No CGM readings for 20 minutes", null)]
    public void DemoRule_IsTheRuleANewTenantGets(
        StarterAlertKind kind, string name, string presetId, AlertRuleSeverity severity,
        bool throughDnd, bool autoResolves, string description, string? resolveOperator)
    {
        var seed = SampleDataSeeder.StarterSeedOf(
            DemoAlertSeeds.Defaults.Single(s => s.Kind == kind), new RuleScopeClassifier(NullLogger<RuleScopeClassifier>.Instance), []);
        var rule = seed.Rule;
        var preset = AlertPresets.Starter(kind);

        rule.StarterKind.Should().Be(kind);
        rule.Preset.Should().Be(presetId).And.Be(preset.Id);
        rule.Rule.Name.Should().Be(name);
        rule.Rule.Description.Should().Be(description);
        rule.Rule.ConditionType.Should().Be(preset.ConditionType);
        ConditionTreeEquality.Same(rule.Rule.ConditionParams, preset.ConditionParams!).Should().BeTrue();
        rule.Rule.Severity.Should().Be(severity);
        rule.Rule.AllowThroughDnd.Should().Be(throughDnd);
        rule.Rule.AutoResolveEnabled.Should().Be(autoResolves);
        (rule.Rule.AutoResolveParams is not null).Should().Be(autoResolves);
        if (resolveOperator is not null)
            System.Text.Json.JsonDocument.Parse(rule.Rule.AutoResolveParams!).RootElement
                .GetProperty("threshold").GetProperty("operator").GetString().Should().Be(resolveOperator);
    }

    [Theory]
    [InlineData(StarterAlertKind.UrgentLow, "Urgent Low")]
    [InlineData(StarterAlertKind.Low, "Low")]
    [InlineData(StarterAlertKind.High, "High")]
    [InlineData(StarterAlertKind.NoReadings, "Signal Loss")]
    public void DemoRule_IsFoundByTheNameAnOlderSeedGaveIt(StarterAlertKind kind, string oldName)
    {
        var seed = SampleDataSeeder.StarterSeedOf(
            DemoAlertSeeds.Defaults.Single(s => s.Kind == kind), new RuleScopeClassifier(NullLogger<RuleScopeClassifier>.Instance), []);

        seed.LegacyNames.Should().Equal(oldName);
    }

    [Theory]
    [InlineData(StarterAlertKind.UrgentLow, NotificationUrgency.Urgent)]
    [InlineData(StarterAlertKind.Low, NotificationUrgency.Warn)]
    [InlineData(StarterAlertKind.High, NotificationUrgency.Warn)]
    [InlineData(StarterAlertKind.NoReadings, NotificationUrgency.Warn)]
    public void AlarmNotification_IsUrgentOnlyForAnUrgentLow(StarterAlertKind kind, NotificationUrgency urgency) =>
        SampleDataSeeder.AlarmUrgencyOf(kind).Should().Be(urgency);

    [Fact]
    public void DemoRule_LevelsMatchTheSetupHubDefaults()
    {
        foreach (var seed in DemoAlertSeeds.Defaults.Where(s => s.EpisodeBelow is not null || s.EpisodeAbove is not null))
        {
            var level = (decimal)(seed.EpisodeBelow ?? seed.EpisodeAbove)!.Value;
            StarterAlertRules.Of(seed.Kind).DefaultMgdl.Should().Be(level);
        }
    }

    [Fact]
    public void EpisodeTracker_EmitsEpisodeForSustainedLow()
    {
        var tracker = new DemoAlertSeeds.GlucoseEpisodeTracker(DemoAlertSeeds.Defaults);
        var t = new DateTime(2026, 3, 17, 2, 0, 0, DateTimeKind.Utc);

        // 30 minutes in range, 30 minutes below 70, back in range.
        for (var i = 0; i < 6; i++) tracker.Observe(t.AddMinutes(i * 5), 110);
        for (var i = 6; i < 12; i++) tracker.Observe(t.AddMinutes(i * 5), 62);
        for (var i = 12; i < 15; i++) tracker.Observe(t.AddMinutes(i * 5), 95);
        tracker.Flush();

        tracker.Episodes.Should().ContainSingle(e => e.Kind == StarterAlertKind.Low);
        var episode = tracker.Episodes.Single(e => e.Kind == StarterAlertKind.Low);
        (episode.EndUtc - episode.StartUtc).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMinutes(15));
    }

    [Fact]
    public void EpisodeTracker_IgnoresBriefDips()
    {
        var tracker = new DemoAlertSeeds.GlucoseEpisodeTracker(DemoAlertSeeds.Defaults);
        var t = new DateTime(2026, 3, 17, 2, 0, 0, DateTimeKind.Utc);

        tracker.Observe(t, 110);
        tracker.Observe(t.AddMinutes(5), 65); // one stray reading
        tracker.Observe(t.AddMinutes(10), 100);
        tracker.Flush();

        tracker.Episodes.Should().BeEmpty();
    }

    [Fact]
    public void EpisodeTracker_FlushClosesOpenEpisode()
    {
        var tracker = new DemoAlertSeeds.GlucoseEpisodeTracker(DemoAlertSeeds.Defaults);
        var t = new DateTime(2026, 3, 17, 2, 0, 0, DateTimeKind.Utc);

        for (var i = 0; i < 6; i++) tracker.Observe(t.AddMinutes(i * 5), 280);
        tracker.Flush();

        tracker.Episodes.Should().ContainSingle(e => e.Kind == StarterAlertKind.High);
    }

    private static DemoAlertSeeds.GlucoseEpisodeTracker TrackerFed(DateTime start, params double[] readings)
    {
        var tracker = new DemoAlertSeeds.GlucoseEpisodeTracker(DemoAlertSeeds.Defaults);
        for (var i = 0; i < readings.Length; i++)
            tracker.Observe(start.AddMinutes(i * 5), readings[i]);
        tracker.Flush();
        return tracker;
    }

    private static readonly DateTime EpisodeStart = new(2026, 3, 17, 2, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void EpisodeTracker_TheStarterPresetsSupersedeLowWithUrgentLow()
    {
        AlertPresets.Supersedes(
            AlertPresets.Starter(StarterAlertKind.UrgentLow).Id,
            AlertPresets.Starter(StarterAlertKind.Low).Id).Should().BeTrue();
    }

    private static (DemoAlertSeeds.GlucoseEpisode Low, DemoAlertSeeds.GlucoseEpisode Urgent) LowAndUrgent(
        DemoAlertSeeds.GlucoseEpisodeTracker tracker) =>
        (tracker.Episodes.Single(e => e.Kind == StarterAlertKind.Low),
         tracker.Episodes.Single(e => e.Kind == StarterAlertKind.UrgentLow));

    [Fact]
    public void EpisodeTracker_AGradualDipThatRecoversThroughTheLowBandReleasesLowWhenUrgentLowCloses()
    {
        var (low, urgent) = LowAndUrgent(TrackerFed(EpisodeStart, 110, 65, 62, 60, 50, 48, 45, 50, 62, 75, 100));

        urgent.StartUtc.Should().Be(EpisodeStart.AddMinutes(20));
        urgent.EndUtc.Should().Be(EpisodeStart.AddMinutes(40));
        low.OpenedSilent.Should().BeFalse();
        low.NotifiedAtUtc.Should().Be(low.StartUtc);
        low.SilencedAtClose.Should().BeNull("Urgent low closed first, which released the silence");
        urgent.OpenedSilent.Should().BeFalse();
        urgent.SilencedAtClose.Should().BeNull();
    }

    [Fact]
    public void EpisodeTracker_LowClosingWithUrgentLowStaysSilentFromUrgentLowsOpening()
    {
        var (low, urgent) = LowAndUrgent(TrackerFed(EpisodeStart, 110, 65, 62, 60, 50, 48, 45, 50, 100));

        low.EndUtc.Should().Be(urgent.EndUtc);
        low.OpenedSilent.Should().BeFalse();
        low.NotifiedAtUtc.Should().Be(low.StartUtc);
        low.SilencedAtClose.Should().Be(urgent.StartUtc);
    }

    [Fact]
    public void EpisodeTracker_AStraightDropAndRiseOpensLowSilentAndNeverNotifies()
    {
        var (low, urgent) = LowAndUrgent(TrackerFed(EpisodeStart, 110, 45, 40, 42, 50, 100));

        urgent.StartUtc.Should().Be(low.StartUtc);
        low.OpenedSilent.Should().BeTrue();
        low.NotifiedAtUtc.Should().BeNull();
        low.SilencedAtClose.Should().Be(low.StartUtc);
        urgent.NotifiedAtUtc.Should().Be(urgent.StartUtc);
        urgent.SilencedAtClose.Should().BeNull();
    }

    [Fact]
    public void EpisodeTracker_ASilentLowThatRecoversSlowlyIsNotifiedWhenUrgentLowCloses()
    {
        var (low, urgent) = LowAndUrgent(TrackerFed(EpisodeStart, 110, 45, 40, 42, 50, 62, 75, 100));

        low.OpenedSilent.Should().BeTrue();
        low.FirstReleaseUtc.Should().Be(urgent.EndUtc);
        low.NotifiedAtUtc.Should().Be(urgent.EndUtc);
        low.SilencedAtClose.Should().BeNull();
    }

    [Fact]
    public void EpisodeTracker_LowKeepsTheSilenceOfTheUrgentLowOpenWhenItCloses()
    {
        var tracker = TrackerFed(EpisodeStart, 110, 65, 62, 50, 45, 48, 62, 60, 50, 45, 48, 75, 100);

        var low = tracker.Episodes.Single(e => e.Kind == StarterAlertKind.Low);
        var urgentLows = tracker.Episodes.Where(e => e.Kind == StarterAlertKind.UrgentLow).OrderBy(e => e.StartUtc).ToList();
        urgentLows.Should().HaveCount(2);
        low.SilencedAtClose.Should().Be(urgentLows[1].StartUtc);
    }

    [Fact]
    public void EpisodeTracker_ADipAbove54IsAnUnsilencedLow()
    {
        var tracker = TrackerFed(EpisodeStart, 110, 65, 60, 58, 56, 75, 100);

        var low = tracker.Episodes.Should().ContainSingle().Subject;
        low.Kind.Should().Be(StarterAlertKind.Low);
        low.OpenedSilent.Should().BeFalse();
        low.SilencedAtClose.Should().BeNull();
        low.NotifiedAtUtc.Should().Be(low.StartUtc);
    }

    [Fact]
    public void EpisodeTracker_AnUrgentLowThatIsTooShortSilencesNothing()
    {
        var tracker = TrackerFed(EpisodeStart, 110, 65, 62, 50, 62, 60, 75, 100);

        tracker.Episodes.Should().ContainSingle(e => e.Kind == StarterAlertKind.Low)
            .Which.SilencedAtClose.Should().BeNull();
        tracker.Episodes.Should().NotContain(e => e.Kind == StarterAlertKind.UrgentLow);
    }

    [Fact]
    public void EpisodeTracker_AnUrgentLowThatIsTooShortSilencesNothingWhateverTheRuleOrder()
    {
        var tracker = new DemoAlertSeeds.GlucoseEpisodeTracker(DemoAlertSeeds.Defaults.Reverse().ToList());
        double[] readings = [110, 65, 62, 50, 48, 100];
        for (var i = 0; i < readings.Length; i++)
            tracker.Observe(EpisodeStart.AddMinutes(i * 5), readings[i]);
        tracker.Flush();

        tracker.Episodes.Should().NotContain(e => e.Kind == StarterAlertKind.UrgentLow);
        tracker.Episodes.Single(e => e.Kind == StarterAlertKind.Low).SilencedAtClose.Should().BeNull();
    }

    private static DemoAlertSeeds.GlucoseEpisode Episode(
        DateTime start, int minutes, bool openedSilent = false, DateTime? silencedAtClose = null,
        DateTime? firstRelease = null, StarterAlertKind kind = StarterAlertKind.Low) =>
        new(kind, start, start.AddMinutes(minutes), openedSilent, silencedAtClose, firstRelease);

    [Fact]
    public void Episode_AcknowledgementFollowsItsNotificationAndEndsWithTheEpisode()
    {
        var acknowledged = 0;
        for (var i = 0; i < 300; i++)
        {
            var start = EpisodeStart.AddHours(i);
            var notified = Episode(start, 40);
            var silentReleased = Episode(start, 40, openedSilent: true, firstRelease: start.AddMinutes(38));
            var silentClosed = Episode(start, 40, openedSilent: true, silencedAtClose: start);

            silentClosed.AcknowledgedAtUtc.Should().BeNull("no alarm reached anyone");
            if (notified.AcknowledgedAtUtc is { } at)
            {
                acknowledged++;
                at.Should().BeAfter(notified.NotifiedAtUtc!.Value).And.BeOnOrBefore(notified.EndUtc);
            }
            if (silentReleased.AcknowledgedAtUtc is { } released)
                released.Should().BeAfter(silentReleased.FirstReleaseUtc!.Value).And.BeOnOrBefore(silentReleased.EndUtc);
        }
        acknowledged.Should().BeInRange(150, 250);
    }

    [Fact]
    public void SeededExcursion_HoldsTheSilenceItClosedWithAndIsAcknowledgedOnlyAfterANotification()
    {
        var start = EpisodeStart;
        var silentToTheEnd = SampleDataSeeder.ExcursionOf(
            Episode(start, 30, openedSilent: true, silencedAtClose: start), Guid.NewGuid(), Guid.NewGuid());
        var released = SampleDataSeeder.ExcursionOf(
            Episode(start, 30, openedSilent: true, firstRelease: start.AddMinutes(20)), Guid.NewGuid(), Guid.NewGuid());

        silentToTheEnd.SilencedAt.Should().Be(start);
        silentToTheEnd.AcknowledgedAt.Should().BeNull();
        silentToTheEnd.AcknowledgedBy.Should().BeNull();
        released.SilencedAt.Should().BeNull();

        var acknowledged = Enumerable.Range(0, 50)
            .Select(i => SampleDataSeeder.ExcursionOf(Episode(start.AddHours(i), 30), Guid.NewGuid(), Guid.NewGuid()))
            .ToList();
        acknowledged.Where(e => e.AcknowledgedAt != null).Should().NotBeEmpty().And.OnlyContain(e => e.AcknowledgedBy == "demo");
        acknowledged.Where(e => e.AcknowledgedAt == null).Should().NotBeEmpty().And.OnlyContain(e => e.AcknowledgedBy == null);
        var instance = released.Instances.Should().ContainSingle().Subject;
        instance.Status.Should().Be("resolved");
        instance.ResolutionReason.Should().Be("hysteresis");
        instance.TriggeredAt.Should().Be(released.StartedAt);
        instance.ResolvedAt.Should().Be(released.EndedAt);
    }

    [Fact]
    public void SeededNotifications_AreTheNewestNotificationTimesAndSkipEpisodesNeverNotified()
    {
        var episodes = new List<DemoAlertSeeds.GlucoseEpisode>();
        for (var i = 0; i < 3; i++)
            episodes.Add(Episode(EpisodeStart.AddHours(i * 3), 40));
        var silentNever = Episode(EpisodeStart.AddHours(100), 40, openedSilent: true, silencedAtClose: EpisodeStart.AddHours(100));
        var silentReleased = Episode(
            EpisodeStart.AddHours(50), 40, openedSilent: true, firstRelease: EpisodeStart.AddHours(50).AddMinutes(30));
        episodes.Add(silentNever);
        episodes.Add(silentReleased);

        var notifications = SampleDataSeeder.AlarmNotificationsOf(episodes, "user");

        var expected = episodes
            .Where(e => e.NotifiedAtUtc.HasValue)
            .Select(e => e.NotifiedAtUtc!.Value)
            .OrderByDescending(t => t)
            .Take(SampleDataSeeder.MaxAlarmNotifications);
        notifications.Select(n => n.CreatedAt).Should().Equal(expected);
        notifications.Should().NotContain(n => n.CreatedAt == silentNever.StartUtc);
        notifications.Should().Contain(n => n.CreatedAt == silentReleased.FirstReleaseUtc);
        notifications.Where(n => n.ReadAt.HasValue).Should().OnlyContain(n => n.ReadAt > n.CreatedAt);
        notifications.Should().OnlyContain(n => n.Icon == "bell" && n.Subtitle == "alert_resolved_after_subtitle" && n.Metadata!["resolvedAfterMinutes"].Equals(40));
    }

    [Fact]
    public void SeededNotifications_AreCappedToTheNewestNotificationTimes()
    {
        var episodes = Enumerable.Range(0, 10)
            .Select(i => Episode(EpisodeStart.AddHours(i * 3), 40))
            .ToList();

        var notifications = SampleDataSeeder.AlarmNotificationsOf(episodes, "user");

        notifications.Select(n => n.CreatedAt).Should().Equal(
            episodes.Select(e => e.StartUtc).OrderByDescending(t => t).Take(SampleDataSeeder.MaxAlarmNotifications));
    }

    [Fact]
    public void DeviceLifecycle_EveryTriggerEventTypeDecomposesToADeviceEvent()
    {
        // The dashboard age pills only work if the decomposer recognizes the
        // seeded treatment EventTypes.
        foreach (var spec in DemoDeviceLifecycle.TrackerSpecsFor(null))
            TreatmentTypeMaps.DeviceEventTypeMap.Should().ContainKey(spec.TriggerEventType);
    }

    [Fact]
    public void DeviceLifecycle_ScheduleIsDeterministicChronologicalAndCoversAllKinds()
    {
        var now = new DateTime(2026, 3, 17, 23, 0, 0);
        var schedule = DemoDeviceLifecycle.GenerateSchedule(now, 30, DemoTestClock.Host);

        schedule.Should().BeEquivalentTo(
            DemoDeviceLifecycle.GenerateSchedule(now, 30, DemoTestClock.Host),
            o => o.WithStrictOrdering());
        schedule.Should().BeInAscendingOrder(e => e.TimestampUtc);
        foreach (var spec in DemoDeviceLifecycle.TrackerSpecsFor(null))
        {
            schedule.Should().Contain(e => e.EventType == spec.TriggerEventType,
                $"a 30-day window must contain at least one {spec.Name} change");
        }
    }

    [Fact]
    public void HealthGenerator_ActivityIsDeterministicAndPlausible()
    {
        var day = new DateTime(2026, 3, 17);
        var (heartRates, steps) = DemoHealthDataGenerator.GenerateDailyActivity(day, "dev-sample", DemoTestClock.Host);

        var (heartRates2, steps2) = DemoHealthDataGenerator.GenerateDailyActivity(day, "dev-sample", DemoTestClock.Host);
        heartRates.Select(h => (h.Timestamp, h.Bpm))
            .Should().BeEquivalentTo(heartRates2.Select(h => (h.Timestamp, h.Bpm)));
        steps.Select(s => (s.Timestamp, s.Metric))
            .Should().BeEquivalentTo(steps2.Select(s => (s.Timestamp, s.Metric)));

        heartRates.Should().HaveCount(288); // 5-minute cadence
        heartRates.Should().OnlyContain(h => h.Bpm >= 40 && h.Bpm <= 200);
        heartRates.Should().OnlyContain(h => h.SyncIdentifier!.StartsWith("dev-sample:hr:"));
        steps.Should().OnlyContain(s => s.Metric > 0 && s.Metric < 10_000);
        steps.Sum(s => s.Metric).Should().BeInRange(1_000, 40_000);
    }

    [Fact]
    public void HealthGenerator_ExerciseDayOutStepsSickDay()
    {
        // Scan a fixed year for one date of each scenario, then compare totals.
        var start = new DateTime(2026, 1, 1);
        var dates = Enumerable.Range(0, 365).Select(d => start.AddDays(d)).ToList();
        var exerciseDay = dates.First(d => DayScenarios.For(d) == DayScenario.Exercise);
        var sickDay = dates.First(d => DayScenarios.For(d) == DayScenario.SickDay);

        var exerciseSteps = DemoHealthDataGenerator
            .GenerateDailyActivity(exerciseDay, "dev-sample", DemoTestClock.Host).StepCounts.Sum(s => s.Metric);
        var sickSteps = DemoHealthDataGenerator
            .GenerateDailyActivity(sickDay, "dev-sample", DemoTestClock.Host).StepCounts.Sum(s => s.Metric);

        exerciseSteps.Should().BeGreaterThan(sickSteps * 3);
    }

    [Fact]
    public void HealthGenerator_SleepSessionIsInternallyConsistent()
    {
        var morning = new DateTime(2026, 3, 17);
        var session = DemoHealthDataGenerator.GenerateSleepSession(morning, "dev-sample", DemoTestClock.Host);

        session.EndTime.Should().BeAfter(session.StartTime);
        session.TotalSleepMs.Should().Be(
            session.DeepSleepMs + session.LightSleepMs + session.RemSleepMs);
        (session.TotalSleepMs + session.TotalAwakeMs).Should().Be(session.DurationMs);
        session.Efficiency.Should().BeInRange(0, 100);
        session.Stages.Should().BeInAscendingOrder(s => s.StartTime);
        session.OriginalId.Should().Be($"dev-sample:sleep:{session.StartTime:yyyy-MM-dd}");

        // Deterministic per night.
        DemoHealthDataGenerator.GenerateSleepSession(morning, "dev-sample", DemoTestClock.Host)
            .DurationMs.Should().Be(session.DurationMs);
    }

    [Fact]
    public void HealthGenerator_PoorSleepNightIsWorseThanNormalNight()
    {
        var start = new DateTime(2026, 1, 1);
        var dates = Enumerable.Range(0, 365).Select(d => start.AddDays(d)).ToList();
        var poorNights = dates.Where(d => DayScenarios.For(d) == DayScenario.PoorSleep).Take(5);
        var normalNights = dates.Where(d => DayScenarios.For(d) == DayScenario.Normal).Take(5);

        var poorAvg = poorNights.Average(d =>
            DemoHealthDataGenerator.GenerateSleepSession(d, "dev-sample", DemoTestClock.Host).Efficiency!.Value);
        var normalAvg = normalNights.Average(d =>
            DemoHealthDataGenerator.GenerateSleepSession(d, "dev-sample", DemoTestClock.Host).Efficiency!.Value);

        poorAvg.Should().BeLessThan(normalAvg);
    }
}
