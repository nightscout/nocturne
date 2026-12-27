using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Tests.Reports;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Goals;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using static Nocturne.API.Tests.Services.Identity.TenantOverviewTestKit;

namespace Nocturne.API.Tests.Services.Identity;

[Trait("Category", "Unit")]
public class TenantOverviewPersonTests : TenantOverviewDatabases
{
    private static readonly DateTime Now = new(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

    private static readonly List<string> Reader = [Scope.GlucoseRead];
    private static readonly List<string> TreatmentReader = [Scope.GlucoseRead, Scope.TreatmentsRead];

    [Fact]
    public async Task A_tenant_the_subject_is_not_a_member_of_is_not_found_and_nothing_of_it_is_read()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "mine", Reader);
        var strangers = SeedMembership(options, Guid.NewGuid(), "strangers", Reader);
        var harness = new Harness(options);

        var person = await harness.Service.GetPersonAsync(
            subjectId, strangers, OverviewRuleSet.All);

        person.Should().BeNull();
        harness.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unknown_tenant_is_not_found_like_a_stranger_tenant()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "mine", Reader);
        var harness = new Harness(options);

        var person = await harness.Service.GetPersonAsync(
            subjectId, Guid.NewGuid(), OverviewRuleSet.All);

        person.Should().BeNull();
        harness.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_membership_without_glucose_read_is_not_found_and_nothing_of_it_is_read()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "no-glucose", [Scope.TreatmentsRead]);
        var harness = new Harness(options);

        var person = await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All);

        person.Should().BeNull();
        harness.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_with_no_subject_is_not_found_and_nothing_is_read()
    {
        var options = NewOptions();
        var tenantId = SeedMembership(options, Guid.NewGuid(), "someone-else", Reader);
        var harness = new Harness(options);

        var person = await harness.Service.GetPersonAsync(
            null, tenantId, OverviewRuleSet.All);

        person.Should().BeNull();
        harness.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task The_person_is_the_item_the_overview_builds_for_the_tenant()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", TreatmentReader);
        var harness = new Harness(options);
        var latest = new SensorGlucose { Mgdl = 55, Timestamp = Now.AddMinutes(-1) };
        harness.Data[tenantId] = new TenantData
        {
            Latest = latest,
            Recent = [latest, .. Minutely(Now.AddHours(-3), Now.AddMinutes(-2))],
        };

        harness.Rules.Reasons[tenantId] = [RuleReason(NotificationUrgency.Warn, null)];

        var person = await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All);
        harness.Reads.Should().Contain((tenantId, "scope"));
        var overview = await harness.Service.GetOverviewAsync(
            subjectId, OverviewRuleSet.All, PeopleQuery.Empty);

        person!.Person.Should().BeEquivalentTo(overview.Tenants.Single());
        person.Person.Status.Should().Be(GlucoseStatus.Low);
        person.Person.Attention.Should().ContainSingle(a => a.Kind == TenantOverviewAttentionKind.FlagRule)
            .Which.Should().Be(harness.Rules.Reasons[tenantId][0], "the panel states the rule reason the roster flags the person by");
        harness.Rules.FinishedAfter.Should().NotBeNull("the person read starts the background reads it found missing");
    }

    [Fact]
    public async Task The_rules_are_judged_on_the_one_on_board_read_the_person_shows()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", TreatmentReader);
        var harness = new Harness(options)
        {
            OnBoard = new IobCobReading(
                new IobResult { Iob = 1.2349, ReportedByDevice = true },
                new CobResult { Cob = 12.5, ReportedByDevice = true },
                new IobCobInputs([], [], [], PumpSuspensions.None)),
        };

        var person = await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All);

        person!.Person.Therapy.Should().Be(new TenantOverviewTherapy(1.23, true, 12, true));
        harness.Rules.Judged.Should().ContainSingle().Which.OnBoard.Should().Be(new OnBoardFigures(1.23, 12));
        harness.OnBoardReads.Should().Be(1, "judging reads nothing again");
    }

    [Fact]
    public async Task A_total_with_nothing_behind_it_is_passed_to_the_rules_as_not_known()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", TreatmentReader);
        var harness = new Harness(options);

        var person = await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All);

        person!.Person.Therapy.Should().Be(new TenantOverviewTherapy(0, false, 0, false));
        harness.Rules.Judged.Should().ContainSingle().Which.OnBoard.Should().Be(new OnBoardFigures(null, null));
    }

    [Fact]
    public async Task The_rules_are_judged_on_the_rate_the_current_status_report_gives_even_when_the_reading_before_is_a_hidden_copy()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", Reader);
        var harness = new Harness(options);
        var latest = new SensorGlucose { Id = Guid.CreateVersion7(), Mgdl = 215, Timestamp = Now.AddMinutes(-1) };
        var hiddenCopy = new SensorGlucose { Id = Guid.CreateVersion7(), Mgdl = 200, Timestamp = Now.AddMinutes(-6) };
        harness.Data[tenantId] = new TenantData { Latest = latest, Recent = [latest], Predecessor = hiddenCopy };

        await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All);
        var report = await CurrentStatusGlucoseRateTests.RunAsync(latest, hiddenCopy);

        harness.Rules.RateJudged[tenantId].Should().Be(3m, "15 mg/dL in five minutes");
        report.Rows.Single()[CurrentStatusDataset.GlucoseRate].Should().Be((double?)harness.Rules.RateJudged[tenantId]);
    }

    [Fact]
    public async Task A_latest_reading_older_than_the_trend_gap_makes_no_predecessor_read_and_is_judged_with_no_rate()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", Reader);
        var harness = new Harness(options);
        var latest = new SensorGlucose { Id = Guid.CreateVersion7(), Mgdl = 215, Timestamp = Now - ReadingTrend.MaxGap - TimeSpan.FromSeconds(1) };
        var before = new SensorGlucose { Id = Guid.CreateVersion7(), Mgdl = 200, Timestamp = latest.Timestamp.AddMinutes(-5) };
        harness.Data[tenantId] = new TenantData { Latest = latest, Recent = [latest], Predecessor = before };

        await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All);

        harness.PredecessorReads.Should().Be(0);
        harness.Rules.RateJudged[tenantId].Should().BeNull();
    }

    [Fact]
    public async Task A_person_with_no_reading_is_judged_with_no_rate()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", Reader);
        var harness = new Harness(options);

        await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All);

        harness.Rules.RateJudged[tenantId].Should().BeNull();
    }

    [Fact]
    public async Task A_caller_without_treatments_read_gets_no_on_board_read_and_the_rules_get_none()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", Reader);
        var harness = new Harness(options);

        var person = await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All);

        person!.Person.Therapy.Should().BeNull();
        harness.Rules.Judged.Should().ContainSingle().Which.OnBoard.Should().BeNull();
        harness.OnBoardReads.Should().Be(0);
    }

    [Fact]
    public async Task A_person_read_that_leaves_the_callers_rules_out_never_loads_them()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", Reader);
        var harness = new Harness(options);
        harness.Rules.Reasons[tenantId] = [RuleReason(NotificationUrgency.Hazard, null)];

        var person = await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.Fixed);

        harness.Rules.Begun.Should().Be(0);
        person!.Person.Attention.Should().NotContain(a => a.Kind == TenantOverviewAttentionKind.FlagRule);
    }

    [Fact]
    public async Task Readings_cover_the_whole_day_at_a_minute_cadence_oldest_first_one_per_bucket()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", Reader);
        var harness = new Harness(options);
        var minutely = Minutely(Now.AddHours(-24), Now);
        minutely.Should().HaveCount(1440);
        harness.Data[tenantId] = new TenantData { Window = minutely };

        var person = (await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All))!;

        var timestamps = person.Readings.Select(r => r.Timestamp).ToList();
        timestamps.Should().BeInAscendingOrder();
        timestamps.Select(t => t.Ticks / TimeSpan.FromMinutes(5).Ticks)
            .Should().OnlyHaveUniqueItems();
        timestamps.First().Should().BeBefore(person.From.AddMinutes(5));
        timestamps.Last().Should().BeOnOrAfter(Now.AddMinutes(-5));
        timestamps.Should().HaveCountGreaterThanOrEqualTo(288);
        person.To.Should().Be(Now);
        person.From.Should().Be(Now.AddHours(-24));
        harness.Bounds.Should().Contain(("window", Now.AddHours(-24), Now));
    }

    [Fact]
    public async Task Entries_are_null_without_the_treatments_scope_and_never_fetched()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", Reader);
        var harness = new Harness(options);
        harness.Data[tenantId] = new TenantData
        {
            Boluses = [Bolus(Now.AddMinutes(-5), 2)],
            Intakes = [Intake(Now.AddMinutes(-6), 30)],
        };

        var person = (await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All))!;

        person.Entries.Should().BeNull();
        harness.Reads.Should().NotContain(r => r.Kind == "boluses" || r.Kind == "intakes");
    }

    [Fact]
    public async Task Entries_are_newest_first_and_capped_at_ten_across_both_kinds()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", TreatmentReader);
        var harness = new Harness(options);
        harness.Data[tenantId] = new TenantData
        {
            Boluses = Enumerable.Range(0, 8).Select(i => Bolus(Now.AddMinutes(-10 * i - 1), 1 + i)).ToList(),
            Intakes = Enumerable.Range(0, 8).Select(i => Intake(Now.AddMinutes(-10 * i - 6), 10 + i)).ToList(),
        };

        var person = (await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All))!;

        var entries = person.Entries!;
        entries.Should().HaveCount(10);
        entries.Select(e => e.Timestamp).Should().BeInDescendingOrder();
        entries.Select(e => e.Timestamp).Should().Equal(
            Enumerable.Range(0, 5).SelectMany(i => new[] { Now.AddMinutes(-10 * i - 1), Now.AddMinutes(-10 * i - 6) }));
        entries.Where(e => e.Kind == TenantPersonEntryKind.Bolus).Should()
            .OnlyContain(e => e.Units != null && e.Grams == null);
        entries.Where(e => e.Kind == TenantPersonEntryKind.Carbs).Should()
            .OnlyContain(e => e.Grams != null && e.Units == null);
        entries[0].Should().Be(new TenantPersonEntry(TenantPersonEntryKind.Bolus, Now.AddMinutes(-1), 1, null));
        entries[1].Should().Be(new TenantPersonEntry(TenantPersonEntryKind.Carbs, Now.AddMinutes(-6), null, 10));
    }

    [Fact]
    public async Task A_member_with_the_treatments_scope_and_no_entries_gets_an_empty_list()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", TreatmentReader);
        var harness = new Harness(options);

        var person = (await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All))!;

        person.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Entries_are_manual_boluses_and_carb_intakes_even_when_algorithm_boluses_are_newer()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", TreatmentReader);
        var harness = new Harness(options);
        harness.Data[tenantId] = new TenantData
        {
            Boluses = Enumerable.Range(0, 12).Select(i => Bolus(Now.AddMinutes(-5 * i - 1), 0.1, BolusKind.Algorithm))
                .Append(Bolus(Now.AddHours(-2), 4))
                .ToList(),
            Intakes = [Intake(Now.AddHours(-3), 40)],
        };

        var person = (await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All))!;

        person.Entries.Should().Equal(
            new TenantPersonEntry(TenantPersonEntryKind.Bolus, Now.AddHours(-2), 4, null),
            new TenantPersonEntry(TenantPersonEntryKind.Carbs, Now.AddHours(-3), null, 40));
    }

    [Fact]
    public async Task Readings_and_entries_dated_after_the_window_are_left_out()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", TreatmentReader);
        var harness = new Harness(options);
        harness.Data[tenantId] = new TenantData
        {
            Window =
            [
                new SensorGlucose { Mgdl = 300, Timestamp = Now.AddMinutes(30) },
                new SensorGlucose { Mgdl = 100, Timestamp = Now.AddMinutes(-1) },
            ],
            Boluses = [Bolus(Now.AddMinutes(10), 9), Bolus(Now.AddMinutes(-2), 1)],
            Intakes = [Intake(Now.AddMinutes(20), 99), Intake(Now.AddMinutes(-3), 10)],
        };

        var person = (await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All))!;

        person.Readings.Select(r => r.Mgdl).Should().Equal(100);
        person.Entries!.Select(e => e.Timestamp).Should().Equal(Now.AddMinutes(-2), Now.AddMinutes(-3));
    }

    [Fact]
    public async Task Entries_are_read_from_the_start_of_the_window()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", TreatmentReader);
        var harness = new Harness(options);

        await harness.Service.GetPersonAsync(subjectId, tenantId, OverviewRuleSet.All);

        harness.Bounds.Should().BeEquivalentTo(
            [("window", Now.AddHours(-24), Now), ("boluses", Now.AddHours(-24), Now), ("intakes", Now.AddHours(-24), Now)]);
    }

    [Fact]
    public async Task A_clamped_membership_is_read_under_the_clamp_and_gets_the_same_window()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var clamped = SeedMembership(options, subjectId, "clamped", TreatmentReader, limitTo24Hours: true);
        var full = SeedMembership(options, subjectId, "full", TreatmentReader);
        var harness = new Harness(options);

        var person = (await harness.Service.GetPersonAsync(
            subjectId, clamped, OverviewRuleSet.All))!;
        await harness.Service.GetPersonAsync(subjectId, full, OverviewRuleSet.All);

        harness.ClampsOf(clamped).Should().BeEquivalentTo(
            [("window", true), ("boluses", true), ("intakes", true)]);
        harness.ClampsOf(full).Should().BeEquivalentTo(
            [("window", false), ("boluses", false), ("intakes", false)]);
        person.From.Should().Be(Now.AddHours(-24));
        harness.Bounds.Should().OnlyContain(b => b.From == Now.AddHours(-24));
    }

    [Fact]
    public async Task A_clamped_credential_is_read_under_the_clamp_even_for_an_owner()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var owner = SeedMembership(options, subjectId, "owner", [Scope.FullAccess]);
        var harness = new Harness(options);

        await harness.Service.GetPersonAsync(
            subjectId, owner, OverviewRuleSet.All, credentialLimitTo24Hours: true);

        harness.ClampsOf(owner).Should().HaveCount(3).And.OnlyContain(c => c.Clamped);
    }

    [Fact]
    public async Task Two_tenants_never_mix()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var a = SeedMembership(options, subjectId, "a", TreatmentReader);
        var b = SeedMembership(options, subjectId, "b", TreatmentReader);
        var harness = new Harness(options);
        harness.Data[a] = new TenantData
        {
            Window = [new SensorGlucose { Mgdl = 101, Timestamp = Now.AddMinutes(-2) }],
            Boluses = [Bolus(Now.AddMinutes(-3), 1.5)],
        };
        harness.Data[b] = new TenantData
        {
            Window = [new SensorGlucose { Mgdl = 202, Timestamp = Now.AddMinutes(-2) }],
            Intakes = [Intake(Now.AddMinutes(-4), 45)],
        };

        var personA = (await harness.Service.GetPersonAsync(subjectId, a, OverviewRuleSet.All))!;
        var personB = (await harness.Service.GetPersonAsync(subjectId, b, OverviewRuleSet.All))!;

        personA.Person.TenantId.Should().Be(a);
        personA.Readings.Select(r => r.Mgdl).Should().Equal(101);
        personA.Entries!.Select(e => e.Kind).Should().Equal(TenantPersonEntryKind.Bolus);
        personB.Person.TenantId.Should().Be(b);
        personB.Readings.Select(r => r.Mgdl).Should().Equal(202);
        personB.Entries!.Select(e => e.Kind).Should().Equal(TenantPersonEntryKind.Carbs);
    }

    [Fact]
    public async Task A_failing_read_is_not_swallowed()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "bad", Reader);
        var harness = new Harness(options) { Failing = tenantId };

        var read = () => harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.All);

        await read.Should().ThrowAsync<InvalidOperationException>();
    }

    private static List<SensorGlucose> Minutely(DateTime from, DateTime to)
    {
        var readings = new List<SensorGlucose>();
        for (var at = to; at > from; at = at.AddMinutes(-1))
            readings.Add(new SensorGlucose { Mgdl = 120, Timestamp = at });
        return readings;
    }

    private static Bolus Bolus(DateTime at, double units, BolusKind kind = BolusKind.Manual) =>
        new() { Timestamp = at, Insulin = units, Kind = kind };

    private static CarbIntake Intake(DateTime at, double grams) => new() { Timestamp = at, Carbs = grams };

    private sealed class TenantData
    {
        public SensorGlucose? Latest { get; init; }
        public IReadOnlyList<SensorGlucose>? Recent { get; init; }
        public SensorGlucose? Predecessor { get; init; }

        /// <summary>The stored readings, read through the real canonical service when set: the bound it applies is under test.</summary>
        public IReadOnlyList<SensorGlucose>? Stored { get; init; }
        public IReadOnlyList<SensorGlucose>? Window { get; init; }
        public IReadOnlyList<Bolus>? Boluses { get; init; }
        public IReadOnlyList<CarbIntake>? Intakes { get; init; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_person_read_carries_the_goals_only_when_asked(bool goals)
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "person", [Scope.GlucoseRead, Scope.ReportsRead]);
        var stated = new TenantOverviewGoals(TenantOverviewGoalsState.Judged, [], 1, 2, 0);
        var harness = new Harness(options)
        {
            Goals =
            [
                new Goal(Guid.NewGuid(), "glucose_statistics", "timeInRangePercent", 14, GoalComparison.AtLeast, 70, null,
                    GoalState.Active, null, null, null, null, null, DateTime.UnixEpoch, []),
            ],
        };
        harness.Rules.Goals[tenantId] = stated;

        var detail = await harness.Service.GetPersonAsync(
            subjectId, tenantId, OverviewRuleSet.Fixed, goals: goals);

        detail!.Person.Goals.Should().Be(goals ? stated : null);
        harness.GoalReads.Should().Be(goals ? 1 : 0);
        harness.Rules.GoalsBegunFor.Should().Equal(goals ? [true] : []);
        harness.Rules.FinishedAfter.Should().Be(goals ? 1 : null, "the background reads of the goals start with the person read");
    }

    [Fact]
    public async Task A_reading_dated_hours_ahead_is_not_the_latest_reading_of_the_person()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", TreatmentReader);
        var harness = new Harness(options);
        var ahead = new SensorGlucose { Id = Guid.NewGuid(), Mgdl = 300, Timestamp = Now.AddHours(3) };
        var earlier = new SensorGlucose { Id = Guid.NewGuid(), Mgdl = 100, Timestamp = Now.AddMinutes(-5) };
        harness.Data[tenantId] = new TenantData { Stored = [ahead, earlier] };

        var person = await harness.Service.GetPersonAsync(subjectId, tenantId, OverviewRuleSet.All);

        person!.Person.Latest!.Mgdl.Should().Be(100);
        person.Person.RecentReadings.Should().OnlyContain(p => p.Timestamp <= Now.AddMinutes(5));
    }

    [Fact]
    public async Task While_the_primary_cgm_sends_its_reading_is_the_latest_of_the_person()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", TreatmentReader);
        var harness = new Harness(options);
        var other = new SensorGlucose { Id = Guid.NewGuid(), Mgdl = 84, Timestamp = Now.AddMinutes(-1) };
        var primary = new SensorGlucose
        {
            Id = Guid.NewGuid(),
            Mgdl = 66,
            Timestamp = Now.AddMinutes(-6),
            PatientDeviceId = PrimaryDevice,
        };
        harness.Data[tenantId] = new TenantData { Stored = [other, primary] };

        var person = await harness.Service.GetPersonAsync(subjectId, tenantId, OverviewRuleSet.All);

        person!.Person.Latest!.Mgdl.Should().Be(66);
    }

    private static readonly Guid PrimaryDevice = Guid.NewGuid();

    private static ICanonicalGlucoseService StoredCanonical(IReadOnlyList<SensorGlucose> stored)
    {
        var repo = new Mock<ISensorGlucoseRepository>();
        repo.Setup(r => r.GetAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<int>(), It.IsAny<int>(), true, It.IsAny<DateTime?>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _,
                    DateTime? _, Guid? _, CancellationToken _, Guid? _, GlucoseStreams _) =>
                stored.Where(r => (from is null || r.Timestamp >= from) && (to is null || r.Timestamp <= to))
                    .OrderByDescending(r => r.Timestamp).Take(limit).ToList());
        repo.Setup(r => r.GetTrustedAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), 0, true,
                It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync((DateTime? from, DateTime? to, int limit, int _, bool _, CancellationToken _, string? _, GlucoseStreams _) =>
                stored.Where(r => (from is null || r.Timestamp >= from) && (to is null || r.Timestamp <= to))
                    .OrderByDescending(r => r.Timestamp).Take(limit).ToList());
        repo.Setup(r => r.GetLatestUsableOfDeviceAsync(
                PrimaryDevice, It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored.Where(r => r.PatientDeviceId == PrimaryDevice).MaxBy(r => r.Timestamp));
        var primaryCgm = new Mock<Nocturne.API.Services.Glucose.IPrimaryCgm>();
        primaryCgm.Setup(p => p.InUseAsync(It.IsAny<CancellationToken>())).ReturnsAsync(PrimaryDevice);
        var demo = new Mock<IDemoModeService>();
        demo.Setup(d => d.IsEnabled).Returns(false);
        return new CanonicalGlucoseService(
            repo.Object,
            new DemoReadScope(demo.Object, new SettableTenantAccessor()),
            primaryCgm.Object,
            new FakeTimeProvider(new DateTimeOffset(Now)));
    }

    private sealed class Harness
    {
        public Dictionary<Guid, TenantData> Data { get; } = [];
        public List<(Guid Tenant, string Kind)> Reads { get; } = [];
        public List<(Guid Tenant, string Kind, bool Clamped)> Clamps { get; } = [];
        public List<(string Kind, DateTime? From, DateTime? To)> Bounds { get; } = [];

        public IEnumerable<(string Kind, bool Clamped)> ClampsOf(Guid tenantId) =>
            Clamps.Where(c => c.Tenant == tenantId).Select(c => (c.Kind, c.Clamped));
        public Guid? Failing { get; init; }

        /// <summary>What the reader totals for every person.</summary>
        public IobCobReading OnBoard { get; set; } =
            new(new IobResult { Iob = 0 }, new CobResult(), new IobCobInputs([], [], [], PumpSuspensions.None)) { InsulinInWindow = false };

        private int _onBoardReads;

        public int OnBoardReads => _onBoardReads;
        public int PredecessorReads => _predecessorReads;
        private int _predecessorReads;
        public ScriptedRules Rules { get; } = new();
        public TenantOverviewService Service { get; }

        /// <summary>Every goal of every person's site, and how many times it was read.</summary>
        public IReadOnlyList<Goal> Goals { get; set; } = [];

        public int GoalReads { get; private set; }

        public Harness(DbContextOptions<NocturneDbContext> options)
        {
            var services = new ServiceCollection();
            services.AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor(onSet: context =>
            {
                lock (Reads)
                    Reads.Add((context.TenantId, "scope"));
            }));
            services.AddScoped<ICategoryReadContext>(_ => new CategoryReadContext());
            services.AddScoped<ScopeConnection>();
            services.AddScoped<INocturneDbContextFactory>(sp => new ScopeContextFactory(
                options, () => sp.GetRequiredService<ITenantAccessor>().TenantId));
            services.AddScoped<IAlertRepository>(sp => new AlertRepository(sp.GetRequiredService<INocturneDbContextFactory>()));
            services.AddScoped(_ => Mock.Of<ITargetRangeResolver>());
            services.AddScoped(sp =>
            {
                var tenantId = sp.GetRequiredService<ITenantAccessor>().TenantId;
                var category = sp.GetRequiredService<ICategoryReadContext>();
                TenantData Of() => Data.GetValueOrDefault(tenantId) ?? new TenantData();
                if (Of().Stored is { } stored)
                    return StoredCanonical(stored);
                var canonical = new Mock<ICanonicalGlucoseService>();
                canonical.Setup(s => s.GetLatestTrustedAsync(It.IsAny<CancellationToken>()))
                    .Returns(() => Task.FromResult(Of().Latest));
                canonical.Setup(s => s.GetRecentAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                    .Returns(() => Task.FromResult(Of().Recent ?? []));
                canonical.Setup(s => s.GetStreamPredecessorAsync(It.IsAny<SensorGlucose>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        Interlocked.Increment(ref _predecessorReads);
                        return Task.FromResult(Of().Predecessor);
                    });
                canonical.Setup(s => s.GetWindowAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                    .Returns((DateTime since, DateTime to, CancellationToken _) =>
                    {
                        Reads.Add((tenantId, "window"));
                        Bounds.Add(("window", since, to));
                        Clamps.Add((tenantId, "window", category.IsHistoryClamped));
                        return tenantId == Failing
                            ? Task.FromException<IReadOnlyList<SensorGlucose>>(new InvalidOperationException("boom"))
                            : Task.FromResult<IReadOnlyList<SensorGlucose>>(
                                (Of().Window ?? []).Where(r => r.Timestamp >= since && r.Timestamp <= to).ToList());
                    });
                return canonical.Object;
            });
            services.AddScoped(sp =>
            {
                var tenantId = sp.GetRequiredService<ITenantAccessor>().TenantId;
                var category = sp.GetRequiredService<ICategoryReadContext>();
                var boluses = new Mock<IBolusRepository>();
                boluses.Setup(r => r.GetAsync(
                        It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                        It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<BolusKind?>(),
                        It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                    .Returns((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _,
                        BolusKind? kind, DateTime? _, Guid? _, CancellationToken _) =>
                    {
                        Reads.Add((tenantId, "boluses"));
                        Bounds.Add(("boluses", from, to));
                        Clamps.Add((tenantId, "boluses", category.IsHistoryClamped));
                        return Task.FromResult<IEnumerable<Bolus>>(
                            (Data.GetValueOrDefault(tenantId)?.Boluses ?? [])
                                .Where(b => kind is null || b.Kind == kind)
                                .Where(b => b.Timestamp >= from && b.Timestamp <= to)
                                .OrderByDescending(b => b.Timestamp)
                                .Take(limit)
                                .ToList());
                    });
                return boluses.Object;
            });
            services.AddScoped(sp =>
            {
                var tenantId = sp.GetRequiredService<ITenantAccessor>().TenantId;
                var category = sp.GetRequiredService<ICategoryReadContext>();
                var intakes = new Mock<ICarbIntakeRepository>();
                intakes.Setup(r => r.GetAsync(
                        It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                        It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(),
                        It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                    .Returns((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _,
                        DateTime? _, Guid? _, CancellationToken _) =>
                    {
                        Reads.Add((tenantId, "intakes"));
                        Bounds.Add(("intakes", from, to));
                        Clamps.Add((tenantId, "intakes", category.IsHistoryClamped));
                        return Task.FromResult<IEnumerable<CarbIntake>>(
                            (Data.GetValueOrDefault(tenantId)?.Intakes ?? [])
                                .Where(c => c.Timestamp >= from && c.Timestamp <= to)
                                .OrderByDescending(c => c.Timestamp)
                                .Take(limit)
                                .ToList());
                    });
                return intakes.Object;
            });
            var iobCob = new Mock<IIobCobReader>();
            iobCob.Setup(r => r.ReadTotalAsync(It.IsAny<long>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Callback(() => Interlocked.Increment(ref _onBoardReads))
                .ReturnsAsync(() => OnBoard);
            services.AddScoped(_ => iobCob.Object);
            var pumps = new Mock<IPumpSnapshotRepository>();
            pumps.Setup(r => r.GetLatestAsync(It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((PumpSnapshot?)null);
            services.AddScoped(_ => pumps.Object);
            var trackers = new Mock<ITrackerRepository>();
            trackers.Setup(r => r.GetActiveInstancesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<TrackerInstance>());
            services.AddScoped(_ => trackers.Object);
            var goals = new Mock<IGoalRepository>();
            goals.Setup(g => g.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                GoalReads++;
                return Goals;
            });
            services.AddScoped(_ => goals.Object);
            AddTenantCache(services);
            var provider = services.BuildServiceProvider();

            Service = new TenantOverviewService(
                new TenantMembershipRepository(TestDbContextFactory.ForOptions(options), AccountLinkRoutes.Off),
                TenantOverviewTestKit.InNoGroup().Object,
                provider.CreateScope().ServiceProvider,
                new GlucoseStatusClassifier(
                    new ConfigurationBuilder().Build(), NullLogger<GlucoseStatusClassifier>.Instance),
                Rules,
                new FakeTimeProvider(new DateTimeOffset(Now)),
                NullLogger<TenantOverviewService>.Instance);
        }
    }
}
