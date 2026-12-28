using System.Reflection;
using FluentAssertions;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.RateLimiting;
using Xunit;

namespace Nocturne.API.Tests.RateLimiting;

public class AlertTrialLimiterTests
{
    [Theory]
    [InlineData(nameof(AlertRulesController.TestFire))]
    [InlineData(nameof(AlertRulesController.TestFireDryRun))]
    public void A_test_alert_counts_for_the_person_who_sends_it(string action) =>
        typeof(AlertRulesController).GetMethod(action)!
            .GetCustomAttribute<LimitPerPersonAttribute<AlertTestFireLimiter>>().Should().NotBeNull();

    [Theory]
    [InlineData(nameof(AlertReplayController.Replay))]
    [InlineData(nameof(AlertReplayController.ReplayDryRun))]
    [InlineData(nameof(AlertReplayController.FindFirings))]
    public void A_replay_counts_for_the_person_who_runs_it(string action) =>
        typeof(AlertReplayController).GetMethod(action)!
            .GetCustomAttribute<LimitPerPersonAttribute<AlertReplayLimiter>>().Should().NotBeNull();
}
