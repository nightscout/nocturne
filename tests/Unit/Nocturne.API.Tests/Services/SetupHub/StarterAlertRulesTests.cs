using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.SetupHub;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.SetupHub;

[Trait("Category", "Unit")]
public class StarterAlertRulesTests
{
    private static readonly RuleScopeClassifier Classifier = new(NullLogger<RuleScopeClassifier>.Instance);

    [Theory]
    [InlineData(StarterAlertKind.UrgentLow, "<", 60, ">")]
    [InlineData(StarterAlertKind.Low, "<", 80, ">")]
    [InlineData(StarterAlertKind.High, ">", 200, "<")]
    public void AThresholdRuleHoldsTheLevelGivenAndResolvesOnTheOtherSideOfIt(
        StarterAlertKind kind, string @operator, int mgdl, string resolveOperator)
    {
        var rule = StarterAlertRules.Build(kind, mgdl, AlertRouting.ToYou, Classifier, true, []).Rule;

        ConditionTreeEquality.Same(
            rule.ConditionParams,
            ConditionSchema.Stamp($$"""{"operator":"{{@operator}}","value":{{mgdl}}}""")).Should().BeTrue();
        rule.AutoResolveEnabled.Should().BeTrue();
        var resolve = System.Text.Json.JsonDocument.Parse(rule.AutoResolveParams!).RootElement.GetProperty("threshold");
        resolve.GetProperty("operator").GetString().Should().Be(resolveOperator);
        resolve.GetProperty("value").GetDecimal().Should().Be(mgdl);
    }

    [Fact]
    public void ANoReadingsRuleIsThePresetAndNeverAutoResolves()
    {
        var rule = StarterAlertRules.Build(StarterAlertKind.NoReadings, 123, AlertRouting.ToYou, Classifier, true, []).Rule;

        rule.ConditionParams.Should().Be(AlertPresets.Starter(StarterAlertKind.NoReadings).ConditionParams);
        rule.AutoResolveEnabled.Should().BeFalse();
        rule.AutoResolveParams.Should().BeNull();
        StarterAlertRules.AutoResolveFor(StarterAlertKind.NoReadings, 123).Should().BeNull();
    }

    [Theory]
    [InlineData(StarterAlertKind.UrgentLow, AlertRouting.ToYou, true)]
    [InlineData(StarterAlertKind.Low, AlertRouting.ToYou, false)]
    [InlineData(StarterAlertKind.Low, AlertRouting.ToYouAsCaregiver, true)]
    [InlineData(StarterAlertKind.NoReadings, AlertRouting.ToYouAsCaregiver, true)]
    [InlineData(StarterAlertKind.High, AlertRouting.LeftForRecipient, false)]
    public void OnlyUrgentLowAndACaregiversRulesSoundThroughDoNotDisturb(
        StarterAlertKind kind, AlertRouting routing, bool throughDnd)
    {
        StarterAlertRules.Build(kind, 100, routing, Classifier, true, []).Rule.AllowThroughDnd.Should().Be(throughDnd);
    }

    [Fact]
    public void TheRuleCarriesItsKindPresetSwitchAndChannels()
    {
        var channels = new[] { new AlertRuleChannelWrite(ChannelType.InApp, "owner", null, null, null) };

        var rule = StarterAlertRules.Build(StarterAlertKind.High, 250, AlertRouting.ToYou, Classifier, false, channels);

        rule.StarterKind.Should().Be(StarterAlertKind.High);
        rule.Preset.Should().Be("high");
        rule.Rule.IsEnabled.Should().BeFalse();
        rule.Rule.SortOrder.Should().Be((int)StarterAlertKind.High);
        rule.Channels.Should().Equal(channels);
    }
}
