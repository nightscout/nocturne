using FluentAssertions;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Core.Clinical.Tests.Treatments;

public class SettledInsulinActivityTests
{
    private const long Tick = 10_000;
    private const long Reach = 1_000;

    /// <summary>What a second tick gets for the instant a first one asked for: 1 when kept, 2 when calculated again.</summary>
    private static double? SecondValue(long instant, double? dia = 4, bool known = true)
    {
        var therapy = new TherapySnapshot(dia, 20, null, null, 0, null, null);
        var settled = new SettledInsulinActivity(Reach);
        settled.At(instant, Tick, therapy, () => (known, 1));
        return settled.At(instant, Tick, therapy, () => (true, 2)).Value;
    }

    [Theory]
    [InlineData(Tick, 1)]
    [InlineData(Tick - Reach, 1)]
    [InlineData(Tick + 1, 2)]
    [InlineData(Tick - Reach - 1, 2)]
    public void Keeps_OnlyWithinReachOfTheTick(long instant, double expected) =>
        SecondValue(instant).Should().Be(expected);

    [Fact]
    public void NoActionTime_CalculatesAgain() =>
        SecondValue(Tick, dia: null).Should().Be(2);

    [Fact]
    public void UnknownActivity_CalculatesAgain() =>
        SecondValue(Tick, known: false).Should().Be(2);
}
