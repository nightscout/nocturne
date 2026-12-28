using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Glucose;

[Trait("Category", "Unit")]
public class GlucoseStatusClassifierTests
{
    private static readonly TenantOverviewThresholds Defaults = new(55, 80, 180, 260);

    // ---- threshold resolution ----

    private static GlucoseStatusClassifier NewClassifier() =>
        new(new ConfigurationBuilder().Build(), NullLogger<GlucoseStatusClassifier>.Instance);

    private static AlertRuleSnapshot Rule(
        AlertConditionType type, string conditionParams, AlertRuleSeverity severity) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "rule", type, conditionParams, severity, "{}", 0, false, null);

    [Fact]
    public async Task ResolveThresholds_noRules_returnsTheConfiguredDefaults()
    {
        var classifier = NewClassifier();

        var resolved = await ResolveAsync(classifier, targets: null);

        resolved.Should().Be(classifier.Defaults);
        resolved.Should().Be(Defaults, "the fixture's defaults mirror the configured constants");
    }

    [Fact]
    public async Task ResolveThresholds_readsOnlyThresholdRulesAndSkipsOnesItCannotParse()
    {
        var resolved = await ResolveAsync(NewClassifier(), targets: null,
            Rule(AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value":65}""", AlertRuleSeverity.Warning),
            Rule(AlertConditionType.Threshold, """{"schema_version":2,"operator":">","value":220}""", AlertRuleSeverity.Warning),
            Rule(AlertConditionType.Threshold, "not json", AlertRuleSeverity.Critical),
            Rule(AlertConditionType.Threshold, """{"schema_version":2,"value":300}""", AlertRuleSeverity.Critical),
            Rule(AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value_from":{"fact":"target_low"}}""", AlertRuleSeverity.Critical),
            Rule(AlertConditionType.RateOfChange, """{"schema_version":2,"operator":"<=","value":-2}""", AlertRuleSeverity.Critical));

        resolved.Should().Be(new TenantOverviewThresholds(55, 65, 220, 260));
    }

    private static Task<TenantOverviewThresholds> ResolveAsync(
        GlucoseStatusClassifier classifier, ITargetRangeResolver? targets, params AlertRuleSnapshot[] rules) =>
        classifier.ResolveThresholdsAsync(rules, targets, Now, CancellationToken.None);

    private static Mock<ITargetRangeResolver> Targets((double Low, double High)? target)
    {
        var targets = new Mock<ITargetRangeResolver>(MockBehavior.Strict);
        targets.Setup(t => t.FindBGTargetRangeAsync(new DateTimeOffset(Now).ToUnixTimeMilliseconds(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(target);
        return targets;
    }

    private static AlertRuleSnapshot Threshold(string op, string limit, AlertRuleSeverity severity = AlertRuleSeverity.Warning) =>
        Rule(AlertConditionType.Threshold, $$"""{"schema_version":2,"operator":"{{op}}",{{limit}}}""", severity);

    private const string TargetLow = "\"value_from\":{\"fact\":\"target_low\"}";
    private const string TargetHigh = "\"value_from\":{\"fact\":\"target_high\"}";

    [Fact]
    public async Task ResolveThresholds_aTargetRuleAlone_takesTheTargetInEffect()
    {
        (await ResolveAsync(NewClassifier(), Targets((95, 140)).Object, Threshold("<", TargetLow)))
            .Should().Be(Defaults with { Low = 95 });
        (await ResolveAsync(NewClassifier(), Targets((95, 140)).Object, Threshold(">", TargetHigh)))
            .Should().Be(Defaults with { High = 140 });
    }

    [Fact]
    public async Task ResolveThresholds_addsTheOffsetOfATargetRule()
    {
        var resolved = await ResolveAsync(NewClassifier(), Targets((95, 140)).Object,
            Threshold("<", """ "value_from":{"fact":"target_low","offset":-30} """, AlertRuleSeverity.Critical),
            Threshold(">", """ "value_from":{"fact":"target_high","offset":100.5} """, AlertRuleSeverity.Critical));

        resolved.Should().Be(Defaults with { UrgentLow = 65, UrgentHigh = 240.5 });
    }

    [Theory]
    [InlineData(85, 95)]
    [InlineData(100, 100)]
    public async Task ResolveThresholds_aTargetRuleBesideANumber_mostConservativeWins(int number, double low)
    {
        var targets = Targets((95, 140));

        var resolved = await ResolveAsync(NewClassifier(), targets.Object,
            Threshold("<", $"\"value\":{number}"), Threshold("<", TargetLow), Threshold(">", TargetHigh));

        resolved.Should().Be(Defaults with { Low = low, High = 140 });
        targets.Verify(
            t => t.FindBGTargetRangeAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ResolveThresholds_withoutATarget_leavesOutTheTargetRuleOnly()
    {
        var failing = new Mock<ITargetRangeResolver>();
        failing.Setup(t => t.FindBGTargetRangeAsync(It.IsAny<long>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        foreach (var targets in new[] { null, Targets(null).Object, failing.Object })
        {
            (await ResolveAsync(NewClassifier(), targets, Threshold("<", TargetLow), Threshold(">", "\"value\":220")))
                .Should().Be(Defaults with { High = 220 });
        }
    }

    [Fact]
    public async Task ResolveThresholds_withoutATargetRule_readsNoTarget()
    {
        var targets = new Mock<ITargetRangeResolver>(MockBehavior.Strict);

        (await ResolveAsync(NewClassifier(), targets.Object, Threshold("<", "\"value\":65")))
            .Should().Be(Defaults with { Low = 65 });
    }

    [Fact]
    public void ResolveThresholds_noRules_returnsDefaults()
    {
        GlucoseStatusClassifier.ResolveThresholds(Defaults, []).Should().Be(Defaults);
    }

    [Fact]
    public void ResolveThresholds_overridesEachBucketFromRules()
    {
        var resolved = GlucoseStatusClassifier.ResolveThresholds(Defaults,
        [
            ("below", 60, AlertRuleSeverity.Critical),
            ("below", 90, AlertRuleSeverity.Warning),
            ("above", 170, AlertRuleSeverity.Warning),
            ("above", 250, AlertRuleSeverity.Critical),
        ]);

        resolved.Should().Be(new TenantOverviewThresholds(60, 90, 170, 250));
    }

    [Fact]
    public void ResolveThresholds_infoSeverityFillsTheNonUrgentBuckets()
    {
        var resolved = GlucoseStatusClassifier.ResolveThresholds(Defaults,
        [
            ("below", 85, AlertRuleSeverity.Info),
            ("above", 190, AlertRuleSeverity.Info),
        ]);

        resolved.Should().Be(new TenantOverviewThresholds(55, 85, 190, 260));
    }

    [Fact]
    public void ResolveThresholds_multipleRulesInABucket_mostConservativeWins()
    {
        var resolved = GlucoseStatusClassifier.ResolveThresholds(Defaults,
        [
            // below: highest value is most conservative
            ("below", 70, AlertRuleSeverity.Warning),
            ("below", 85, AlertRuleSeverity.Warning),
            // above: lowest value is most conservative
            ("above", 200, AlertRuleSeverity.Warning),
            ("above", 170, AlertRuleSeverity.Warning),
        ]);

        resolved.Low.Should().Be(85);
        resolved.High.Should().Be(170);
    }

    private static GlucoseStatus StatusOf(
        double mgdl, params (string Direction, double Value, AlertRuleSeverity Severity)[] rules) =>
        GlucoseStatusClassifier.Classify(
            mgdl, Now.AddMinutes(-1), null, GlucoseStatusClassifier.ResolveThresholds(Defaults, rules), StaleAfter, Now);

    [Theory]
    [InlineData("below", 95, 94, GlucoseStatus.UrgentLow)]
    [InlineData("below", 95, 95, GlucoseStatus.InRange)]
    [InlineData("above", 150, 151, GlucoseStatus.UrgentHigh)]
    [InlineData("above", 150, 150, GlucoseStatus.InRange)]
    [InlineData("below", 200, 190, GlucoseStatus.UrgentLow)]
    [InlineData("below", 200, 201, GlucoseStatus.High)]
    [InlineData("above", 75, 76, GlucoseStatus.UrgentHigh)]
    [InlineData("above", 75, 74, GlucoseStatus.Low)]
    public void ResolveThresholds_aCriticalRuleAloneInsideTheDefaultRange_showsItsReadingsAsUrgent(
        string direction, double limit, double mgdl, GlucoseStatus expected)
    {
        StatusOf(mgdl, (direction, limit, AlertRuleSeverity.Critical)).Should().Be(expected);
    }

    [Fact]
    public async Task ResolveThresholds_aCriticalTargetRuleAlone_showsItsReadingsAsUrgent()
    {
        (await ResolveAsync(NewClassifier(), Targets((95, 140)).Object,
                Threshold("<", TargetLow, AlertRuleSeverity.Critical), Threshold(">", TargetHigh, AlertRuleSeverity.Critical)))
            .Should().Be(new TenantOverviewThresholds(95, 95, 140, 140));
    }

    [Theory]
    [InlineData(80, GlucoseStatus.UrgentLow)]
    [InlineData(100, GlucoseStatus.InRange)]
    [InlineData(170, GlucoseStatus.UrgentHigh)]
    public void ResolveThresholds_aCriticalRuleInsideAWarningOne_wins(double mgdl, GlucoseStatus expected)
    {
        StatusOf(mgdl,
            ("below", 70, AlertRuleSeverity.Warning),
            ("below", 90, AlertRuleSeverity.Critical),
            ("above", 160, AlertRuleSeverity.Critical),
            ("above", 200, AlertRuleSeverity.Warning)).Should().Be(expected);
    }

    [Fact]
    public void ResolveThresholds_aWarningRuleOutsideTheConfiguredUrgentBound_movesThatBound()
    {
        GlucoseStatusClassifier.ResolveThresholds(Defaults,
                [("below", 50, AlertRuleSeverity.Warning), ("above", 300, AlertRuleSeverity.Warning)])
            .Should().Be(new TenantOverviewThresholds(50, 50, 300, 300));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(85.0, 175.0)]
    [InlineData(190.0, 60.0)]
    public void ResolveThresholds_keepsTheBoundsInOrder_whateverTheRules(double? low, double? high)
    {
        double[] limits = [40, 90, 170, 210, 400];
        foreach (var criticalLow in limits)
            foreach (var criticalHigh in limits)
            {
                List<(string, double, AlertRuleSeverity)> rules =
                    [("below", criticalLow, AlertRuleSeverity.Critical), ("above", criticalHigh, AlertRuleSeverity.Critical)];
                if (low is { } l) rules.Add(("below", l, AlertRuleSeverity.Warning));
                if (high is { } h) rules.Add(("above", h, AlertRuleSeverity.Warning));

                var (urgentLowBound, lowBound, highBound, urgentHighBound) =
                    GlucoseStatusClassifier.ResolveThresholds(Defaults, rules);

                new[] { urgentLowBound, lowBound, highBound, urgentHighBound }.Should().BeInAscendingOrder();
                urgentHighBound.Should().Be(criticalHigh);
                urgentLowBound.Should().Be(Math.Min(criticalLow, criticalHigh));
            }
    }

    [Fact]
    public void ResolveThresholds_invertedBand_lowIsClampedToHigh()
    {
        // A Warning "below 200" with default High=180 would put Low above High.
        var resolved = GlucoseStatusClassifier.ResolveThresholds(Defaults,
            [("below", 200, AlertRuleSeverity.Warning)]);

        resolved.Low.Should().Be(180);
        resolved.High.Should().Be(180);
        resolved.UrgentLow.Should().BeLessThanOrEqualTo(resolved.Low);

        // A reading of 190 must not classify Low.
        GlucoseStatusClassifier.Classify(190, Now.AddMinutes(-1), null, resolved, StaleAfter, Now)
            .Should().Be(GlucoseStatus.High);
    }

    [Fact]
    public void ResolveThresholds_readsOnlyTheExactDirection()
    {
        var resolved = GlucoseStatusClassifier.ResolveThresholds(Defaults,
            [("Below", 70, AlertRuleSeverity.Critical)]);

        resolved.Should().Be(Defaults);
    }

    // ---- classification ----

    private static readonly DateTime Now = new(2026, 07, 04, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan StaleAfter = NewClassifier().StaleAfter;

    private static GlucoseStatus ClassifyValue(double mgdl) =>
        GlucoseStatusClassifier.Classify(mgdl, Now.AddMinutes(-5), Now.AddMinutes(-5), Defaults, StaleAfter, Now);

    [Theory]
    [InlineData(54, GlucoseStatus.UrgentLow)]
    [InlineData(55, GlucoseStatus.Low)]        // boundary: not urgent
    [InlineData(79, GlucoseStatus.Low)]
    [InlineData(80, GlucoseStatus.InRange)]    // boundary: in range
    [InlineData(120, GlucoseStatus.InRange)]
    [InlineData(180, GlucoseStatus.InRange)]   // boundary: in range
    [InlineData(181, GlucoseStatus.High)]
    [InlineData(260, GlucoseStatus.High)]      // boundary: not urgent
    [InlineData(261, GlucoseStatus.UrgentHigh)]
    public void Classify_valueAgainstThresholds(double mgdl, GlucoseStatus expected)
    {
        ClassifyValue(mgdl).Should().Be(expected);
    }

    [Theory]
    [InlineData(0, GlucoseStatus.InRange)]
    [InlineData(11 * 60, GlucoseStatus.InRange)]
    [InlineData(12 * 60, GlucoseStatus.InRange)]
    [InlineData(12 * 60 + 1, GlucoseStatus.Stale)]
    [InlineData(25 * 60, GlucoseStatus.Stale)]
    public void Classify_aReadingIsStalePastTwelveMinutes(int ageSeconds, GlucoseStatus expected)
    {
        GlucoseStatusClassifier.Classify(120, Now.AddSeconds(-ageSeconds), null, Defaults, StaleAfter, Now)
            .Should().Be(expected);
    }

    [Fact]
    public void Classify_noReadingAndNoLastReadingAt_isUnknown()
    {
        GlucoseStatusClassifier.Classify(null, null, null, Defaults, StaleAfter, Now)
            .Should().Be(GlucoseStatus.Unknown);
    }

    [Fact]
    public void Classify_noReadingButStaleLastReadingAt_isStale()
    {
        GlucoseStatusClassifier.Classify(null, null, Now.AddHours(-2), Defaults, StaleAfter, Now)
            .Should().Be(GlucoseStatus.Stale);
    }

    [Fact]
    public void Classify_noReadingWithFreshLastReadingAt_isUnknown()
    {
        GlucoseStatusClassifier.Classify(null, null, Now.AddMinutes(-1), Defaults, StaleAfter, Now)
            .Should().Be(GlucoseStatus.Unknown);
    }
}
