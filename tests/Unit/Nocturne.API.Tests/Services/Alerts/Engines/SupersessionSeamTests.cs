using FluentAssertions;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Tests.Services.BackgroundServices;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts.Engines;

/// <summary>
/// What an evaluation sends the engine of the relation reaches its decision, and an opening it finds
/// silent is stored with the rule that silenced it (docs/alerts/engine-semantics.md §6.5.6).
/// </summary>
[Trait("Category", "Unit")]
public class SupersessionSeamTests
{
    private static readonly Guid Higher = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private static readonly DateTime T0 = new(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);

    private static readonly AlertRule Lower = new()
    {
        Id = Guid.Parse("00000000-0000-0000-0000-0000000000b2"),
        Name = "low",
        ConditionType = AlertConditionType.Threshold,
        ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
    };

    [NativeTheory]
    [InlineData(AlertRuleSeverity.Critical, false, true)]
    [InlineData(AlertRuleSeverity.Warning, false, true)]
    [InlineData(AlertRuleSeverity.Info, false, false)]
    [InlineData(AlertRuleSeverity.Critical, true, false)]
    public async Task An_opening_is_silent_by_the_severity_and_the_mute_of_the_open_rule(
        AlertRuleSeverity higher, bool muted, bool silent)
    {
        var time = new ManualTimeProvider();
        time.SetUtcNow(T0);
        var store = new InMemoryTrackerRepository([Lower]);
        var supersession = new AlertSupersession(
            new Dictionary<Guid, IReadOnlyList<Guid>> { [Higher] = [Lower.Id] },
            new Dictionary<Guid, AlertRuleSeverity> { [Higher] = higher, [Lower.Id] = AlertRuleSeverity.Warning },
            new HashSet<Guid> { Higher },
            muted ? new HashSet<Guid> { Higher } : new HashSet<Guid>());

        var evaluation = await EngineTestHarness.BuildRustEngine(time, store).EvaluateRuleAsync(
            new AlertRuleSnapshot(
                Lower.Id, EngineTestHarness.TenantId, Lower.Name, Lower.ConditionType, Lower.ConditionParams,
                AlertRuleSeverity.Warning, "{}", 0, false, null),
            new SensorContext { LatestValue = 60, LatestTimestamp = T0, TrendRate = null, LastReadingAt = T0 },
            AlertEngineOptions.Default with { Supersession = supersession },
            CancellationToken.None);

        evaluation.Transition.Type.Should().Be(ExcursionTransitionType.ExcursionOpened);
        store.SilenceOf(evaluation.Transition.ExcursionId).Should()
            .Be(silent ? new ExcursionSilence(T0, Higher) : null);
    }
}
