using FluentAssertions;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Xunit;
using static Nocturne.API.Tests.Services.Identity.TenantOverviewTestKit;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>The review read of a <see cref="PeopleQuery"/>: the people the overview read of it keeps, in its order or a review column's.</summary>
public partial class TenantOverviewReviewTests
{
    private static PeopleFilter QueryFilter(PeopleFilterKind kind) =>
        new(kind, null, null, null, null, null, null, null, null, null);

    [Fact]
    public async Task A_review_keeps_the_people_a_fact_filter_matched_and_counts_the_people_still_pending()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var matched = SeedMembership(options, subjectId, "matched", ReportReader);
        var unmatched = SeedMembership(options, subjectId, "unmatched", ReportReader);
        var rules = new ScriptedRules { Pending = 1, FailingFilters = { unmatched } };
        var harness = new Harness(options, rules);
        var fact = QueryFilter(PeopleFilterKind.Fact) with
        {
            Dataset = "glucose_statistics", Field = "timeBelow", Days = 14, Comparison = FlagRuleComparison.Above, Value = 4,
        };

        var review = await harness.Service.GetReviewAsync(
            subjectId, 14, OverviewRuleSet.All, new PeopleQuery(null, [fact], null));

        review.People.Select(p => p.TenantId).Should().Equal(matched);
        review.PeopleWithRulesPending.Should().Be(1);
        review.PeopleLeftOutPending.Should().Be(1);
        harness.Reads.Select(r => r.Tenant).Should().NotContain(unmatched, "no figure of a person the query leaves out is read");
    }

    [Theory]
    [InlineData(PeopleSortDirection.Ascending, new[] { "low", "ruled", "high" })]
    [InlineData(PeopleSortDirection.Descending, new[] { "high", "ruled", "low" })]
    public async Task A_review_column_sort_orders_the_flagged_among_everyone_else(PeopleSortDirection direction, string[] order)
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var low = SeedMembership(options, subjectId, "low", ReportReader);
        var high = SeedMembership(options, subjectId, "high", ReportReader);
        var ruled = SeedMembership(options, subjectId, "ruled", ReportReader);
        var rules = new ScriptedRules { Reasons = { [ruled] = [RuleReason(NotificationUrgency.Warn, null)] } };
        var harness = new Harness(options, rules);
        harness.Series[low] = Harness.Period(current: 1, previous: 1);
        harness.Series[high] = Harness.Period(current: 3, previous: 3);
        harness.Series[ruled] = Harness.Period(current: 2, previous: 2);

        var review = await harness.Service.GetReviewAsync(
            subjectId, 14, OverviewRuleSet.All,
            new PeopleQuery(null, null, new PeopleSort(PeopleSortColumn.TimeInRange, direction)));

        review.People.Select(p => p.Slug).Should().Equal(order);
    }

    [Fact]
    public async Task A_review_with_a_now_sort_or_the_flagged_filter_is_in_the_overviews_order()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var first = SeedMembership(options, subjectId, "b-first", ReportReader);
        var second = SeedMembership(options, subjectId, "a-second", ReportReader);
        var quiet = SeedMembership(options, subjectId, "quiet", ReportReader);
        var rules = new ScriptedRules
        {
            Reasons =
            {
                [first] = [RuleReason(NotificationUrgency.Hazard, null)],
                [second] = [RuleReason(NotificationUrgency.Info, null)],
            },
        };
        var harness = new Harness(options, rules);

        var flagged = await harness.Service.GetReviewAsync(
            subjectId, 14, OverviewRuleSet.All,
            new PeopleQuery(null, [QueryFilter(PeopleFilterKind.Flagged)], null));
        var byName = await harness.Service.GetReviewAsync(
            subjectId, 14, OverviewRuleSet.All,
            new PeopleQuery(null, null, new PeopleSort(PeopleSortColumn.Name, PeopleSortDirection.Descending)));

        flagged.People.Select(p => p.TenantId).Should().Equal(second, first);
        byName.People.Select(p => p.TenantId).Should().Equal(quiet, first, second);
    }

    [Fact]
    public async Task A_review_sorted_or_filtered_by_goals_is_in_the_overviews_order_and_counts_the_goals_still_being_read()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var fewer = SeedMembership(options, subjectId, "a-fewer", ReportReader);
        var more = SeedMembership(options, subjectId, "b-more", ReportReader);
        var pending = SeedMembership(options, subjectId, "c-pending", ReportReader);
        var rules = new ScriptedRules
        {
            Goals =
            {
                [fewer] = new(TenantOverviewGoalsState.Judged, [], 2, 3, 0),
                [more] = new(TenantOverviewGoalsState.Judged, [], 1, 3, 0),
                [pending] = new(TenantOverviewGoalsState.Pending, [], 0, 0, 1),
            },
        };
        var harness = new Harness(options, rules);
        var sort = new PeopleSort(PeopleSortColumn.GoalsNotMet, PeopleSortDirection.Descending);

        var sorted = await harness.Service.GetReviewAsync(
            subjectId, 14, OverviewRuleSet.All, new PeopleQuery(null, null, sort));
        var filtered = await harness.Service.GetReviewAsync(
            subjectId, 14, OverviewRuleSet.All, new PeopleQuery(null, [QueryFilter(PeopleFilterKind.GoalNotMet)], sort));

        sorted.People.Select(p => p.TenantId).Should().Equal(more, fewer, pending);
        sorted.PeopleLeftOutPending.Should().Be(0);
        filtered.People.Select(p => p.TenantId).Should().Equal(more, fewer);
        filtered.PeopleLeftOutPending.Should().Be(1);
    }

    [Fact]
    public async Task A_review_sorted_by_a_review_column_or_by_name_reads_no_overview()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        SeedMembership(options, subjectId, "b", ReportReader);
        SeedMembership(options, subjectId, "a", ReportReader);
        var rules = new ScriptedRules();
        var harness = new Harness(options, rules);

        var byGri = await harness.Service.GetReviewAsync(
            subjectId, 14, OverviewRuleSet.All,
            new PeopleQuery(null, null, new PeopleSort(PeopleSortColumn.Gri, PeopleSortDirection.Descending)));
        var byName = await harness.Service.GetReviewAsync(
            subjectId, 14, OverviewRuleSet.All,
            new PeopleQuery(null, null, new PeopleSort(PeopleSortColumn.Name, PeopleSortDirection.Ascending)));

        byGri.People.Select(p => p.Slug).Should().Equal("a", "b");
        byName.People.Select(p => p.Slug).Should().Equal("a", "b");
        rules.Judged.Should().BeEmpty("a review column or the name orders the review without the overview's reasons");
    }

    [Fact]
    public async Task A_review_search_keeps_the_people_whose_name_holds_it_and_reads_no_one_else()
    {
        var subjectId = Guid.NewGuid();
        var options = NewOptions();
        var alice = SeedMembership(options, subjectId, "alice", ReportReader);
        var bob = SeedMembership(options, subjectId, "bob", ReportReader);
        var harness = new Harness(options);

        var review = await harness.Service.GetReviewAsync(
            subjectId, 14, OverviewRuleSet.Fixed, new PeopleQuery("ALI", null, null));

        review.People.Select(p => p.TenantId).Should().Equal(alice);
        harness.Reads.Select(r => r.Tenant).Should().NotContain(bob);
    }
}
