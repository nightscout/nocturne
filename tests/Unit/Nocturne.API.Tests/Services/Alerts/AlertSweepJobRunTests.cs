using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

/// <summary>How one run of <see cref="AlertSweepJob"/> ends, whatever its passes find.</summary>
[Trait("Category", "Unit")]
public class AlertSweepJobRunTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly Moq.Mock<Nocturne.Core.Contracts.Alerts.IAlertRepository> _repository =
        AlertSweepRuns.Repository(Tenant, () => null);

    [Fact]
    public async Task A_pass_that_throws_does_not_stop_the_later_passes_and_the_run_fails_with_the_first_error()
    {
        var first = new InvalidOperationException("hysteresis read failed");
        _repository
            .Setup(r => r.GetExcursionsInHysteresisAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(first);
        _repository
            .Setup(r => r.GetAutoResolveExcursionsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("auto-resolve read failed"));

        var run = () => RunAsync(active: true);

        (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(first);
        _repository.Verify(r => r.GetExpiredSnoozedInstancesAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _repository.Verify(r => r.ReadEnabledRulesAsync(It.IsAny<CancellationToken>()), Times.Once);
        _repository.Verify(r => r.GetAutoResolveExcursionsAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>With no reading to do it, the sweep closes what has recovered and tells everyone.</summary>
    [Fact]
    public async Task An_excursion_whose_hysteresis_has_elapsed_is_closed_and_another_is_left_alone()
    {
        HysteresisExcursionSnapshot elapsed = new(Guid.NewGuid(), Tenant, Guid.NewGuid(), Now.UtcDateTime);
        HysteresisExcursionSnapshot running = new(Guid.NewGuid(), Tenant, Guid.NewGuid(), Now.UtcDateTime);
        _repository
            .Setup(r => r.GetExcursionsInHysteresisAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([running, elapsed]);
        var closed = new ExcursionTransition(
            ExcursionTransitionType.ExcursionClosed, elapsed.Id, ExcursionCloseReason.Hysteresis);
        var tracker = new Mock<IExcursionTracker>();
        tracker.Setup(t => t.CloseElapsedHysteresisAsync(running.AlertRuleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExcursionTransition(ExcursionTransitionType.None));
        tracker.Setup(t => t.CloseElapsedHysteresisAsync(elapsed.AlertRuleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(closed);
        var resolution = new Mock<IExcursionResolutionHandler>();
        await using var services = new ServiceCollection()
            .AddSingleton(_repository.Object)
            .AddSingleton(Mock.Of<ICanonicalGlucoseService>())
            .AddSingleton(tracker.Object)
            .AddSingleton(resolution.Object)
            .AddSweepServices()
            .BuildServiceProvider();

        await new AlertSweepJob(NullLogger<AlertSweepJob>.Instance).RunAsync(services, Tenant, Now);

        resolution.Verify(h => h.HandleClosedAsync(closed, Tenant, It.IsAny<CancellationToken>()), Times.Once);
        resolution.VerifyNoOtherCalls();
    }

    /// <summary>
    /// A rule over glucose alone is not on the clock, but once it has been blind for its bound the sweep
    /// evaluates it, so somebody is told and an open alert ends.
    /// </summary>
    [Fact]
    public async Task A_rule_that_is_blind_past_its_bound_is_evaluated_though_nothing_on_the_clock_is()
    {
        var blind = new AlertRuleSnapshot(Guid.NewGuid(), Tenant, "Low", AlertConditionType.Threshold,
            """{"schema_version": 2, "operator": "<", "value": 70}""", AlertRuleSeverity.Critical, "{}", 0, false, null);
        _repository
            .Setup(r => r.ReadEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnabledAlertRules([blind], []));
        var held = new Mock<IHeldRuleNotice>();
        held.Setup(h => h.DueAsync(It.IsAny<IReadOnlyList<AlertRuleSnapshot>>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([blind]);
        var orchestrator = new Mock<IAlertOrchestrator>();
        await using var services = new ServiceCollection()
            .AddSingleton(_repository.Object)
            .AddSingleton(Mock.Of<ICanonicalGlucoseService>())
            .AddSingleton(held.Object)
            .AddSingleton(orchestrator.Object)
            .AddSweepServices()
            .BuildServiceProvider();

        await new AlertSweepJob(NullLogger<AlertSweepJob>.Instance).RunAsync(services, Tenant, Now);

        orchestrator.Verify(o => o.EvaluateRulesAsync(
            It.Is<IReadOnlyList<AlertRuleSnapshot>>(rules => rules.SequenceEqual(new[] { blind })),
            It.IsAny<IReadOnlySet<Guid>>(), It.IsAny<SensorContext>(), It.IsAny<long>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_run_that_finds_nothing_comes_due_an_interval_later_without_reading_the_tenant()
    {
        var outcome = await RunAsync(active: true);

        outcome.Should().Be(JobOutcome.Resume(null, Now + AlertSweepJob.Interval));
        _repository.Verify(r => r.GetTenantAlertContextAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_inactive_tenant_is_parked_without_a_read()
    {
        var outcome = await RunAsync(active: false);

        outcome.Should().Be(JobOutcome.Resume(null, Now + IScheduledJob.InactiveTenantRecheck));
        _repository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Every_enabled_rule_is_checked_for_a_condition_that_cannot_be_evaluated_without_a_reading()
    {
        var rules = new[]
        {
            new AlertRuleSnapshot(Guid.NewGuid(), Tenant, "Urgent low", AlertConditionType.Threshold,
                """{"schema_version": 2, "threshold": 54}""", AlertRuleSeverity.Critical, "{}", 0, false, null),
            new AlertRuleSnapshot(Guid.NewGuid(), Tenant, "High", AlertConditionType.Threshold,
                """{"schema_version": 2, "operator": ">", "value": 250}""", AlertRuleSeverity.Warning, "{}", 1, false, null),
        };
        _repository
            .Setup(r => r.ReadEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnabledAlertRules(rules, []));

        await RunAsync(active: true);

        _notice.Verify(n => n.CheckAsync(
            It.Is<EnabledAlertRules>(checkedRules => checkedRules.Rules.SequenceEqual(rules)),
            It.IsAny<RuleChannelStates?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _repository.Verify(r => r.ReadEnabledRulesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_notice_left_standing_when_the_tenants_only_rule_was_disabled_is_resolved()
    {
        var notice = new StandingUnevaluableNotice(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "v1", DateTime.UnixEpoch, Dispatched: true, OpenedOwedAt: null);
        _repository
            .Setup(r => r.GetStandingUnevaluableNoticesAsync(null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([notice]);
        var resolution = new Mock<IExcursionResolutionHandler>();
        var validator = new Mock<IAlertRuleConditionValidator>();

        await using var services = new ServiceCollection()
            .AddSingleton(_repository.Object)
            .AddSingleton(Mock.Of<IAlertRuleRepository>())
            .AddSingleton(Mock.Of<IAlertDeliveryService>())
            .AddSingleton(Mock.Of<ISensorContextEnricher>())
            .AddSingleton(resolution.Object)
            .AddSingleton(new ConditionVersionLog())
            .AddSingleton(validator.Object)
            .AddSingleton(Mock.Of<IStateSpanService>())
            .AddSingleton(TimeProvider.System)
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddScoped<IUnevaluableRuleNotice, UnevaluableRuleNotice>()
            .AddSweepServices()
            .BuildServiceProvider();
        await new AlertSweepJob(NullLogger<AlertSweepJob>.Instance).RunAsync(services, Tenant, Now, active: true);

        resolution.Verify(h => h.HandleClosedAsync(
            It.Is<ExcursionTransition>(t => t.ExcursionId == notice.ExcursionId && t.CloseReason == ExcursionCloseReason.RuleDisabled),
            Tenant, It.IsAny<CancellationToken>()), Times.Once,
            "with no enabled rule, every standing notice is one the run must resolve");
        validator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task The_channels_of_the_enabled_rules_are_read_once_and_handed_to_both_notices()
    {
        var rule = new AlertRuleSnapshot(Guid.NewGuid(), Tenant, "Urgent low", AlertConditionType.Threshold,
            "{}", AlertRuleSeverity.Critical, "{}", 0, false, null);
        _repository
            .Setup(r => r.ReadEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnabledAlertRules([rule], []));
        var channels = new Mock<IAlertRuleRepository>();
        channels
            .Setup(r => r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>>
            {
                [rule.Id] = [new AlertRuleChannelSnapshot(Guid.NewGuid(), rule.Id, ChannelType.Webhook, "https://example.test/hook", null, 0)],
            });
        var channelNotice = new Mock<IAlertChannelNotice>();
        RuleChannelStates? readByConditions = null;
        RuleChannelStates? readByChannels = null;
        _notice
            .Setup(n => n.CheckAsync(It.IsAny<EnabledAlertRules>(), It.IsAny<RuleChannelStates?>(), It.IsAny<CancellationToken>()))
            .Callback((EnabledAlertRules _, RuleChannelStates? read, CancellationToken _) => readByConditions = read);
        channelNotice
            .Setup(n => n.CheckAsync(It.IsAny<IReadOnlyList<AlertRuleSnapshot>>(), It.IsAny<RuleChannelStates>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<AlertRuleSnapshot> _, RuleChannelStates read, CancellationToken _) => readByChannels = read);

        await RunAsync(active: true, channelRepository: channels.Object, channelNotice: channelNotice.Object);

        channels.Verify(r => r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()), Times.Once);
        readByConditions.Should().NotBeNull().And.BeSameAs(readByChannels);
        readByConditions!.Channels.Should().ContainKey(rule.Id);
    }

    [Fact]
    public async Task A_failed_read_of_the_channels_leaves_the_level_0_notices_for_the_next_run_and_fails_the_channel_check()
    {
        var rule = new AlertRuleSnapshot(Guid.NewGuid(), Tenant, "Urgent low", AlertConditionType.Threshold,
            "{}", AlertRuleSeverity.Critical, "{}", 0, false, null);
        _repository
            .Setup(r => r.ReadEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnabledAlertRules([rule], []));
        var channels = new Mock<IAlertRuleRepository>();
        channels
            .Setup(r => r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Npgsql.NpgsqlException("The connection pool has been exhausted"));
        var channelNotice = new Mock<IAlertChannelNotice>();

        var log = new Nocturne.Tests.Shared.Logging.ListLogger<AlertSweepJob>();

        var run = () => RunAsync(active: true, channelRepository: channels.Object, channelNotice: channelNotice.Object, logger: log);

        await run.Should().ThrowAsync<Npgsql.NpgsqlException>();
        channels.Verify(r => r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()), Times.Once);
        _notice.Verify(n => n.CheckAsync(It.IsAny<EnabledAlertRules>(), null, It.IsAny<CancellationToken>()), Times.Once);
        channelNotice.VerifyNoOtherCalls();
        log.Errors.Should().Contain(
            $"Reading the alert channels of tenant {Tenant} failed; their level 0 channels are checked again next run");
    }

    [Fact]
    public async Task A_failed_read_of_the_rules_is_not_kept_as_a_failed_read_of_the_channels()
    {
        var rule = new AlertRuleSnapshot(Guid.NewGuid(), Tenant, "Urgent low", AlertConditionType.Threshold,
            "{}", AlertRuleSeverity.Critical, "{}", 0, false, null);
        _repository
            .SetupSequence(r => r.ReadEnabledRulesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Npgsql.NpgsqlException("The connection pool has been exhausted"))
            .ReturnsAsync(new EnabledAlertRules([rule], []));
        var channels = new Mock<IAlertRuleRepository>();
        channels
            .Setup(r => r.GetChannelsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>>());
        var channelNotice = new Mock<IAlertChannelNotice>();
        var log = new Nocturne.Tests.Shared.Logging.ListLogger<AlertSweepJob>();

        var run = () => RunAsync(active: true, channelRepository: channels.Object, channelNotice: channelNotice.Object, logger: log);

        await run.Should().ThrowAsync<Npgsql.NpgsqlException>();
        channelNotice.Verify(n => n.CheckAsync(
            It.Is<IReadOnlyList<AlertRuleSnapshot>>(r => r.SequenceEqual(new[] { rule })),
            It.IsAny<RuleChannelStates>(), It.IsAny<CancellationToken>()), Times.Once);
        log.Errors.Should().NotContain(
            $"Reading the alert channels of tenant {Tenant} failed; their level 0 channels are checked again next run");
    }

    [Fact]
    public async Task Chat_deliveries_pending_past_five_minutes_are_failed_with_the_settled_text()
    {
        await RunAsync(active: true);

        _repository.Verify(r => r.FailUnreportedDeliveriesAsync(
            It.Is<IReadOnlyCollection<ChannelType>>(types => types.Contains(ChannelType.DiscordDm)
                && types.Contains(ChannelType.WhatsAppDm) && !types.Contains(ChannelType.Webhook)
                && !types.Contains(ChannelType.InApp) && !types.Contains(ChannelType.HomeAssistant)),
            Now.UtcDateTime - TimeSpan.FromMinutes(5),
            "The chat bot did not report back within 5 minutes; the alert may not have been posted.",
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(0, false)]
    public async Task Failing_chat_deliveries_is_logged_as_a_warning_only_when_some_were_failed(int failed, bool logged)
    {
        _repository
            .Setup(r => r.FailUnreportedDeliveriesAsync(
                It.IsAny<IReadOnlyCollection<ChannelType>>(), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(failed);
        var log = new Nocturne.Tests.Shared.Logging.ListLogger<AlertSweepJob>();

        await RunAsync(active: true, logger: log);

        log.Warnings.Any(w => w.Contains($"Failed {failed} chat deliveries")).Should().Be(logged);
    }

    private readonly Mock<IUnevaluableRuleNotice> _notice = new();

    private async Task<JobOutcome> RunAsync(
        bool active, IAlertRuleRepository? channelRepository = null, IAlertChannelNotice? channelNotice = null,
        ILogger<AlertSweepJob>? logger = null)
    {
        var collection = new ServiceCollection()
            .AddSingleton(_repository.Object)
            .AddSingleton(_notice.Object)
            .AddSingleton(Mock.Of<ICanonicalGlucoseService>());
        if (channelRepository is not null)
            collection.AddSingleton(channelRepository);
        if (channelNotice is not null)
            collection.AddSingleton(channelNotice);
        await using var services = collection.AddSweepServices().BuildServiceProvider();
        return await new AlertSweepJob(logger ?? NullLogger<AlertSweepJob>.Instance).RunAsync(services, Tenant, Now, active);
    }
}
