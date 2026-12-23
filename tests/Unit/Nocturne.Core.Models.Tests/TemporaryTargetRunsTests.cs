using FluentAssertions;
using Xunit;

namespace Nocturne.Core.Models.Tests;

/// <summary>A temporary target runs to its own end or to the next target or cancel, whichever is first.</summary>
[Trait("Category", "Unit")]
public class TemporaryTargetRunsTests
{
    private static readonly DateTime Start = new(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);

    private static StateSpan Span(
        string id, int startMinute, int? endMinute, string state = "Active",
        StateSpanCategory category = StateSpanCategory.TemporaryTarget) => new()
        {
            Id = id,
            Category = category,
            State = state,
            StartTimestamp = Start.AddMinutes(startMinute),
            EndTimestamp = endMinute is { } end ? Start.AddMinutes(end) : null,
        };

    private static IEnumerable<(string? Id, double? EndMinute)> Runs(params StateSpan[] spans) =>
        TemporaryTargetRuns.Of(spans).Select(r => (r.Span.Id, r.EndMills is { } end ? (end - Start.ToMills()) / 60_000d : (double?)null));

    [Theory]
    [InlineData("Cancelled")]
    [InlineData("cancelled")]
    public void ACancelEndsTheTargetBeforeItAndIsNoTarget(string state)
    {
        Runs(Span("target", 0, 60), Span("cancel", 20, null, state)).Should().Equal(("target", 20d));
    }

    [Fact]
    public void TheNextTargetEndsTheOneBeforeIt()
    {
        Runs(Span("second", 30, 90), Span("first", 0, 60)).Should().Equal(("first", 30d), ("second", 90d));
    }

    [Fact]
    public void ATargetThatEndedBeforeTheCancelKeepsItsOwnEnd()
    {
        Runs(Span("target", 0, 10), Span("cancel", 20, null, "Cancelled")).Should().Equal(("target", 10d));
    }

    [Fact]
    public void ATargetSetAfterACancelRuns()
    {
        Runs(Span("first", 0, 60), Span("cancel", 20, null, "Cancelled"), Span("second", 25, 85))
            .Should().Equal(("first", 20d), ("second", 85d));
    }

    [Fact]
    public void ACancelAtTheStartOfATargetDoesNotEndIt()
    {
        Runs(Span("first", 0, 60), Span("cancel", 20, null, "Cancelled"), Span("second", 20, 80))
            .Should().Equal(("first", 20d), ("second", 80d));
    }

    [Fact]
    public void TargetsAtOneStartKeepTheirOwnEndsUntilTheNextStartCutsThem()
    {
        Runs(Span("short", 0, 10), Span("long", 0, 60)).Should().Equal(("short", 10d), ("long", 60d));
        Runs(Span("short", 0, 10), Span("long", 0, 60), Span("cancel", 20, null, "Cancelled"))
            .Should().Equal(("short", 10d), ("long", 20d));
    }

    [Fact]
    public void AnOpenTargetIsEndedByTheNext()
    {
        Runs(Span("open", 0, null), Span("next", 30, 60)).Should().Equal(("open", 30d), ("next", 60d));
    }

    [Fact]
    public void AnOpenTargetNothingEndedHasNoEnd()
    {
        Runs(Span("target", 0, null)).Should().Equal(("target", (double?)null));
    }

    [Fact]
    public void ASpanOfAnotherCategoryEndsNoTargetAndIsNone()
    {
        Runs(Span("target", 0, 60), Span("override", 20, 40, category: StateSpanCategory.Override))
            .Should().Equal(("target", 60d));
    }
}
