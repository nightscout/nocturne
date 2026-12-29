using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Alerts.Corpus;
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
/// save the server would refuse as a cycle, and a save that lets a rule supersede a more severe one is
/// refused.
/// </summary>
[Trait("Category", "Unit")]
public class AlertRulesControllerSupersedesTests
{
    private static readonly Guid Tenant = Guid.Parse("36163616-bbbb-7bbb-8bbb-bbbbbbbbbbbb");

    private const string Body = """{"schema_version":2,"operator":"<","value":70}""";

    private static AlertRuleEntity Rule(string name, params AlertRuleEntity[] supersedes) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Tenant,
        Name = name,
        ConditionType = AlertConditionType.Threshold,
        ConditionParams = Body,
        IsEnabled = true,
        Supersedes = [.. supersedes.Select(r => r.Id)],
    };

    private static AlertRulesController Create(params AlertRuleEntity[] rules)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new NocturneDbContext(options) { TenantId = Tenant };
        var references = new AlertReferenceService(
            new AlertRepository(new TestNocturneDbContextFactory(db)),
            SettableTenantAccessor.Resolved(Tenant),
            NullLogger<AlertReferenceService>.Instance);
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
            new DndWindowRepository(new TestNocturneDbContextFactory(db), TimeProvider.System),
            SettableTenantAccessor.Resolved(db.TenantId),
            references,
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IRuleScopeClassifier>(),
            validator.Object,
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(
                Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(), TimeProvider.System).AsOwner();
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
    public async Task A_rule_names_the_severities_that_may_supersede_it()
    {
        var rules = await List(Create(
            [.. Enum.GetValues<AlertRuleSeverity>().Select(s =>
            {
                var rule = Rule(s.ToString());
                rule.Severity = s;
                return rule;
            })]));

        List<AlertRuleSeverity> Over(AlertRuleSeverity severity) =>
            rules.Single(r => r.Severity == severity).SupersededBySeverities;
        Over(AlertRuleSeverity.Critical).Should().Equal(AlertRuleSeverity.Critical);
        Over(AlertRuleSeverity.Warning).Should().BeEquivalentTo([AlertRuleSeverity.Critical, AlertRuleSeverity.Warning]);
        Over(AlertRuleSeverity.Info).Should().BeEquivalentTo(Enum.GetValues<AlertRuleSeverity>());
    }

    private static UpdateAlertRuleRequest Edit(AlertRuleSeverity severity, List<Guid>? supersedes) => new()
    {
        Name = "Edited",
        ConditionType = AlertConditionType.Threshold,
        ConditionParams = JsonSerializer.Deserialize<JsonElement>(Body),
        IsEnabled = true,
        Severity = severity,
        Supersedes = supersedes,
    };

    [NativeFact]
    public async Task A_severity_change_that_leaves_the_relation_out_of_the_request_is_checked_too()
    {
        var lower = Rule("Urgent low soon");
        lower.Severity = AlertRuleSeverity.Critical;
        var higher = Rule("Urgent low", lower);
        higher.Severity = AlertRuleSeverity.Critical;
        var controller = Create(lower, higher);

        var refused = await controller.UpdateRule(
            higher.Id, Edit(AlertRuleSeverity.Warning, supersedes: null), CancellationToken.None);

        refused.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        (await List(controller)).Single(r => r.Id == higher.Id).Severity.Should().Be(AlertRuleSeverity.Critical);

        var unlinked = await controller.UpdateRule(
            higher.Id, Edit(AlertRuleSeverity.Warning, supersedes: []), CancellationToken.None);

        unlinked.Result.Should().BeOfType<OkObjectResult>();
    }

    [NativeFact]
    public async Task A_new_rule_over_a_more_severe_one_is_refused_at_the_severity_a_save_without_one_stores()
    {
        var lower = Rule("Urgent low");
        lower.Severity = AlertRuleSeverity.Critical;
        var controller = Create(lower);

        var refused = await controller.CreateRule(
            new CreateAlertRuleRequest
            {
                Name = "Low",
                ConditionType = AlertConditionType.Threshold,
                ConditionParams = JsonSerializer.Deserialize<JsonElement>(Body),
                Supersedes = [lower.Id],
            },
            CancellationToken.None);

        refused.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        (await List(controller)).Should().ContainSingle();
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
