using System.Text.Json;
using FluentAssertions;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Core.Models.Tests.Alerts;

[Trait("Category", "Unit")]
public class AlertPresetsTests
{
    [Fact]
    public void EveryPresetHasItsOwnId()
    {
        AlertPresets.All.Select(p => p.Id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void EveryStarterKindIsOnePreset()
    {
        foreach (var kind in Enum.GetValues<StarterAlertKind>())
            AlertPresets.Starter(kind).StarterKind.Should().Be(kind);
    }

    [Fact]
    public void TheStartersAreInTheOrderOfTheirKinds()
    {
        AlertPresets.All.Where(p => p.StarterKind is not null).Select(p => p.StarterKind)
            .Should().BeInAscendingOrder();
    }

    [Fact]
    public void APresetHasAConditionOrReadsOnlyATracker()
    {
        foreach (var preset in AlertPresets.All)
        {
            if (preset.ConditionType is null)
            {
                preset.ConditionParams.Should().BeNull(preset.Id);
                preset.TrackerCategories.Should().NotBeEmpty(preset.Id);
                preset.TrackerOnlyAgeHours.Should().BePositive(preset.Id);
                continue;
            }

            preset.TrackerOnlyAgeHours.Should().BeNull(preset.Id);
            using var json = JsonDocument.Parse(preset.ConditionParams!);
            json.RootElement.ValueKind.Should().Be(JsonValueKind.Object, preset.Id);
        }
    }

    [Fact]
    public void AStarterThatIsAGlucoseLevelClosesOnTheOtherSideOfIt()
    {
        AlertPresets.All
            .Where(p => p.StarterKind is not null && p.ConditionType == AlertConditionType.Threshold)
            .Should().OnlyContain(p => p.AutoResolve);
    }

    [Theory]
    [InlineData(AlertConditionType.Predicted)]
    [InlineData(AlertConditionType.RateOfChange)]
    [InlineData(AlertConditionType.SignalLoss)]
    [InlineData(AlertConditionType.LoopStale)]
    public void AConditionWithNoOppositeDoesNotCloseOnOne(AlertConditionType type)
    {
        AlertPresets.All.Where(p => p.ConditionType == type)
            .Should().NotBeEmpty().And.OnlyContain(p => !p.AutoResolve);
    }

    [Fact]
    public void APresetOfAnyOtherConditionClosesOnTheOpposite()
    {
        AlertPresets.All
            .Where(p => p.ConditionType is not (AlertConditionType.Predicted or AlertConditionType.RateOfChange
                or AlertConditionType.SignalLoss or AlertConditionType.LoopStale))
            .Should().NotBeEmpty().And.OnlyContain(p => p.AutoResolve);
    }

    [Fact]
    public void OnlyAGlucoseLevelOrARateCanWait()
    {
        AlertPresets.All.Should().OnlyContain(p =>
            p.CanWait == (p.ConditionType == AlertConditionType.Threshold || p.ConditionType == AlertConditionType.RateOfChange));
    }

    [Theory]
    [InlineData(StarterAlertKind.UrgentLow, "<", 54)]
    [InlineData(StarterAlertKind.Low, "<", 70)]
    [InlineData(StarterAlertKind.High, ">", 250)]
    public void AThresholdStarterReadsItsOperatorAndLevel(StarterAlertKind kind, string @operator, int mgdl)
    {
        var condition = AlertPresets.StarterThreshold(kind);

        condition.Operator.Should().Be(@operator);
        condition.Value.Should().Be(mgdl);
    }

    [Fact]
    public void TheNoReadingsStarterReadsItsTimeout() =>
        AlertPresets.StarterSignalLoss(StarterAlertKind.NoReadings).TimeoutMinutes.Should().Be(20);

    [Fact]
    public void AStarterIsReadOnlyAsItsOwnConditionType()
    {
        var threshold = () => AlertPresets.StarterThreshold(StarterAlertKind.NoReadings);
        var signalLoss = () => AlertPresets.StarterSignalLoss(StarterAlertKind.Low);

        threshold.Should().Throw<ArgumentException>().WithMessage("*NoReadings*Threshold*");
        signalLoss.Should().Throw<ArgumentException>().WithMessage("*Low*SignalLoss*");
    }

    [Theory]
    [InlineData("urgent_low")]
    [InlineData("urgent_low_soon")]
    public void AnUrgentLowPresetReadsTheConsensusVeryLowEdge(string id)
    {
        var preset = AlertPresets.All.Single(p => p.Id == id);

        using var json = JsonDocument.Parse(preset.ConditionParams!);

        json.RootElement.GetProperty("value").GetDouble().Should().Be(GlucoseConstants.VeryLowMgdl);
    }

    [Theory]
    [InlineData("rising_fast", ">", 1)]
    [InlineData("falling_fast", "<", -1)]
    public void AFastPresetFiresOnlyBeyondTheDoubleArrowRate(string id, string comparison, int sign)
    {
        var preset = AlertPresets.All.Single(p => p.Id == id);

        using var json = JsonDocument.Parse(preset.ConditionParams!);

        json.RootElement.GetProperty("operator").GetString().Should().Be(comparison);
        json.RootElement.GetProperty("value").GetDecimal().Should().Be(sign * GlucoseConstants.DoubleArrowMgdlPerMinute);
    }

    [Fact]
    public void ARateBodyWritesANegativeRateAsJsonInACultureWithAUnicodeMinusSign()
    {
        using var _ = new CultureScope("sv-SE");
        using var json = JsonDocument.Parse(AlertPresets.RateBody("<", -3.0m));

        json.RootElement.GetProperty("value").GetDecimal().Should().Be(-3.0m);
    }

    /// <summary>A preset linked over an unrelated one would silence it: an open high would keep a low quiet.</summary>
    [Fact]
    public void OnlyTheUrgentLowSupersedesOthersAndOnlyTheLowsBelowIt()
    {
        var links = from higher in AlertPresets.All
                    from lower in AlertPresets.All
                    where AlertPresets.Supersedes(higher.Id, lower.Id)
                    select (higher.Id, lower.Id);

        links.Should().BeEquivalentTo([("urgent_low", "low"), ("urgent_low", "urgent_low_soon")]);
    }

    [Fact]
    public void OnlyTheIdOfAPresetNamesOne()
    {
        AlertPresets.All.Should().OnlyContain(p => AlertPresets.Exists(p.Id));
        AlertPresets.Exists("not_a_preset").Should().BeFalse();
    }
}
