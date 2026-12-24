using FluentAssertions;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Clinical.Tests.Treatments;

public class SettledInsulinActivityTests
{
    private const long Tick = 10_000;
    private const long Reach = 1_000;

    private static TherapySnapshot Snapshot(double? dia = 4) => new(dia, 20, null, null, 0, null, null);

    /// <summary>What a second tick gets for the instant a first one asked for: 1 when kept, 2 when calculated again.</summary>
    private static double? SecondValue(
        long instant, TherapySnapshot first, TherapySnapshot second, bool known = true)
    {
        var settled = new SettledInsulinActivity(Reach);
        settled.At(instant, Tick, first, _ => (known, 1));
        return settled.At(instant, Tick, second, _ => (true, 2)).Value;
    }

    [Theory]
    [InlineData(Tick, 1)]
    [InlineData(Tick - Reach, 1)]
    [InlineData(Tick + 1, 2)]
    [InlineData(Tick - Reach - 1, 2)]
    public void Keeps_OnlyWithinReachOfTheTick(long instant, double expected)
    {
        var snapshot = Snapshot();
        SecondValue(instant, snapshot, snapshot).Should().Be(expected);
    }

    [Fact]
    public void OtherSettings_CalculateAgain() =>
        SecondValue(Tick, Snapshot(), Snapshot()).Should().Be(2);

    [Fact]
    public void NoActionTime_CalculatesAgain()
    {
        var snapshot = Snapshot(dia: null);
        SecondValue(Tick, snapshot, snapshot).Should().Be(2);
    }

    [Fact]
    public void UnknownActivity_CalculatesAgain()
    {
        var snapshot = Snapshot();
        SecondValue(Tick, snapshot, snapshot, known: false).Should().Be(2);
    }
}
