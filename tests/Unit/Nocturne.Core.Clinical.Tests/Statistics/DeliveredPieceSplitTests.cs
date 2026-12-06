using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class DeliveredPieceSplitTests
{
    private static readonly DateTime Start = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static TempBasal Piece(double hours, double? rate, double? scheduled, TempBasalOrigin origin) => new()
    {
        StartTimestamp = Start,
        EndTimestamp = Start.AddHours(hours),
        Rate = rate,
        ScheduledRate = scheduled,
        Origin = origin,
    };

    [Fact]
    public void AnExtendedBolusPieceKeepsTheSchedulePartAsBasalAndTheExcessAsBolus() =>
        DeliveredPieceSplit.Of(Piece(2, 2.0, 1.0, TempBasalOrigin.ExtendedBolus))
            .Should().Be(new DeliveredPieceSplit(4.0, 2.0, 0, 2.0, true));

    [Fact]
    public void AnExtendedBolusBelowItsScheduleHasNoBolus() =>
        DeliveredPieceSplit.Of(Piece(2, 0.5, 1.0, TempBasalOrigin.ExtendedBolus))
            .Should().Be(new DeliveredPieceSplit(1.0, 1.0, 0, 0, true));

    [Fact]
    public void AnAlgorithmTempAboveItsScheduleAddsTheExcessToAdditionalBasal() =>
        DeliveredPieceSplit.Of(Piece(1, 1.5, 1.0, TempBasalOrigin.Algorithm))
            .Should().Be(new DeliveredPieceSplit(1.5, 1.0, 0.5, 0, true));

    [Fact]
    public void ATempBelowItsScheduleReducesTheScheduledPartOnly() =>
        DeliveredPieceSplit.Of(Piece(2, 0.5, 1.0, TempBasalOrigin.Manual))
            .Should().Be(new DeliveredPieceSplit(1.0, 1.0, 0, 0, true));

    [Fact]
    public void AScheduledPieceIsAllScheduledBasal() =>
        DeliveredPieceSplit.Of(Piece(1, 1.0, null, TempBasalOrigin.Scheduled))
            .Should().Be(new DeliveredPieceSplit(1.0, 1.0, 0, 0, true));

    [Fact]
    public void APieceWithNoScheduleInForceHasNoSplitAndAllOfItIsBasal()
    {
        var split = DeliveredPieceSplit.Of(Piece(2, 2.0, null, TempBasalOrigin.ExtendedBolus));

        split.Should().Be(new DeliveredPieceSplit(4.0, 0, 0, 0, false));
        split.Basal.Should().Be(4.0);
    }

    [Fact]
    public void APieceWithNoRateHasNoInsulin() =>
        DeliveredPieceSplit.Of(Piece(1, null, 1.0, TempBasalOrigin.Algorithm)).Insulin.Should().Be(0);
}
