using FluentAssertions;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests;

public class PumpSuspensionsTests
{
    private static readonly DateTime Start = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private const long Hour = 60 * 60 * 1000;
    private static readonly long T0 = new DateTimeOffset(Start).ToUnixTimeMilliseconds();

    private static StateSpan Span(
        double fromHours, double? toHours, string state = nameof(PumpModeState.Suspended),
        StateSpanCategory category = StateSpanCategory.PumpMode, string? id = null) => new()
        {
            Id = id ?? Guid.NewGuid().ToString(),
            Category = category,
            State = state,
            StartTimestamp = Start.AddHours(fromHours),
            EndTimestamp = toHours is { } h ? Start.AddHours(h) : null,
        };

    private static List<(double From, double To)> Hours(IEnumerable<TempBasal> pieces) =>
        [.. pieces.Select(p => ((p.StartMills - T0) / (double)Hour, (p.EndMills!.Value - T0) / (double)Hour))];

    [Fact]
    public void EachSuspension_IsAZeroRateSuspendedTempBasalCarryingItsSpansId()
    {
        var id = Guid.NewGuid();

        var piece = PumpSuspensions.Of([Span(1, 2, id: id.ToString())]).Until(T0 + 24 * Hour).Single();

        (piece.Id, piece.Rate, piece.Origin).Should().Be((id, 0.0, TempBasalOrigin.Suspended));
        Hours([piece]).Should().Equal((1, 2));
    }

    [Fact]
    public void ASpanWhoseIdIsNotAGuid_KeepsItsTime_WithAnEmptyId()
    {
        var piece = PumpSuspensions.Of([Span(1, 2, id: "pump-suspended:42")]).Until(T0 + 24 * Hour).Single();

        piece.Id.Should().Be(Guid.Empty);
        Hours([piece]).Should().Equal((1, 2));
    }

    [Fact]
    public void OnlyThePumpModeSpansOnTheSuspensionLineCount()
    {
        PumpSuspensions.Of(
            [
                Span(1, 2, nameof(PumpModeState.Manual)),
                Span(1, 2, nameof(PumpModeState.Automatic)),
                Span(1, 2, category: StateSpanCategory.Override),
            ])
            .Until(T0 + 24 * Hour).Should().BeEmpty();
    }

    [Fact]
    public void TheSuspensions_ComeInStartOrder()
    {
        Hours(PumpSuspensions.Of([Span(5, 6), Span(1, 2), Span(3, 4)]).Until(T0 + 24 * Hour))
            .Should().Equal((1, 2), (3, 4), (5, 6));
    }

    [Fact]
    public void NoSuspensionRunsPastUntil_AndOneStillOpenRunsToIt()
    {
        Hours(PumpSuspensions.Of([Span(1, 5), Span(2, null)]).Until(T0 + 3 * Hour))
            .Should().Equal((1, 3), (2, 3));
    }

    [Fact]
    public void AnOpenSuspensionBegunThirtyHoursBeforeUntil_WithholdsBasalForExactlyTheLongestTempBasal()
    {
        Hours(PumpSuspensions.Of([Span(0, null)]).Until(T0 + 30 * Hour)).Should().Equal((0, 24));
    }

    [Fact]
    public void AnOpenSuspensionBegunTwoHoursBeforeUntil_RunsToUntil()
    {
        Hours(PumpSuspensions.Of([Span(28, null)]).Until(T0 + 30 * Hour)).Should().Equal((28, 30));
    }

    [Fact]
    public void AClosedSuspensionLongerThanTheLongestTempBasal_IsNotCut()
    {
        Hours(PumpSuspensions.Of([Span(0, 30)]).Until(T0 + 40 * Hour)).Should().Equal((0, 30));
    }

    [Fact]
    public void ASuspensionThatStartsAtOrAfterUntil_GivesNoPiece()
    {
        PumpSuspensions.Of([Span(3, null), Span(4, 5)]).Until(T0 + 3 * Hour).Should().BeEmpty();
    }

    [Fact]
    public void None_HasNoSuspension()
    {
        PumpSuspensions.None.Until(long.MaxValue).Should().BeEmpty();
    }
}
