using Nocturne.Core.Models.Identity;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Glucose;
using Nocturne.API.Services.Identity;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using static Nocturne.API.Tests.Services.Identity.TenantOverviewTestKit;

namespace Nocturne.API.Tests.Services.Identity;

[Trait("Category", "Unit")]
public partial class TenantOverviewReviewTests
{
    private static readonly DateTime Now = new(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);

    private static readonly IReadOnlySet<string> FullTokenScopes =
        new HashSet<string> { Scope.FullAccess };

    private static readonly List<string> ReportReader = [Scope.GlucoseRead, Scope.ReportsRead];

    [Fact]
    public async Task A_caller_with_no_subject_gets_the_periods_and_no_people()
    {
        var options = NewOptions();
        SeedMembership(options, Guid.NewGuid(), "someone-else", ReportReader);
        var harness = new Harness(options);

        var review = await harness.Service.GetReviewAsync(
            null, FullTokenScopes, AuthType.Guest, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        review.People.Should().BeEmpty();
        review.To.Should().Be(Now);
        review.From.Should().Be(Now.AddDays(-14));
        review.PreviousTo.Should().Be(review.From);
        review.PreviousFrom.Should().Be(Now.AddDays(-28));
        harness.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_member_without_reports_read_is_unavailable_and_nothing_is_read()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "no-reports", [Scope.GlucoseRead]);
        var harness = new Harness(options);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        var person = review.People.Should().ContainSingle().Subject;
        person.TenantId.Should().Be(tenantId);
        person.Unavailable.Should().Be(TenantReviewUnavailable.NoReportAccess);
        person.Statistics.Should().BeNull();
        harness.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_token_without_reports_read_is_unavailable_on_a_tenant_whose_membership_has_it()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "owner", [Scope.FullAccess]);
        var harness = new Harness(options);

        var review = await harness.Service.GetReviewAsync(
            subjectId, new HashSet<string> { Scope.GlucoseRead }, AuthType.OAuthAccessToken, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        review.People.Should().ContainSingle().Which.Unavailable
            .Should().Be(TenantReviewUnavailable.NoReportAccess);
        harness.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_membership_limited_to_24_hours_is_history_limited_and_nothing_is_read()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "limited", ReportReader, limitTo24Hours: true);
        var harness = new Harness(options);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        var person = review.People.Should().ContainSingle().Subject;
        person.Unavailable.Should().Be(TenantReviewUnavailable.HistoryLimited);
        person.Statistics.Should().BeNull();
        harness.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_credential_limited_to_24_hours_is_history_limited_on_every_tenant_even_an_owned_one()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "member", ReportReader);
        SeedMembership(options, subjectId, "owner", [Scope.FullAccess]);
        var harness = new Harness(options);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.OAuthAccessToken, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty,
            credentialLimitTo24Hours: true);

        review.People.Should().HaveCount(2).And.OnlyContain(p =>
            p.Unavailable == TenantReviewUnavailable.HistoryLimited && p.Statistics == null);
        harness.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task The_change_is_this_period_less_the_previous_one_in_points()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", ReportReader);
        var harness = new Harness(options);
        harness.Series[tenantId] = Harness.Period(current: 3, previous: 1);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        var statistics = review.People.Single().Statistics!;
        statistics.TimeInRange!.Target.Should().BeApproximately(75, 2);
        statistics.TimeInRangeChange.Should().BeApproximately(50, 2);
    }

    [Fact]
    public async Task A_fall_in_time_in_range_is_a_negative_change()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", ReportReader);
        var harness = new Harness(options);
        harness.Series[tenantId] = Harness.Period(current: 1, previous: 3);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        review.People.Single().Statistics!.TimeInRangeChange.Should().BeApproximately(-50, 2);
    }

    [Fact]
    public async Task There_is_no_change_when_the_previous_period_is_not_sufficient()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", ReportReader);
        var harness = new Harness(options);
        harness.Series[tenantId] = Harness.Period(current: 3, previous: 1, previousDaysOfData: 2);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        var statistics = review.People.Single().Statistics!;
        statistics.TimeInRange.Should().NotBeNull();
        statistics.TimeInRangeChange.Should().BeNull();
    }

    [Fact]
    public async Task There_is_no_change_when_the_previous_period_has_no_data()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", ReportReader);
        var harness = new Harness(options);
        harness.Series[tenantId] = Harness.Period(current: 3, previous: 1, previousDaysOfData: 0);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        review.People.Single().Statistics!.TimeInRangeChange.Should().BeNull();
    }

    [Fact]
    public async Task The_review_reads_only_readings_never_boluses_carbs_devices_or_the_personal_range()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", ReportReader);
        var harness = new Harness(options);
        harness.Series[tenantId] = Harness.Period(current: 3, previous: 1);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        review.People.Single().Statistics.Should().NotBeNull();
        harness.ResolvedUntouched.Should().BeEmpty();
        harness.ClampsSeen.Should().NotBeEmpty().And.OnlyContain(clamped => !clamped, "a review reads the person's whole history");
        harness.Reads.Should().HaveCount(2, "the period and the one before it are one read each");
    }

    [Fact]
    public async Task People_are_read_several_at_a_time_never_more_than_eight_and_each_person_keeps_their_own_figures()
    {
        const int Crowd = 40;
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var people = Enumerable.Range(0, Crowd)
            .Select(i => SeedMembership(options, subjectId, $"person-{i:00}", ReportReader))
            .ToArray();
        var harness = new Harness(options);
        var meanOf = new Dictionary<Guid, double>();
        for (var i = 0; i < Crowd; i++)
        {
            var mean = 100 + 6.0 * i;
            meanOf[people[i]] = mean;
            harness.Series[people[i]] = (from, to) => Harness.ByUtcHour(from, to, _ => mean);
            harness.ReadDelays[people[i]] = TimeSpan.FromMilliseconds(5 + 4 * (Crowd - i) % 23);
        }

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        harness.MostAtOnce.Should().BeInRange(2, 8, "people are read several at a time, and never more than eight");
        review.People.Should().HaveCount(Crowd);
        review.People.Select(p => p.TenantId).Should().Equal(people, "people keep the order they were given though their reads finish out of order");
        var byMean = review.People.OrderBy(p => meanOf[p.TenantId]).ToList();
        byMean.Select(p => p.Statistics!.Gmi).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems(
            "each person's figures come from their own readings");
    }

    [Fact]
    public async Task A_period_without_readings_has_statistics_with_no_figures()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "quiet", ReportReader);
        var harness = new Harness(options);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        var person = review.People.Single();
        person.Unavailable.Should().BeNull();
        var statistics = person.Statistics.Should().NotBeNull().And.Subject.As<TenantReviewStatistics>();
        statistics.TimeInRange.Should().BeNull();
        statistics.Gmi.Should().BeNull();
        statistics.CoefficientOfVariation.Should().BeNull();
        statistics.CgmActivePercent.Should().BeNull();
        statistics.TimeInRangeChange.Should().BeNull();
    }

    [Fact]
    public async Task A_failing_tenant_is_failed_and_the_others_are_intact()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var okTenant = SeedMembership(options, subjectId, "ok", ReportReader);
        var badTenant = SeedMembership(options, subjectId, "bad", ReportReader);
        var harness = new Harness(options) { Failing = badTenant };
        harness.Series[okTenant] = Harness.Period(current: 3, previous: 3);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        review.People.Should().HaveCount(2);
        var bad = review.People.Single(p => p.TenantId == badTenant);
        bad.Unavailable.Should().Be(TenantReviewUnavailable.Failed);
        bad.Statistics.Should().BeNull();
        var ok = review.People.Single(p => p.TenantId == okTenant);
        ok.Unavailable.Should().BeNull();
        ok.Statistics!.TimeInRange!.Target.Should().BeApproximately(75, 2);
    }

    [Fact]
    public async Task Two_tenants_in_one_call_share_no_figure()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var inRange = SeedMembership(options, subjectId, "in-range", ReportReader);
        var high = SeedMembership(options, subjectId, "high", ReportReader);
        var harness = new Harness(options);
        harness.Series[inRange] = Harness.Period(current: 4, previous: 4);
        harness.Series[high] = Harness.Period(current: 0, previous: 0);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        var a = review.People.Single(p => p.TenantId == inRange).Statistics!;
        var b = review.People.Single(p => p.TenantId == high).Statistics!;
        a.TimeInRange!.Target.Should().BeApproximately(100, 1);
        b.TimeInRange!.Target.Should().BeApproximately(0, 1);
        a.Gmi.Should().BeLessThan(b.Gmi!.Value);
    }

    [Fact]
    public async Task The_previous_period_directly_precedes_the_period_with_the_same_length()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", ReportReader);
        var harness = new Harness(options);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 30, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        review.To.Should().Be(Now);
        review.From.Should().Be(Now.AddDays(-30));
        review.PreviousTo.Should().Be(review.From);
        review.PreviousFrom.Should().Be(review.From.AddDays(-30));
        harness.Reads.Should().BeEquivalentTo(
            [(tenantId, review.From, review.To), (tenantId, review.PreviousFrom, review.PreviousTo)]);
    }

    [Fact]
    public async Task A_person_read_twice_inside_the_cache_window_is_read_once()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "family", ReportReader);
        var harness = new Harness(options);

        await harness.Service.GetReviewAsync(subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);
        await harness.Service.GetReviewAsync(subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);
        harness.Reads.Should().HaveCount(2);

        await harness.Service.GetReviewAsync(subjectId, FullTokenScopes, AuthType.SessionCookie, days: 30, OverviewRuleSet.Fixed, PeopleQuery.Empty);
        harness.Reads.Should().HaveCount(4, "a different period is a different key");
    }

    [Fact]
    public async Task A_groups_review_reads_only_the_people_of_the_group_the_caller_reads()
    {
        var subjectId = Guid.NewGuid();
        var group = Guid.NewGuid();
        var options = NewOptions();
        var inGroup = SeedMembership(options, subjectId, "in-group", ReportReader);
        var outside = SeedMembership(options, subjectId, "outside", ReportReader);
        var harness = new Harness(options);
        harness.Teams
            .Setup(t => t.GetPeopleOfStaffGroupAsync(group, subjectId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { inGroup, Guid.NewGuid() });

        var review = await harness.Service.GetGroupReviewAsync(
            subjectId, group, FullTokenScopes, AuthType.SessionCookie, 14, OverviewRuleSet.Fixed, PeopleQuery.Empty, false, CancellationToken.None);

        review!.People.Select(p => p.TenantId).Should().Equal(inGroup);
        harness.Reads.Select(r => r.Tenant).Should().OnlyContain(t => t == inGroup).And.NotBeEmpty();
        (await harness.Service.GetReviewAsync(subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty))
            .People.Select(p => p.TenantId).Should().BeEquivalentTo([inGroup, outside]);
    }

    [Fact]
    public async Task The_review_states_time_below_and_above_range_their_extremes_and_the_glycemia_risk_index()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", ReportReader);
        var harness = new Harness(options);
        double[] cycle = [50, 65, 120, 120, 120, 120, 120, 120, 200, 300];
        harness.Series[tenantId] = (from, to) => Harness.Cycle(from, to, cycle);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        var statistics = review.People.Single().Statistics!;
        statistics.TimeVeryLow.Should().BeApproximately(10, 1);
        statistics.TimeBelowRange.Should().BeApproximately(20, 1);
        statistics.TimeVeryHigh.Should().BeApproximately(10, 1);
        statistics.TimeAboveRange.Should().BeApproximately(20, 1);
        statistics.Gri.Should().BeApproximately(3.0 * 10 + 2.4 * 10 + 1.6 * 10 + 0.8 * 10, 3);
        review.Thresholds.Should().Be(new TenantReviewThresholds(54, 70, 180, 250, 70));
    }

    [Fact]
    public async Task Two_people_in_different_target_groups_are_judged_against_their_own_edges()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var adult = SeedMembership(options, subjectId, "adult", ReportReader);
        var pregnant = SeedMembership(options, subjectId, "pregnant", ReportReader);
        var harness = new Harness(options);
        harness.Groups[pregnant] = DiabetesPopulation.PregnancyType1;
        double[] cycle = [66, 120, 120, 120, 120, 120, 120, 120, 120, 160];
        harness.Series[adult] = (from, to) => Harness.Cycle(from, to, cycle);
        harness.Series[pregnant] = (from, to) => Harness.Cycle(from, to, cycle);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        var adultStatistics = review.People.Single(p => p.TenantId == adult).Statistics!;
        var pregnantStatistics = review.People.Single(p => p.TenantId == pregnant).Statistics!;
        adultStatistics.TargetGroup.Should().BeNull("the default group is not named");
        adultStatistics.Thresholds.Should().Be(new TenantReviewThresholds(54, 70, 180, 250, 70));
        adultStatistics.TimeBelowRange.Should().BeApproximately(10, 1);
        adultStatistics.TimeAboveRange.Should().BeApproximately(0, 1);
        pregnantStatistics.TargetGroup.Should().Be(DiabetesPopulation.PregnancyType1);
        pregnantStatistics.Thresholds.Should().Be(new TenantReviewThresholds(54, 63, 140, 250, 70));
        pregnantStatistics.TimeBelowRange.Should().BeApproximately(0, 1);
        pregnantStatistics.TimeAboveRange.Should().BeApproximately(10, 1);
        review.Thresholds.Should().BeNull("no one set of edges names the columns of people measured at different edges");
        review.SufficientWear.Should().Be(70);
    }

    [Fact]
    public async Task People_in_one_target_group_share_its_edges_and_they_name_the_columns()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var first = SeedMembership(options, subjectId, "first", ReportReader);
        var second = SeedMembership(options, subjectId, "second", ReportReader);
        var harness = new Harness(options);
        harness.Groups[first] = DiabetesPopulation.PregnancyType1;
        harness.Groups[second] = DiabetesPopulation.PregnancyType1;
        harness.Series[first] = (from, to) => Harness.Cycle(from, to, [120]);
        harness.Series[second] = (from, to) => Harness.Cycle(from, to, [120]);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        review.Thresholds.Should().Be(new TenantReviewThresholds(54, 63, 140, 250, 70));
    }

    [Fact]
    public void A_review_with_no_figures_names_its_columns_for_the_default_group()
    {
        TenantOverviewService.SharedThresholds([new(Guid.NewGuid(), "a", "A", TenantReviewUnavailable.NoReportAccess, null)])
            .Should().Be(new TenantReviewThresholds(54, 70, 180, 250, 70));
    }

    [Fact]
    public async Task The_hourly_profile_states_each_hours_percentiles_in_whole_milligrams()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", ReportReader);
        var harness = new Harness(options);
        harness.Series[tenantId] = (from, to) => Harness.Cycle(from, to, [120]);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        var profile = review.People.Single().Statistics!.HourlyProfile!;
        foreach (var hours in new[] { profile.P5, profile.P25, profile.P50, profile.P75, profile.P95 })
            hours.Should().HaveCount(24).And.OnlyContain(value => value == 120);
        profile.LowestMedianHour.Should().Be(0, "every hour ties, and a tie names the earliest");
    }

    [Fact]
    public async Task The_hourly_profile_buckets_readings_by_the_hour_on_the_persons_clock()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "family", ReportReader);
        var harness = new Harness(options) { TimeZone = "Asia/Tokyo" };
        harness.Series[tenantId] = (from, to) => Harness.ByUtcHour(from, to, utcHour => 100 + 5 * utcHour);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        var medians = review.People.Single().Statistics!.HourlyProfile!.P50;
        medians.Should().Equal(
            Enumerable.Range(0, 24).Select(localHour => (int?)(100 + 5 * ((localHour - 9 + 24) % 24))),
            "Tokyo is 9 hours ahead of UTC all year, so local hour h holds the readings of UTC hour h - 9");
    }

    [Fact]
    public async Task Low_wear_is_stated_under_the_consensus_mark_and_not_at_it()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var sparse = SeedMembership(options, subjectId, "sparse", ReportReader);
        var worn = SeedMembership(options, subjectId, "worn", ReportReader);
        var harness = new Harness(options);
        harness.Series[sparse] = (from, to) => Harness.Cycle(to.AddDays(-5), to, [120]);
        harness.Series[worn] = (from, to) => Harness.Cycle(from, to, [120]);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        var sparseStatistics = review.People.Single(p => p.TenantId == sparse).Statistics!;
        sparseStatistics.CgmActivePercent.Should().BeLessThan(TenantReviewThresholds.ConsensusSufficientWear);
        sparseStatistics.LowWear.Should().BeTrue();
        review.People.Single(p => p.TenantId == worn).Statistics!.LowWear.Should().BeFalse();
    }

    [Fact]
    public async Task A_period_worn_exactly_to_the_consensus_mark_is_not_low_wear()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var tenantId = SeedMembership(options, subjectId, "at-the-mark", ReportReader);
        var harness = new Harness(options);
        var wornMinutes = (int)(14 * 24 * 60 * TenantReviewThresholds.ConsensusSufficientWear / 100);
        harness.Series[tenantId] = (from, to) => to == Now
            ? Enumerable.Range(0, wornMinutes)
                .Select(minute => new SensorGlucose { Mgdl = 120, Timestamp = from.AddMinutes(minute) })
                .ToList()
            : [];

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        var statistics = review.People.Single().Statistics!;
        statistics.CgmActivePercent.Should().Be(TenantReviewThresholds.ConsensusSufficientWear);
        statistics.LowWear.Should().BeFalse();
    }

    [Theory]
    [InlineData(4.25, 4.3)]
    [InlineData(4.35, 4.4)]
    [InlineData(0.05, 0.1)]
    [InlineData(12.0, 12.0)]
    public void Every_band_figure_rounds_half_away_from_zero(double percent, double expected) =>
        TenantOverviewService.BandFigure(percent).Should().Be(expected);

    [Fact]
    public void Below_range_never_reads_lower_than_the_very_low_inside_it()
    {
        var bands = new TimeInRangePercentages { VeryLow = 4.25, Low = 0, Target = 95.75 };

        var below = TenantOverviewService.BandFigure(bands.BelowRange);
        var veryLow = TenantOverviewService.BandFigure(bands.VeryLow);

        below.Should().BeGreaterThanOrEqualTo(veryLow);
        below.Should().Be(4.3, "half to even would read 4.2 beside a very low of 4.3");
    }

    [Fact]
    public async Task A_period_without_readings_has_no_band_figures_and_no_hourly_profile()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "quiet", ReportReader);
        var harness = new Harness(options);

        var review = await harness.Service.GetReviewAsync(
            subjectId, FullTokenScopes, AuthType.SessionCookie, days: 14, OverviewRuleSet.Fixed, PeopleQuery.Empty);

        var statistics = review.People.Single().Statistics!;
        statistics.TimeBelowRange.Should().BeNull();
        statistics.TimeVeryLow.Should().BeNull();
        statistics.TimeAboveRange.Should().BeNull();
        statistics.TimeVeryHigh.Should().BeNull();
        statistics.Gri.Should().BeNull();
        statistics.HourlyProfile.Should().BeNull();
    }

    [Fact]
    public void An_hour_with_too_few_days_or_readings_has_no_percentiles_and_the_rest_are_rounded()
    {
        static AveragedStats Hour(int hour, int days, int count, double p5) => new()
        {
            Hour = hour,
            DayCount = days,
            Count = count,
            Percentiles = new GlucosePercentiles { P5 = p5, P25 = 90.4, P50 = 120.5, P75 = 150, P95 = 210.49 },
        };

        var profile = TenantOverviewService.HourlyProfileOf(
        [
            Hour(0, StatisticsService.HourlyPatternsMinimumDays, StatisticsService.HourlyPatternsMinimumReadings, 62.5),
            Hour(1, StatisticsService.HourlyPatternsMinimumDays - 1, 100, 60),
            Hour(2, 14, StatisticsService.HourlyPatternsMinimumReadings - 1, 60),
        ], low: 70);

        profile.P5.Should().HaveCount(24);
        profile.P5[0].Should().Be(63);
        profile.P25[0].Should().Be(90);
        profile.P50[0].Should().Be(121);
        profile.P75[0].Should().Be(150);
        profile.P95[0].Should().Be(210);
        foreach (var hours in new[] { profile.P5, profile.P25, profile.P50, profile.P75, profile.P95 })
            hours.Skip(1).Should().OnlyContain(value => value == null, "hour 1 has too few days, 2 too few readings and the rest none");
        profile.LowestMedianHour.Should().Be(0);
        profile.HighestP95Hour.Should().Be(0);
        profile.LowP5Hours.Should().Equal([0], "only hour 0 is ranked, and its 5th percentile of 63 is below 70");
        profile.LowMedianHours.Should().BeEmpty("hours 1 and 2 are not ranked, so their low readings name no hour");
    }

    [Fact]
    public void The_profile_names_the_hours_whose_5th_percentile_or_median_is_below_the_low_edge_as_stated()
    {
        static AveragedStats Hour(int hour, double p5, double median) => new()
        {
            Hour = hour,
            DayCount = 14,
            Count = 100,
            Percentiles = new GlucosePercentiles { P5 = p5, P25 = 90, P50 = median, P75 = 160, P95 = 220 },
        };

        var profile = TenantOverviewService.HourlyProfileOf(
            [Hour(2, 55, 68), Hour(3, 69.5, 100), Hour(4, 69.4, 110), Hour(9, 80, 120)], low: 70);

        profile.LowP5Hours.Should().Equal([2, 4], "69.5 is stated as 70, which is not below 70");
        profile.LowMedianHours.Should().Equal([2]);
    }

    [Fact]
    public void The_profile_names_the_first_hour_of_the_lowest_median_and_of_the_highest_95th_percentile()
    {
        static AveragedStats Hour(int hour, double median, double high) => new()
        {
            Hour = hour,
            DayCount = 14,
            Count = 100,
            Percentiles = new GlucosePercentiles { P5 = 60, P25 = 90, P50 = median, P75 = 160, P95 = high },
        };

        var profile = TenantOverviewService.HourlyProfileOf(
            [Hour(1, 140, 200), Hour(3, 95, 260), Hour(5, 95, 240), Hour(18, 160, 260)], low: 70);

        profile.LowestMedianHour.Should().Be(3);
        profile.HighestP95Hour.Should().Be(3);
        TenantOverviewService.HourlyProfileOf([], low: 70).LowestMedianHour.Should().BeNull();
        TenantOverviewService.HourlyProfileOf([], low: 70).HighestP95Hour.Should().BeNull();
    }

    private sealed class Harness
    {
        private const int SamplesPerDay = 48;

        public Dictionary<Guid, Func<DateTime, DateTime, IReadOnlyList<SensorGlucose>>> Series { get; } = [];
        public List<(Guid Tenant, DateTime From, DateTime To)> Reads { get; } = [];
        public Guid? Failing { get; init; }

        /// <summary>How long each person's reads take, for those listed; <see cref="MostAtOnce"/> counts the reads in flight.</summary>
        public Dictionary<Guid, TimeSpan> ReadDelays { get; } = [];
        public int MostAtOnce { get; private set; }

        /// <summary>Whether the reader of each read was clamped to the last day.</summary>
        public List<bool> ClampsSeen { get; } = [];
        private int _reading;

        /// <summary>The services the review has no reason to read that were resolved; each is a strict mock, so any call to one throws.</summary>
        public List<Type> ResolvedUntouched { get; } = [];

        private void AddUntouched<T>(IServiceCollection services) where T : class =>
            services.AddScoped(_ =>
            {
                lock (ResolvedUntouched)
                    ResolvedUntouched.Add(typeof(T));
                return new Mock<T>(MockBehavior.Strict).Object;
            });

        public Dictionary<Guid, DiabetesPopulation> Groups { get; } = new();

        /// <summary>The time zone every person's clock reads in.</summary>
        public string TimeZone { get; set; } = "UTC";
        public Mock<ITeamRepository> Teams { get; } = new();
        public TenantOverviewService Service { get; }

        public Harness(Microsoft.EntityFrameworkCore.DbContextOptions<NocturneDbContext> options, IViewerFlagRules? rules = null)
        {
            var local = new MemoryCache(new MemoryCacheOptions());
            var distributed = TestTenantCache.Distributed(local);
            var therapy = new Mock<ITherapySettingsResolver>();
            therapy.Setup(r => r.GetTimezoneAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(() => TimeZone);
            var statistics = new StatisticsService(TimeProvider.System);

            var services = new ServiceCollection();
            services.AddScoped<ITenantAccessor>(_ => new SettableTenantAccessor());
            services.AddScoped<ICategoryReadContext>(_ => new CategoryReadContext());
            services.AddScoped<ScopeConnection>();
            services.AddScoped<INocturneDbContextFactory>(sp =>
                new ScopeContextFactory(options, () => sp.GetRequiredService<ITenantAccessor>().TenantId));
            services.AddScoped(sp =>
            {
                var records = new Mock<IPatientRecordRepository>();
                records.Setup(r => r.GetTargetPopulationAsync(It.IsAny<CancellationToken>()))
                    .ReturnsAsync(() => Groups.GetValueOrDefault(sp.GetRequiredService<ITenantAccessor>().TenantId, TargetGroups.Default));
                return records.Object;
            });
            services.AddScoped<IAlertRepository>(sp => new AlertRepository(sp.GetRequiredService<INocturneDbContextFactory>()));
            services.AddScoped(_ =>
            {
                var canonical = new Mock<ICanonicalGlucoseService>();
                canonical.Setup(c => c.GetLatestTrustedAsync(It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new SensorGlucose { Mgdl = 120, Timestamp = Now.AddMinutes(-1) });
                canonical.Setup(c => c.GetRecentAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
                return canonical.Object;
            });
            services.AddScoped(sp => TestTenantCache.Create(
                local, distributed, sp.GetRequiredService<ITenantAccessor>().TenantId));
            services.AddScoped<ISensorGlucoseRepository>(sp =>
            {
                var tenantId = sp.GetRequiredService<ITenantAccessor>().TenantId;
                var category = sp.GetRequiredService<ICategoryReadContext>();
                var glucose = new Mock<ISensorGlucoseRepository>();
                glucose
                    .Setup(r => r.GetForAnalyticsAsync(
                        It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                        It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<DateTime?>(),
                        It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(),
                        It.IsAny<GlucoseStreams>()))
                    .Returns(async (DateTime? from, DateTime? to, string? _, string? _, int _, int _, bool _,
                        DateTime? _, Guid? _, CancellationToken _, Guid? _, GlucoseStreams _) =>
                    {
                        lock (Reads)
                        {
                            Reads.Add((tenantId, from!.Value, to!.Value));
                            ClampsSeen.Add(category.IsHistoryClamped);
                        }
                        if (ReadDelays.TryGetValue(tenantId, out var delay))
                        {
                            lock (Reads)
                                MostAtOnce = Math.Max(MostAtOnce, ++_reading);
                            await Task.Delay(delay);
                            lock (Reads)
                                _reading--;
                        }

                        if (tenantId == Failing)
                            throw new InvalidOperationException("boom");
                        var readings = Series.TryGetValue(tenantId, out var series)
                            ? series(from.Value, to.Value)
                            : [];
                        return (IEnumerable<SensorGlucose>)readings;
                    });
                return glucose.Object;
            });
            AddUntouched<IBolusRepository>(services);
            AddUntouched<ICarbIntakeRepository>(services);
            AddUntouched<IPatientDeviceRepository>(services);
            AddUntouched<ITargetRangeScheduleRepository>(services);
            AddUntouched<IActiveProfileResolver>(services);
            services.AddScoped(sp => new TenantClockResolver(
                therapy.Object, sp.GetRequiredService<ICategoryReadContext>(),
                new ShareClockDouble(therapy.Object), Mock.Of<ILogger<TenantClockResolver>>()));
            services.AddScoped<IStatisticsService>(_ => statistics);
            services.AddScoped<ReviewFiguresReader>();
            var provider = services.BuildServiceProvider();

            Service = new TenantOverviewService(
                new TenantMembershipRepository(TestDbContextFactory.ForOptions(options), AccountLinkRoutes.Off),
                Teams.Object,
                provider.CreateScope().ServiceProvider,
                new GlucoseStatusClassifier(
                    new ConfigurationBuilder().Build(), NullLogger<GlucoseStatusClassifier>.Instance),
                rules ?? Mock.Of<IViewerFlagRules>(),
                new FakeTimeProvider(new DateTimeOffset(Now)),
                NullLogger<TenantOverviewService>.Instance);
        }

        /// <summary>
        /// Half-hourly readings, of which <paramref name="inRangeOfFour"/> in every four are in range
        /// and the rest high. The window ending now is the current period; the one before it is the
        /// previous. <paramref name="previousDaysOfData"/> keeps only the last days of the previous
        /// window.
        /// </summary>
        public static Func<DateTime, DateTime, IReadOnlyList<SensorGlucose>> Period(
            int current, int previous, int? previousDaysOfData = null) =>
            (from, to) => to == Now
                ? Readings(from, to, current)
                : Readings(previousDaysOfData is { } days ? to.AddDays(-days) : from, to, previous);

        /// <summary>Half-hourly readings whose value is <paramref name="valueAt"/> of the UTC hour they are in.</summary>
        public static IReadOnlyList<SensorGlucose> ByUtcHour(DateTime from, DateTime to, Func<int, double> valueAt)
        {
            var step = TimeSpan.FromDays(1) / SamplesPerDay;
            var readings = new List<SensorGlucose>();
            for (var at = from; at < to; at += step)
                readings.Add(new SensorGlucose { Mgdl = valueAt(at.Hour), Timestamp = at });
            return readings;
        }

        /// <summary>Half-hourly readings that take each value of <paramref name="values"/> in turn.</summary>
        public static IReadOnlyList<SensorGlucose> Cycle(DateTime from, DateTime to, double[] values)
        {
            var step = TimeSpan.FromDays(1) / SamplesPerDay;
            var readings = new List<SensorGlucose>();
            for (var (at, i) = (from, 0); at < to; at += step, i++)
                readings.Add(new SensorGlucose { Mgdl = values[i % values.Length], Timestamp = at });
            return readings;
        }

        private static List<SensorGlucose> Readings(DateTime from, DateTime to, int inRangeOfFour)
        {
            var step = TimeSpan.FromDays(1) / SamplesPerDay;
            var readings = new List<SensorGlucose>();
            for (var (at, i) = (from, 0); at < to; at += step, i++)
                readings.Add(new SensorGlucose { Mgdl = i % 4 < inRangeOfFour ? 120 : 250, Timestamp = at });
            return readings;
        }
    }
}
