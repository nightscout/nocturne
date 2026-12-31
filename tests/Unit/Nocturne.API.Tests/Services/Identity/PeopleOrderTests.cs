using FluentAssertions;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>The order of a read's people under a <see cref="PeopleQuery"/> (<see cref="PeopleOrder"/>).</summary>
public class PeopleOrderTests
{
    private static readonly DateTime Now = new(2026, 11, 28, 9, 0, 0, DateTimeKind.Utc);

    public static TheoryData<PeopleSortColumn, PeopleSortDirection> NowSorts()
    {
        var data = new TheoryData<PeopleSortColumn, PeopleSortDirection>();
        foreach (var column in PeopleSort.NowColumns)
            foreach (var direction in Enum.GetValues<PeopleSortDirection>())
                data.Add(column, direction);
        return data;
    }

    public static TheoryData<PeopleSortColumn, PeopleSortDirection> ReviewSorts()
    {
        var data = new TheoryData<PeopleSortColumn, PeopleSortDirection>();
        foreach (var column in PeopleSort.ReviewColumns)
            foreach (var direction in Enum.GetValues<PeopleSortDirection>())
                data.Add(column, direction);
        return data;
    }

    [Theory]
    [MemberData(nameof(NowSorts))]
    public void A_now_column_orders_by_its_value_either_way_with_an_empty_value_last(
        PeopleSortColumn column, PeopleSortDirection direction)
    {
        var low = Item("b-low", column, 10);
        var high = Item("a-high", column, 20);
        var empty = Item("0-empty", column, null);

        var ordered = Ordered([empty, high, low], new PeopleSort(column, direction));

        ordered.Should().Equal(direction == PeopleSortDirection.Ascending ? [low, high, empty] : [high, low, empty]);
    }

    [Theory]
    [MemberData(nameof(ReviewSorts))]
    public void A_review_column_orders_the_review_by_its_value_either_way_with_an_empty_value_last(
        PeopleSortColumn column, PeopleSortDirection direction)
    {
        var low = Person("b-low", column, 10);
        var high = Person("a-high", column, 20);
        var empty = Person("0-empty", column, null);

        ReviewOrdered([empty, high, low], new PeopleSort(column, direction))
            .Should().Equal(direction == PeopleSortDirection.Ascending ? [low, high, empty] : [high, low, empty]);
    }

    [Theory]
    [InlineData(PeopleSortDirection.Ascending)]
    [InlineData(PeopleSortDirection.Descending)]
    public void The_name_column_orders_by_display_name_ignoring_case(PeopleSortDirection direction)
    {
        var alice = Item("alice", PeopleSortColumn.Glucose, null);
        var bob = Item("Bob", PeopleSortColumn.Glucose, null);
        var carol = Item("carol", PeopleSortColumn.Glucose, null);

        var ordered = Ordered([bob, carol, alice], new PeopleSort(PeopleSortColumn.Name, direction));

        ordered.Should().Equal(direction == PeopleSortDirection.Ascending ? [alice, bob, carol] : [carol, bob, alice]);
    }

    [Fact]
    public void An_explicit_sort_orders_the_flagged_among_everyone_else()
    {
        var sort = new PeopleSort(PeopleSortColumn.Glucose, PeopleSortDirection.Descending);
        var flaggedLow = Item("flagged-low", PeopleSortColumn.Glucose, 60, flagged: true);
        var flaggedHigh = Item("flagged-high", PeopleSortColumn.Glucose, 300, flagged: true);
        var quietLow = Item("quiet-low", PeopleSortColumn.Glucose, 100);
        var quietHigh = Item("quiet-high", PeopleSortColumn.Glucose, 170);

        Ordered([quietLow, flaggedLow, quietHigh, flaggedHigh], sort)
            .Should().Equal(flaggedHigh, quietHigh, quietLow, flaggedLow);
    }

    [Theory]
    [InlineData(PeopleFilterKind.Fact)]
    [InlineData(PeopleFilterKind.Flagged)]
    public void A_fact_or_flagged_filter_with_no_sort_orders_everyone_by_name(PeopleFilterKind kind)
    {
        var flagged = Item("zed", PeopleSortColumn.Glucose, 300, flagged: true);
        var quiet = Item("abe", PeopleSortColumn.Glucose, 100);
        var query = new PeopleQuery(null, [Filter(kind)], null);

        query.HasDefaultOrder.Should().BeFalse();
        Ordered([flagged, quiet], query).Should().Equal(quiet, flagged);
    }

    [Fact]
    public void A_search_and_other_filters_keep_the_flagged_first()
    {
        var flagged = Item("zed", PeopleSortColumn.Glucose, 300, flagged: true);
        var quiet = Item("abe", PeopleSortColumn.Glucose, 100);
        var query = new PeopleQuery("e", [Filter(PeopleFilterKind.SourceDirect)], null);

        query.HasDefaultOrder.Should().BeTrue();
        Ordered([quiet, flagged], query).Should().Equal(flagged, quiet);
    }

    [Fact]
    public void No_sort_leaves_the_overview_in_its_own_order_and_a_review_column_orders_it_by_name()
    {
        var flagged = Item("zed", PeopleSortColumn.Glucose, 300, flagged: true);
        var quiet = Item("abe", PeopleSortColumn.Glucose, 100);
        List<TenantOverviewItem> expected = [quiet, flagged];
        expected.Sort(TenantOverviewService.CompareForDisplay);

        Ordered([quiet, flagged], PeopleQuery.Empty).Should().Equal(expected).And.Equal(flagged, quiet);
        Ordered([flagged, quiet], new PeopleSort(PeopleSortColumn.Gmi, PeopleSortDirection.Ascending))
            .Should().Equal(quiet, flagged);
    }

    private static TenantOverviewGoals Judged(int met, int judged) =>
        new(TenantOverviewGoalsState.Judged, [], met, judged, 0);

    /// <summary>
    /// Met and not met order these people apart: the most met is not the fewest not met.
    /// </summary>
    [Theory]
    [InlineData(PeopleSortColumn.GoalsMet, PeopleSortDirection.Ascending, new[] { "one-of-two", "two-of-five", "three-of-three" })]
    [InlineData(PeopleSortColumn.GoalsMet, PeopleSortDirection.Descending, new[] { "three-of-three", "two-of-five", "one-of-two" })]
    [InlineData(PeopleSortColumn.GoalsNotMet, PeopleSortDirection.Ascending, new[] { "three-of-three", "one-of-two", "two-of-five" })]
    [InlineData(PeopleSortColumn.GoalsNotMet, PeopleSortDirection.Descending, new[] { "two-of-five", "one-of-two", "three-of-three" })]
    public void A_goal_column_orders_by_its_count_with_everyone_who_has_no_count_last(
        PeopleSortColumn column, PeopleSortDirection direction, string[] counted)
    {
        TenantOverviewItem Of(string name, TenantOverviewGoals? goals) => Item(name, column, null) with { Goals = goals };
        List<TenantOverviewItem> people =
        [
            Of("0-pending", new(TenantOverviewGoalsState.Pending, [], 0, 0, 2)),
            Of("1-failed", new(TenantOverviewGoalsState.Failed, [], 0, 0, 0)),
            Of("2-none-set", Judged(0, 0)),
            Of("3-unread", null),
            Of("one-of-two", Judged(1, 2)),
            Of("three-of-three", Judged(3, 3)),
            Of("two-of-five", Judged(2, 5)),
        ];

        Ordered(people, new PeopleSort(column, direction)).Select(p => p.Slug)
            .Should().Equal([.. counted, "0-pending", "1-failed", "2-none-set", "3-unread"]);
    }

    [Theory]
    [InlineData(PeopleFilterKind.GoalNotMet)]
    [InlineData(PeopleFilterKind.NoGoals)]
    public void A_goal_filter_keeps_the_flagged_first(PeopleFilterKind kind)
    {
        var flagged = Item("zed", PeopleSortColumn.Glucose, 300, flagged: true);
        var quiet = Item("abe", PeopleSortColumn.Glucose, 100);

        Ordered([quiet, flagged], new PeopleQuery(null, [Filter(kind)], null)).Should().Equal(flagged, quiet);
    }

    [Fact]
    public void A_tie_goes_by_display_name_then_slug()
    {
        var sort = new PeopleSort(PeopleSortColumn.Alerts, PeopleSortDirection.Descending);
        var second = Item("same", PeopleSortColumn.Alerts, 2) with { Slug = "same-2" };
        var first = Item("same", PeopleSortColumn.Alerts, 2) with { Slug = "same-1" };
        var named = Item("Abel", PeopleSortColumn.Alerts, 2);

        Ordered([second, first, named], sort).Should().Equal(named, first, second);
    }

    [Theory]
    [InlineData(PeopleSortColumn.Gri, PeopleSortDirection.Descending)]
    [InlineData(PeopleSortColumn.Gri, PeopleSortDirection.Ascending)]
    [InlineData(PeopleSortColumn.Wear, PeopleSortDirection.Ascending)]
    public void A_review_tie_goes_by_time_in_range_then_below_then_above_then_name(
        PeopleSortColumn column, PeopleSortDirection direction)
    {
        var lowerInRange = Tied("z", 40, 1, 1);
        var moreBelow = Tied("y", 60, 5, 1);
        var moreAbove = Tied("w", 60, 2, 20);
        var byName = Tied("a", 60, 2, 9);
        var bySlug = Tied("a", 60, 2, 9) with { Slug = "b" };
        var noAbove = Tied("v", 60, 2, null);
        var noInRange = Tied("0", null, 9, 9);

        ReviewOrdered([noInRange, noAbove, bySlug, byName, moreAbove, moreBelow, lowerInRange], new PeopleSort(column, direction))
            .Should().Equal(lowerInRange, moreBelow, moreAbove, byName, bySlug, noAbove, noInRange);
    }

    [Fact]
    public void A_review_sort_orders_the_flagged_among_everyone_else()
    {
        var lower = Person("flagged", PeopleSortColumn.TimeInRange, 40);
        var higher = Person("quiet", PeopleSortColumn.TimeInRange, 90);

        ReviewOrdered([lower, higher], new PeopleSort(PeopleSortColumn.TimeInRange, PeopleSortDirection.Descending))
            .Should().Equal(higher, lower);
    }

    [Theory]
    [InlineData(PeopleSortDirection.Ascending)]
    [InlineData(PeopleSortDirection.Descending)]
    public void A_name_sort_orders_the_review_by_name_with_no_figure_tie_break(PeopleSortDirection direction)
    {
        var alice = Person("alice", PeopleSortColumn.TimeInRange, 90);
        var bob = Person("Bob", PeopleSortColumn.TimeInRange, 10);

        ReviewOrdered([bob, alice], new PeopleSort(PeopleSortColumn.Name, direction))
            .Should().Equal(direction == PeopleSortDirection.Ascending ? [alice, bob] : [bob, alice]);
    }

    [Fact]
    public void The_review_orders_a_name_or_review_sort_itself_and_reads_the_overview_for_a_now_sort_or_a_judged_filter()
    {
        PeopleSort By(PeopleSortColumn column) => new(column, PeopleSortDirection.Ascending);

        PeopleOrder.OrdersReview(By(PeopleSortColumn.Name)).Should().BeTrue();
        PeopleOrder.OrdersReview(By(PeopleSortColumn.Gri)).Should().BeTrue();
        PeopleOrder.OrdersReview(By(PeopleSortColumn.Glucose)).Should().BeFalse();
        PeopleOrder.OrdersReview(By(PeopleSortColumn.GoalsMet)).Should().BeFalse();

        PeopleOrder.NeedsItems(PeopleQuery.Empty).Should().BeFalse();
        PeopleOrder.NeedsItems(new PeopleQuery(null, null, By(PeopleSortColumn.Gri))).Should().BeFalse();
        PeopleOrder.NeedsItems(new PeopleQuery(null, null, By(PeopleSortColumn.Name))).Should().BeFalse();
        PeopleOrder.NeedsItems(new PeopleQuery(null, null, By(PeopleSortColumn.Alerts))).Should().BeTrue();
        PeopleOrder.NeedsItems(new PeopleQuery(null, [Filter(PeopleFilterKind.Flagged)], null)).Should().BeTrue();
        PeopleOrder.NeedsItems(new PeopleQuery(null, null, By(PeopleSortColumn.GoalsNotMet))).Should().BeTrue();
        PeopleOrder.NeedsItems(new PeopleQuery(null, [Filter(PeopleFilterKind.GoalNotMet)], null)).Should().BeTrue();
        PeopleOrder.NeedsItems(new PeopleQuery(null, [Filter(PeopleFilterKind.NoGoals)], null)).Should().BeTrue();
    }

    private static PeopleFilter Filter(PeopleFilterKind kind) => new(kind, null, null, null, null, null, null, null, null, null);

    private static List<TenantOverviewItem> Ordered(List<TenantOverviewItem> items, PeopleSort? sort) =>
        Ordered(items, new PeopleQuery(null, null, sort));

    private static List<TenantOverviewItem> Ordered(List<TenantOverviewItem> items, PeopleQuery query)
    {
        var ordered = items.ToList();
        ordered.Sort((a, b) => PeopleOrder.Compare(a, b, query, Now));
        return ordered;
    }

    private static readonly TenantReviewThresholds DefaultThresholds = TenantOverviewService.ThresholdsOf(TargetGroups.Default);

    private static List<TenantReviewPerson> ReviewOrdered(List<TenantReviewPerson> people, PeopleSort sort)
    {
        var ordered = people.ToList();
        ordered.Sort((a, b) => PeopleOrder.CompareReview(a, b, sort));
        return ordered;
    }

    /// <summary>A person whose GRI and wear tie every other's, with the figures the review tie-breaks read.</summary>
    private static TenantReviewPerson Tied(string name, double? inRange, double? below, double? above) =>
        new(Guid.NewGuid(), name, name, null, new TenantReviewStatistics(
            inRange is { } target ? new TimeInRangePercentages { Target = target } : null,
            null, null, 50, null, null, TargetGroups.Default, DefaultThresholds, below, null, above, null, 30));

    /// <summary>An item whose <paramref name="column"/> holds <paramref name="value"/>, or nothing when it is null.</summary>
    private static TenantOverviewItem Item(string name, PeopleSortColumn column, double? value, bool flagged = false) =>
        new(
            Guid.NewGuid(), name, name,
            column == PeopleSortColumn.ReadingAge && value is { } age ? Now.AddSeconds(-age) : null,
            column == PeopleSortColumn.Glucose && value is { } mgdl ? new TenantOverviewReading(mgdl, null, null, null, Now) : null,
            GlucoseStatus.InRange,
            new TenantOverviewThresholds(55, 70, 180, 250),
            column == PeopleSortColumn.Alerts && value is { } alerts ? (int)alerts : null,
            null,
            [],
            column switch
            {
                PeopleSortColumn.Iob => new TenantOverviewTherapy(value ?? 0, value is not null, 0, false),
                PeopleSortColumn.Cob => new TenantOverviewTherapy(0, false, value ?? 0, value is not null),
                _ => null,
            },
            column switch
            {
                PeopleSortColumn.Reservoir when value is { } units => new TenantOverviewDevices(units, Now, null, null),
                PeopleSortColumn.PumpBattery when value is { } percent => new TenantOverviewDevices(null, null, (int)percent, Now),
                _ => null,
            },
            null,
            flagged ? [new TenantOverviewAttention(TenantOverviewAttentionKind.GlucoseOutOfRange, NotificationUrgency.Hazard)] : [],
            null);

    /// <summary>A review person whose <paramref name="column"/> holds <paramref name="value"/>, or nothing when it is null.</summary>
    private static TenantReviewPerson Person(string name, PeopleSortColumn column, double? value) =>
        new(
            Guid.NewGuid(), name, name, null,
            new TenantReviewStatistics(
                column == PeopleSortColumn.TimeInRange && value is { } target ? new TimeInRangePercentages { Target = target } : null,
                column == PeopleSortColumn.Gmi ? value : null,
                column == PeopleSortColumn.Cv ? value : null,
                column == PeopleSortColumn.Wear ? value : null,
                null,
                column == PeopleSortColumn.TimeInRangeChange ? value : null,
                TargetGroups.Default,
                DefaultThresholds,
                column == PeopleSortColumn.TimeBelow ? value : null,
                column == PeopleSortColumn.TimeVeryLow ? value : null,
                column == PeopleSortColumn.TimeAbove ? value : null,
                column == PeopleSortColumn.TimeVeryHigh ? value : null,
                column == PeopleSortColumn.Gri ? value : null));
}
