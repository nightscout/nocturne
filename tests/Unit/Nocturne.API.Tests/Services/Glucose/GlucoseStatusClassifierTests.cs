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
    private static readonly GlucoseStatusBounds DefaultBounds = NewClassifier().Defaults;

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

        resolved.Should().Be(classifier.Defaults.Thresholds);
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

    private static async Task<TenantOverviewThresholds> ResolveAsync(
        GlucoseStatusClassifier classifier, ITargetRangeResolver? targets, params AlertRuleSnapshot[] rules) =>
        (await classifier.ResolveThresholdsAsync(rules, targets, Now, CancellationToken.None)).Thresholds;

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
        GlucoseStatusClassifier.ResolveThresholds(DefaultBounds, []).Should().Be(DefaultBounds);
    }

    [Fact]
    public void ResolveThresholds_overridesEachBucketFromRules()
    {
        var resolved = GlucoseStatusClassifier.ResolveThresholds(DefaultBounds,
        [
            ("<", 60, AlertRuleSeverity.Critical),
            ("<", 90, AlertRuleSeverity.Warning),
            (">", 170, AlertRuleSeverity.Warning),
            (">", 250, AlertRuleSeverity.Critical),
        ]);

        resolved.Thresholds.Should().Be(new TenantOverviewThresholds(60, 90, 170, 250));
    }

    [Fact]
    public void ResolveThresholds_infoSeverityFillsTheNonUrgentBuckets()
    {
        var resolved = GlucoseStatusClassifier.ResolveThresholds(DefaultBounds,
        [
            ("<", 85, AlertRuleSeverity.Info),
            (">", 190, AlertRuleSeverity.Info),
        ]);

        resolved.Thresholds.Should().Be(new TenantOverviewThresholds(55, 85, 190, 260));
    }

    [Fact]
    public void ResolveThresholds_multipleRulesInABucket_mostConservativeWins()
    {
        var resolved = GlucoseStatusClassifier.ResolveThresholds(DefaultBounds,
        [
            // below: highest value is most conservative
            ("<", 70, AlertRuleSeverity.Warning),
            ("<", 85, AlertRuleSeverity.Warning),
            // above: lowest value is most conservative
            (">", 200, AlertRuleSeverity.Warning),
            (">", 170, AlertRuleSeverity.Warning),
        ]);

        resolved.Low.Mgdl.Should().Be(85);
        resolved.High.Mgdl.Should().Be(170);
    }

    private static GlucoseStatus StatusOf(
        double mgdl, params (string Operator, double Value, AlertRuleSeverity Severity)[] rules) =>
        GlucoseStatusClassifier.Classify(
            mgdl, Now.AddMinutes(-1), null, GlucoseStatusClassifier.ResolveThresholds(DefaultBounds, rules), StaleAfter, Now);

    [Theory]
    [InlineData("<", 95, 94, GlucoseStatus.UrgentLow)]
    [InlineData("<", 95, 95, GlucoseStatus.InRange)]
    [InlineData(">", 150, 151, GlucoseStatus.UrgentHigh)]
    [InlineData(">", 150, 150, GlucoseStatus.InRange)]
    [InlineData("<", 200, 190, GlucoseStatus.UrgentLow)]
    [InlineData("<", 200, 201, GlucoseStatus.High)]
    [InlineData(">", 75, 76, GlucoseStatus.UrgentHigh)]
    [InlineData(">", 75, 74, GlucoseStatus.Low)]
    public void ResolveThresholds_aCriticalRuleAloneInsideTheDefaultRange_showsItsReadingsAsUrgent(
        string @operator, double limit, double mgdl, GlucoseStatus expected)
    {
        StatusOf(mgdl, (@operator, limit, AlertRuleSeverity.Critical)).Should().Be(expected);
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
            ("<", 70, AlertRuleSeverity.Warning),
            ("<", 90, AlertRuleSeverity.Critical),
            (">", 160, AlertRuleSeverity.Critical),
            (">", 200, AlertRuleSeverity.Warning)).Should().Be(expected);
    }

    [Fact]
    public void ResolveThresholds_aWarningRuleOutsideTheConfiguredUrgentBound_movesThatBound()
    {
        GlucoseStatusClassifier.ResolveThresholds(DefaultBounds,
                [("<", 50, AlertRuleSeverity.Warning), (">", 300, AlertRuleSeverity.Warning)])
            .Thresholds.Should().Be(new TenantOverviewThresholds(50, 50, 300, 300));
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
                    [("<", criticalLow, AlertRuleSeverity.Critical), (">", criticalHigh, AlertRuleSeverity.Critical)];
                if (low is { } l) rules.Add(("<", l, AlertRuleSeverity.Warning));
                if (high is { } h) rules.Add((">", h, AlertRuleSeverity.Warning));

                var (urgentLowBound, lowBound, highBound, urgentHighBound) =
                    GlucoseStatusClassifier.ResolveThresholds(DefaultBounds, rules).Thresholds;

                new[] { urgentLowBound, lowBound, highBound, urgentHighBound }.Should().BeInAscendingOrder();
                urgentHighBound.Should().Be(criticalHigh);
                urgentLowBound.Should().Be(Math.Min(criticalLow, criticalHigh));
            }
    }

    [Fact]
    public void ResolveThresholds_invertedBand_lowIsClampedToHigh()
    {
        // A Warning "below 200" with default High=180 would put Low above High.
        var resolved = GlucoseStatusClassifier.ResolveThresholds(DefaultBounds,
            [("<", 200, AlertRuleSeverity.Warning)]);

        resolved.Low.Mgdl.Should().Be(180);
        resolved.High.Mgdl.Should().Be(180);
        resolved.UrgentLow.Mgdl.Should().BeLessThanOrEqualTo(resolved.Low.Mgdl);

        // A reading of 190 must not classify Low.
        GlucoseStatusClassifier.Classify(190, Now.AddMinutes(-1), null, resolved, StaleAfter, Now)
            .Should().Be(GlucoseStatus.High);
    }

    [Theory]
    [InlineData("==")]
    [InlineData("")]
    [InlineData("below")]
    public void ResolveThresholds_anOperatorOnNeitherSide_changesNothing(string @operator)
    {
        GlucoseStatusClassifier.ResolveThresholds(DefaultBounds, [(@operator, 100, AlertRuleSeverity.Critical)])
            .Should().Be(DefaultBounds);
    }

    [Theory]
    [InlineData("<=", 95, AlertRuleSeverity.Warning, GlucoseStatus.Low)]
    [InlineData("<=", 95, AlertRuleSeverity.Critical, GlucoseStatus.UrgentLow)]
    [InlineData(">=", 150, AlertRuleSeverity.Warning, GlucoseStatus.High)]
    [InlineData(">=", 150, AlertRuleSeverity.Critical, GlucoseStatus.UrgentHigh)]
    [InlineData("<", 95, AlertRuleSeverity.Warning, GlucoseStatus.InRange)]
    [InlineData(">", 150, AlertRuleSeverity.Warning, GlucoseStatus.InRange)]
    public void Classify_aReadingExactlyOnALimit_followsTheRule(
        string @operator, double limit, AlertRuleSeverity severity, GlucoseStatus expected)
    {
        StatusOf(limit, (@operator, limit, severity)).Should().Be(expected);
        StatusOf(limit + (@operator[0] == '<' ? 0.1 : -0.1), (@operator, limit, severity)).Should().Be(GlucoseStatus.InRange);
    }

    [Theory]
    [InlineData("<", "<=", 95, GlucoseStatus.Low)]
    [InlineData("<=", "<", 95, GlucoseStatus.Low)]
    [InlineData(">", ">=", 150, GlucoseStatus.High)]
    [InlineData(">=", ">", 150, GlucoseStatus.High)]
    public void Classify_twoRulesWithOneLimit_theOneThatIncludesItWins(
        string first, string second, double limit, GlucoseStatus expected)
    {
        StatusOf(limit, (first, limit, AlertRuleSeverity.Warning), (second, limit, AlertRuleSeverity.Warning)).Should().Be(expected);
    }

    [Theory]
    [InlineData("<", "<=", 95, GlucoseStatus.Low)]
    [InlineData("<=", "<", 95, GlucoseStatus.UrgentLow)]
    [InlineData(">", ">=", 150, GlucoseStatus.High)]
    [InlineData(">=", ">", 150, GlucoseStatus.UrgentHigh)]
    public void Classify_aCriticalAndAWarningRuleWithOneLimit_eachKeepsItsOwnOperator(
        string critical, string warning, double limit, GlucoseStatus expected)
    {
        StatusOf(limit, (critical, limit, AlertRuleSeverity.Critical), (warning, limit, AlertRuleSeverity.Warning)).Should().Be(expected);
    }

    [Theory]
    [InlineData(AlertRuleSeverity.Critical, GlucoseStatus.UrgentHigh)]
    [InlineData(AlertRuleSeverity.Warning, GlucoseStatus.High)]
    public void Classify_aLowAndAHighRuleThatIncludeOneLimit_theLowOneGivesWay(AlertRuleSeverity severity, GlucoseStatus expected)
    {
        StatusOf(120, ("<=", 120, severity), (">=", 120, severity)).Should().Be(expected);
    }

    [Theory]
    [InlineData("<", 200, AlertRuleSeverity.Warning, 180, GlucoseStatus.Low)]
    [InlineData("<", 200, AlertRuleSeverity.Critical, 200, GlucoseStatus.High)]
    [InlineData(">", 75, AlertRuleSeverity.Critical, 75, GlucoseStatus.Low)]
    [InlineData(">", 60, AlertRuleSeverity.Warning, 60, GlucoseStatus.Low)]
    public void Classify_aReadingWhereALowAndAHighBoundMeet_isOnOneSideOfThem(
        string @operator, double limit, AlertRuleSeverity severity, double mgdl, GlucoseStatus expected)
    {
        StatusOf(mgdl, (@operator, limit, severity)).Should().Be(expected);
    }

    [Fact]
    public void Classify_criticalLimitsThatCross_showAReadingOnTheMeetingPointAsTheLowAlertOpenForIt()
    {
        StatusOf(150, ("<", 200, AlertRuleSeverity.Critical), (">", 150, AlertRuleSeverity.Critical))
            .Should().Be(GlucoseStatus.UrgentLow);
    }

    /// <summary>5.0 and 4.3 mmol/L as a connector stores them, in mg/dL.</summary>
    [Theory]
    [InlineData("<=", 90.091, 90.09100000000001, GlucoseStatus.Low)]
    [InlineData("<", 77.47826, 77.47825999999999, GlucoseStatus.InRange)]
    public void Classify_aReadingConvertedFromMmol_isComparedAsTheAlertCompares(
        string @operator, double limit, double mgdl, GlucoseStatus expected)
    {
        StatusOf(mgdl, (@operator, limit, AlertRuleSeverity.Warning)).Should().Be(expected);
    }

    [Fact]
    public async Task ResolveThresholds_showsTheNumberOfALimitThatIsIncluded()
    {
        (await ResolveAsync(NewClassifier(), Targets((95, 140)).Object,
                Threshold("<=", TargetLow), Threshold(">=", "\"value\":240.5", AlertRuleSeverity.Critical)))
            .Should().Be(Defaults with { Low = 95, UrgentHigh = 240.5 });
    }

    // ---- classification ----

    private static readonly DateTime Now = new(2026, 07, 04, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan StaleAfter = NewClassifier().StaleAfter;

    private static GlucoseStatus ClassifyValue(double mgdl) =>
        GlucoseStatusClassifier.Classify(mgdl, Now.AddMinutes(-5), Now.AddMinutes(-5), DefaultBounds, StaleAfter, Now);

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
        GlucoseStatusClassifier.Classify(120, Now.AddSeconds(-ageSeconds), null, DefaultBounds, StaleAfter, Now)
            .Should().Be(expected);
    }

    [Theory]
    [InlineData(5, GlucoseStatus.Unknown)]
    [InlineData(20, GlucoseStatus.Stale)]
    public void Classify_aReadingStoredWithoutAValue_isNeverALow(int minutesAgo, GlucoseStatus expected)
    {
        GlucoseStatusClassifier.Classify(0, Now.AddMinutes(-minutesAgo), null, DefaultBounds, StaleAfter, Now)
            .Should().Be(expected);
    }

    [Fact]
    public void Classify_noReadingAndNoLastReadingAt_isUnknown()
    {
        GlucoseStatusClassifier.Classify(null, null, null, DefaultBounds, StaleAfter, Now)
            .Should().Be(GlucoseStatus.Unknown);
    }

    [Fact]
    public void Classify_noReadingButStaleLastReadingAt_isStale()
    {
        GlucoseStatusClassifier.Classify(null, null, Now.AddHours(-2), DefaultBounds, StaleAfter, Now)
            .Should().Be(GlucoseStatus.Stale);
    }

    [Fact]
    public void Classify_noReadingWithFreshLastReadingAt_isUnknown()
    {
        GlucoseStatusClassifier.Classify(null, null, Now.AddMinutes(-1), DefaultBounds, StaleAfter, Now)
            .Should().Be(GlucoseStatus.Unknown);
    }
}
