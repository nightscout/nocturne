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

    private static AlertRulesController Create(RuleScopeClass scope, NocturneDbContext? db = null)
    {
        var ctx = db ?? new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options) { TenantId = Tenant };
        var classifier = new Mock<IRuleScopeClassifier>();
        classifier.Setup(c => c.Classify(It.IsAny<AlertConditionType>(), It.IsAny<string>())).Returns(scope);

        var controller = new AlertRulesController(
            TestRelayGate.Carrying(ChannelType.DiscordChannel),
            new TestNocturneDbContextFactory(ctx),
            new TenantMembershipRepository(new TestNocturneDbContextFactory(ctx), AccountLinkRoutes.Off),
            new SubjectRepository(new TestNocturneDbContextFactory(ctx), AccountLinkRoutes.Off),
            new AlertRepository(new TestNocturneDbContextFactory(ctx)),
            new AlertRuleRepository(new TestNocturneDbContextFactory(ctx), TimeProvider.System),
            SettableTenantAccessor.Resolved(ctx.TenantId),
            Mock.Of<IAlertReferenceService>(),
            Mock.Of<IAlertDeliveryService>(),
            classifier.Object,
            new NoConditionIssues(),
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(), TimeProvider.System);

        var http = new DefaultHttpContext();
        http.Items["AuthContext"] = new AuthContext { IsAuthenticated = true, SubjectId = Guid.NewGuid(), TenantId = Tenant };
        http.Items[AuthContextKeys.GrantedScopes] = new HashSet<string> { Scope.AlertsReadWrite };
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
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options) { TenantId = Tenant };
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

    [Theory]
    [InlineData(AlertRuleSeverity.Critical, RuleScopeClass.Low, RelayChannelRequirement.NonRelayFirst)]
    [InlineData(AlertRuleSeverity.Critical, RuleScopeClass.Composite, RelayChannelRequirement.NonRelayFirst)]
    [InlineData(AlertRuleSeverity.Warning, RuleScopeClass.Low, RelayChannelRequirement.Warn)]
    [InlineData(AlertRuleSeverity.Critical, RuleScopeClass.High, RelayChannelRequirement.None)]
    [InlineData(AlertRuleSeverity.Info, RuleScopeClass.Undirected, RelayChannelRequirement.None)]
    public void The_editor_is_told_what_a_rule_needs_before_a_channel_is_picked(
        AlertRuleSeverity severity, RuleScopeClass scope, RelayChannelRequirement expected)
    {
        var result = Create(scope).ClassifyRelayChannelRequirement(new RelayChannelRequirementRequest
        {
            ConditionType = AlertConditionType.Threshold,
            Severity = severity,
        });

        result.Result.Should().BeOfType<OkObjectResult>().Subject.Value
            .Should().BeOfType<RelayChannelRequirementResponse>().Which.Requirement.Should().Be(expected);
    }
}
