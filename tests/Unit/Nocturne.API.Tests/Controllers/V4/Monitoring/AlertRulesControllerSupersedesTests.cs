using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// A rule's response names the rules it cannot supersede, so the editor can disable them before a
/// save the server would refuse as a cycle.
/// </summary>
[Trait("Category", "Unit")]
public class AlertRulesControllerSupersedesTests
{
    private static readonly Guid Tenant = Guid.Parse("36163616-bbbb-7bbb-8bbb-bbbbbbbbbbbb");

    private static AlertRuleEntity Rule(string name, params AlertRuleEntity[] supersedes) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Tenant,
        Name = name,
        ConditionType = AlertConditionType.Threshold,
        ConditionParams = "{}",
        IsEnabled = true,
        Supersedes = [.. supersedes.Select(r => r.Id)],
    };

    private static AlertRulesController Create(params AlertRuleEntity[] rules)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new NocturneDbContext(options) { TenantId = Tenant };
        db.AlertRules.AddRange(rules);
        db.SaveChanges();

        var validator = new Mock<IAlertRuleConditionValidator>();
        validator
            .Setup(v => v.Validate(
                It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns(new List<RustValidationIssue>());

        return new AlertRulesController(
            TestRelayGate.Off,
            new TestNocturneDbContextFactory(db),
            new TenantMembershipRepository(new TestNocturneDbContextFactory(db), AccountLinkRoutes.Off),
            new SubjectRepository(new TestNocturneDbContextFactory(db), AccountLinkRoutes.Off, time: TimeProvider.System),
            new AlertRepository(new TestNocturneDbContextFactory(db)),
            new AlertRuleRepository(new TestNocturneDbContextFactory(db), TimeProvider.System),
            SettableTenantAccessor.Resolved(db.TenantId),
            Mock.Of<IAlertReferenceService>(),
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IRuleScopeClassifier>(),
            validator.Object,
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(
                Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(), TimeProvider.System);
    }

    private static async Task<List<AlertRuleResponse>> List(AlertRulesController controller)
    {
        var result = await controller.GetRules(CancellationToken.None);
        return result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeAssignableTo<List<AlertRuleResponse>>().Subject;
    }

    [Fact]
    public async Task A_rule_cannot_supersede_itself_or_a_rule_that_reaches_it()
    {
        var lowest = Rule("Lowest");
        var lower = Rule("Lower", lowest);
        var higher = Rule("Higher", lower);
        var unrelated = Rule("Unrelated");

        var rules = await List(Create(lowest, lower, higher, unrelated));

        rules.Single(r => r.Id == lowest.Id).CannotSupersede
            .Should().BeEquivalentTo([lowest.Id, lower.Id, higher.Id]);
        rules.Single(r => r.Id == higher.Id).CannotSupersede.Should().Equal(higher.Id);
        rules.Single(r => r.Id == unrelated.Id).CannotSupersede.Should().Equal(unrelated.Id);
    }

    [Fact]
    public async Task A_single_rule_read_names_the_same_rules()
    {
        var lower = Rule("Lower");
        var higher = Rule("Higher", lower);

        var result = await Create(lower, higher).GetRule(lower.Id, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<AlertRuleResponse>()
            .Which.CannotSupersede.Should().BeEquivalentTo([lower.Id, higher.Id]);
    }
}
