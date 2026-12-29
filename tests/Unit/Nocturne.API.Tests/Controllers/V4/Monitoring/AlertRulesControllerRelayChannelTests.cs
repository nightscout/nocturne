using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Models.Responses;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.ClientDevices;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// An urgent low rule cannot be saved with channels on Nocturne Relay as its only channels; any
/// other rule can. The editor asks first which of the two a rule is.
/// </summary>
[Trait("Category", "Unit")]
public class AlertRulesControllerRelayChannelTests
{
    private static readonly Guid Tenant = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");
    private const string ChannelSnowflake = "1234567890123456789";

    private static AlertRulesController Create(
        RuleScopeClass scope, NocturneDbContext? db = null, TestRelayGate? relay = null, RuleAlertsOn on = RuleAlertsOn.None)
    {
        var ctx = db ?? new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options)
        { TenantId = Tenant };
        var classifier = new Mock<IRuleScopeClassifier>();
        classifier.Setup(c => c.Classify(It.IsAny<AlertConditionType>(), It.IsAny<string>())).Returns(scope);
        classifier.Setup(c => c.AlertsOn(It.IsAny<AlertConditionType>(), It.IsAny<string>())).Returns(on);

        var controller = new AlertRulesController(
            relay ?? TestRelayGate.Carrying(ChannelType.DiscordChannel),
            new TestNocturneDbContextFactory(ctx),
            new TenantMembershipRepository(new TestNocturneDbContextFactory(ctx), AccountLinkRoutes.Off),
            new SubjectRepository(new TestNocturneDbContextFactory(ctx), AccountLinkRoutes.Off, TimeProvider.System),
            new AlertRepository(new TestNocturneDbContextFactory(ctx)),
            new AlertRuleRepository(new TestNocturneDbContextFactory(ctx), TimeProvider.System),
            new DndWindowRepository(new TestNocturneDbContextFactory(ctx), TimeProvider.System),
            SettableTenantAccessor.Resolved(ctx.TenantId),
            Mock.Of<IAlertReferenceService>(),
            Mock.Of<IAlertDeliveryService>(),
            classifier.Object,
            new NoConditionIssues(),
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(), TimeProvider.System).AsOwner();

        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = Guid.NewGuid(), TenantId = Tenant };
        http.Items[AuthContextKeys.GrantedScopes] = new HashSet<string> { Scope.AlertsReadWrite, Scope.GlucoseRead };
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        return controller;
    }

    private static CreateAlertRuleChannelRequest Discord() =>
        new() { ChannelType = ChannelType.DiscordChannel, Destination = ChannelSnowflake };

    private static CreateAlertRuleChannelRequest Webhook() =>
        new() { ChannelType = ChannelType.Webhook, Destination = "https://example.test/hook" };

    private static CreateAlertRuleRequest Rule(AlertRuleSeverity severity, params CreateAlertRuleChannelRequest[] channels) => new()
    {
        Name = "Low",
        ConditionType = AlertConditionType.Threshold,
        Severity = severity,
        Channels = [.. channels],
    };

    [Fact]
    public async Task An_urgent_low_rule_whose_only_channel_is_on_the_relay_is_refused()
    {
        var result = await Create(RuleScopeClass.Low).CreateRule(Rule(AlertRuleSeverity.Critical, Discord()), CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest, detail: RelayChannelRequirements.NonRelayFirstDetail);
    }

    [Fact]
    public async Task An_urgent_low_rule_with_a_channel_not_on_the_relay_is_saved()
    {
        var result = await Create(RuleScopeClass.Composite)
            .CreateRule(Rule(AlertRuleSeverity.Critical, Webhook(), Discord()), CancellationToken.None);

        result.Result.Should().BeOfType<CreatedAtActionResult>();
    }

    [Theory]
    [InlineData(AlertRuleSeverity.Warning, RuleScopeClass.Low)]
    [InlineData(AlertRuleSeverity.Critical, RuleScopeClass.High)]
    public async Task Any_other_rule_may_use_only_the_relay(AlertRuleSeverity severity, RuleScopeClass scope)
    {
        var result = await Create(scope).CreateRule(Rule(severity, Discord()), CancellationToken.None);

        result.Result.Should().BeOfType<CreatedAtActionResult>();
    }

    [Fact]
    public async Task An_update_that_leaves_an_urgent_low_rule_only_on_the_relay_is_refused()
    {
        var db = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options)
        { TenantId = Tenant };
        var created = (await Create(RuleScopeClass.Low, db)
                .CreateRule(Rule(AlertRuleSeverity.Critical, Webhook(), Discord()), CancellationToken.None))
            .Result.Should().BeOfType<CreatedAtActionResult>().Subject.Value.Should().BeOfType<AlertRuleResponse>().Subject;

        var result = await Create(RuleScopeClass.Low, db).UpdateRule(
            created.Id,
            new UpdateAlertRuleRequest
            {
                Name = "Low",
                ConditionType = AlertConditionType.Threshold,
                Severity = AlertRuleSeverity.Critical,
                IsEnabled = true,
                Channels = [Discord()],
            },
            CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task An_urgent_low_rule_left_only_on_the_relay_is_not_turned_back_on_and_is_shown_so()
    {
        var db = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options)
        { TenantId = Tenant };
        var created = (await Create(RuleScopeClass.Low, db, TestRelayGate.Off)
                .CreateRule(Rule(AlertRuleSeverity.Critical, Discord()), CancellationToken.None))
            .Result.Should().BeOfType<CreatedAtActionResult>().Subject.Value.Should().BeOfType<AlertRuleResponse>().Subject;
        var listed = (await Create(RuleScopeClass.Low, db).GetRules(CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeAssignableTo<List<AlertRuleResponse>>().Subject;
        listed.Single(r => r.Id == created.Id).LeftOnRelay.Should().BeTrue();
        (await Create(RuleScopeClass.Low, db, TestRelayGate.Off).SetRuleEnabled(created.Id, new() { Enabled = false }, CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>();

        var relayed = Create(RuleScopeClass.Low, db);
        var result = await relayed.SetRuleEnabled(created.Id, new() { Enabled = true }, CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest, detail: RelayChannelRequirements.NonRelayFirstDetail);
        (await db.AlertRules.AsNoTracking().SingleAsync(r => r.Id == created.Id)).IsEnabled.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_urgent_low_rule_that_is_on_and_left_only_on_the_relay_can_be_set_on_again_or_off(bool enabled)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var db = new NocturneDbContext(options) { TenantId = Tenant };
        var created = (await Create(RuleScopeClass.Low, db, TestRelayGate.Off)
                .CreateRule(Rule(AlertRuleSeverity.Critical, Discord()), CancellationToken.None))
            .Result.Should().BeOfType<CreatedAtActionResult>().Subject.Value.Should().BeOfType<AlertRuleResponse>().Subject;

        var result = await Create(RuleScopeClass.Low, db)
            .SetRuleEnabled(created.Id, new() { Enabled = enabled }, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<AlertRuleResponse>().Which.IsEnabled.Should().Be(enabled);
    }

    [Fact]
    public void A_channel_off_the_relay_only_at_a_later_level_does_not_meet_the_requirement()
    {
        bool OnRelay(ChannelType type) => type == ChannelType.DiscordChannel;

        RelayChannelRequirements.Refuses(
                RelayChannelRequirement.NonRelayFirst, [(ChannelType.DiscordChannel, "", 0), (ChannelType.Webhook, "", 2)], OnRelay)
            .Should().BeTrue();
        RelayChannelRequirements.Refuses(
                RelayChannelRequirement.NonRelayFirst, [(ChannelType.DiscordChannel, "", 0), (ChannelType.Webhook, "", 0)], OnRelay)
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(DeviceKinds.Tv, true)]
    [InlineData(DeviceKinds.Companion, false)]
    public void A_tv_does_not_stand_in_for_a_channel_off_the_relay(string kind, bool refused)
    {
        RelayChannelRequirements.Refuses(
                RelayChannelRequirement.NonRelayFirst,
                [(ChannelType.DiscordChannel, "", 1), (ChannelType.DeviceAction, kind, 0)],
                type => type == ChannelType.DiscordChannel)
            .Should().Be(refused);
    }

    /// <summary>
    /// "discord" uses the relay, "webhook" does not, and "stopped" is a webhook whose access ended;
    /// the number is the level the channel starts at.
    /// </summary>
    [Theory]
    [InlineData(false, "discord 0", false)]
    [InlineData(true, "discord 0, webhook 0", false)]
    [InlineData(true, "discord 0, stopped 0", true)]
    [InlineData(true, "discord 0, webhook 1", true)]
    [InlineData(true, "webhook 0, discord 1", false)]
    [InlineData(true, "stopped 0", false)]
    public async Task An_urgent_low_rule_is_left_on_the_relay_when_nothing_else_delivers_at_its_first_level(
        bool alertsOnLow, string channels, bool expected)
    {
        var now = new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);
        var stored = channels.Split(", ").Select(c => c.Split(' ')).Select(c => new AlertRuleChannelSnapshot(
            Guid.NewGuid(), Guid.Empty,
            c[0] == "discord" ? ChannelType.DiscordChannel : ChannelType.Webhook,
            c[0] == "discord" ? ChannelSnowflake : "https://example.test/hook",
            null, 0,
            StopsAt: c[0] == "stopped" ? now.AddDays(-1) : null,
            FromLevel: int.Parse(c[1]))).ToList();
        var contexts = new TestNocturneDbContextFactory(TestDbContextFactory.CreateInMemoryContext($"left_on_relay_{Guid.NewGuid()}"));
        var states = await AlertChannelStates.LoadAsync(
            stored, Tenant, now, new TenantMembershipRepository(contexts, AccountLinkRoutes.Off), contexts,
            TestRelayGate.Carrying(ChannelType.DiscordChannel), CancellationToken.None);

        RelayChannelRequirements.LeftOnRelay(AlertRuleSeverity.Critical, alertsOnLow, stored, states).Should().Be(expected);
    }

    [Theory]
    [InlineData(AlertRuleSeverity.Critical, RuleScopeClass.Low, RelayChannelRequirement.NonRelayFirst)]
    [InlineData(AlertRuleSeverity.Critical, RuleScopeClass.Composite, RelayChannelRequirement.NonRelayFirst)]
    [InlineData(AlertRuleSeverity.Warning, RuleScopeClass.Low, RelayChannelRequirement.Warn)]
    [InlineData(AlertRuleSeverity.Critical, RuleScopeClass.High, RelayChannelRequirement.None)]
    [InlineData(AlertRuleSeverity.Info, RuleScopeClass.Undirected, RelayChannelRequirement.None)]
    public void The_editor_is_told_what_a_rule_needs_before_a_channel_is_picked(
        AlertRuleSeverity severity, RuleScopeClass scope, RelayChannelRequirement expected)
    {
        var result = Create(scope, on: scope == RuleScopeClass.Composite ? RuleAlertsOn.Low | RuleAlertsOn.High : RuleAlertsOn.None).ClassifyRelayChannelRequirement(new RelayChannelRequirementRequest
        {
            ConditionType = AlertConditionType.Threshold,
            Severity = severity,
        });

        result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<RelayChannelRequirementResponse>().Which.Requirement.Should().Be(expected);
    }

    /// <summary>"Below 70, or a fast fall" is undirected so that a mute of lows leaves it on; it is an urgent low all the same.</summary>
    [Fact]
    public void An_undirected_rule_with_a_low_condition_needs_what_a_low_rule_needs()
    {
        var result = Create(RuleScopeClass.Undirected, on: RuleAlertsOn.Low | RuleAlertsOn.Fall).ClassifyRelayChannelRequirement(
            new RelayChannelRequirementRequest { ConditionType = AlertConditionType.Composite, Severity = AlertRuleSeverity.Critical });

        result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<RelayChannelRequirementResponse>().Which.Requirement.Should().Be(RelayChannelRequirement.NonRelayFirst);
    }
}
