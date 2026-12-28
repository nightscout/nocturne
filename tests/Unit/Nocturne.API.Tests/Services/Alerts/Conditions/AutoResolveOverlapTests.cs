using FluentAssertions;
using Nocturne.API.Services.Alerts.Conditions;
using static Nocturne.API.Services.Alerts.Conditions.AutoResolveOverlap;

namespace Nocturne.API.Tests.Services.Alerts.Conditions;

[Trait("Category", "Unit")]
public class AutoResolveOverlapTests
{
    private static readonly TargetRange[] Target80 = [new(80, 160)];

    private static string Fixed(string op, decimal value) =>
        $$$"""{"type":"threshold","threshold":{"operator":"{{{op}}}","value":{{{value}}}}}""";

    private static string FromTarget(string op, string fact, int offset = 0) =>
        $$$$"""{"type":"threshold","threshold":{"operator":"{{{{op}}}}","value_from":{"fact":"{{{{fact}}}}","offset":{{{{offset}}}}}}}""";

    private static string Group(string child) =>
        $$$"""{"type":"composite","composite":{"operator":"and","conditions":[{{{child}}}]}}""";

    [Theory]
    [InlineData("<", 70, "<", 80, true, "69 is below both")]
    [InlineData(">", 180, ">", 200, true, "201 is above both")]
    [InlineData("<", 85, ">", 70, true, "78 is below 85 and above 70")]
    [InlineData("<", 70, ">", 70, false, "70 meets neither")]
    [InlineData("<", 70, ">=", 70, false, "70 meets only the second")]
    [InlineData("<=", 70, ">=", 70, true, "70 meets both")]
    [InlineData("<", 70, ">", 85, false, "a gap between them")]
    [InlineData(">", 180, "<", 200, true, "190 is above 180 and below 200")]
    [InlineData(">", 180, "<", 180, false, "180 meets neither")]
    [InlineData("<", 70, "<", 60, true, "both hold low down")]
    [InlineData(">", 180, ">", 100, true, "both hold high up")]
    [InlineData("==", 70, ">", 60, true, "70 meets both")]
    [InlineData("==", 70, ">", 70, false, "70 does not pass 70")]
    public void Two_fixed_limits_overlap_where_one_value_meets_both(
        string op, int value, string resolveOp, int resolveValue, bool overlaps, string because) =>
        Between(Fixed(op, value), Fixed(resolveOp, resolveValue), []).Should().Be(overlaps, because);

    private static string Alert(string state, string id = "a") =>
        $$$"""{"type":"alert_state","alert_state":{"alert_id":"{{{id}}}","state":"{{{state}}}"} }""";

    private static string Not(string child) => $$$"""{"type":"not","not":{"child":{{{child}}} } }""";

    [Theory]
    [InlineData("delivered", "firing", "a", true)]
    [InlineData("delivered", "delivered", "a", false)]
    [InlineData("firing", "firing", "a", false)]
    [InlineData("delivered", "firing", "b", false)]
    public void A_wait_for_a_delivery_overlaps_a_close_while_that_alert_only_fires(
        string waits, string closes, string closedBy, bool overlaps)
    {
        Between(Group(Not(Alert(waits))), Group(Alert(closes, closedBy)), []).Should().Be(overlaps);
        Between(Group(Alert(waits)), Group(Alert(closes, closedBy)), []).Should().BeFalse("the condition does not wait");
        Between(Group(Not(Alert(waits))), Group(Not(Alert(closes, closedBy))), []).Should().BeFalse("it closes when the other alert ends");
    }

    [Fact]
    public void A_limit_between_whole_numbers_overlaps() =>
        Between(Fixed("<", 70.3m), Fixed(">", 70.1m), []).Should().BeTrue();

    [Theory]
    [InlineData(15, true)]
    [InlineData(-10, false)]
    [InlineData(-9, true)]
    public void A_target_limit_is_read_in_the_ranges_of_the_profile(int offset, bool overlaps) =>
        Between(FromTarget("<", "target_low", offset), Fixed(">", 70), Target80).Should().Be(overlaps);

    [Fact]
    public void One_entry_of_the_schedule_that_overlaps_is_enough() =>
        Between(FromTarget("<", "target_low"), Fixed(">", 70), [new(70, 180), new(80, 180)]).Should().BeTrue();

    [Fact]
    public void Two_limits_on_the_target_compare_whatever_the_profile_says()
    {
        foreach (var targets in new TargetRange[][] { [], Target80 })
        {
            Between(FromTarget("<", "target_low", 15), FromTarget(">", "target_low"), targets).Should().BeTrue();
            Between(FromTarget("<", "target_low"), FromTarget(">", "target_low"), targets).Should().BeFalse();
            Between(FromTarget("<", "target_low"), FromTarget(">", "target_high"), targets).Should().BeFalse();
        }
    }

    [Fact]
    public void A_group_of_one_and_a_wait_are_read_through()
    {
        var wait = $$$"""{"type":"sustained","sustained":{"minutes":15,"child":{{{Fixed("<", 85)}}}}}""";

        Between(Group(wait), Group(Fixed(">", 70)), []).Should().BeTrue();
        Between(Group(wait), Group(Fixed(">", 85)), []).Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"type":"composite","composite":{"operator":"and","conditions":[{"type":"threshold","threshold":{"operator":"<","value":85}},{"type":"iob","iob":{"operator":">","value":2}}]}}""")]
    [InlineData("""{"type":"not","not":{"child":{"type":"threshold","threshold":{"operator":">","value":85}}}}""")]
    [InlineData("""{"type":"iob","iob":{"operator":"<","value":85}}""")]
    [InlineData("""{"type":"threshold","threshold":{"operator":"<"}}""")]
    [InlineData("""{"type":"threshold","threshold":{"operator":"<","value":"85"}}""")]
    [InlineData("""{"type":"threshold"}""")]
    [InlineData("null")]
    [InlineData("not json")]
    public void Any_other_shape_is_not_judged(string condition)
    {
        Between(condition, Fixed(">", 70), []).Should().BeFalse();
        Between(Fixed(">", 70), condition, []).Should().BeFalse();
    }

    /// <summary>What the suggestion gives never overlaps the threshold it is for.</summary>
    [Theory]
    [InlineData("<")]
    [InlineData("<=")]
    [InlineData(">")]
    [InlineData(">=")]
    public void The_suggestion_never_overlaps(string op)
    {
        foreach (var condition in new[] { Fixed(op, 85), FromTarget(op, "target_low", 15) })
            Between(condition, AutoResolveSuggestion.For(condition)!, Target80).Should().BeFalse();
    }
}
