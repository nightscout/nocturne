using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.Alerts.Corpus;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Models.Requests.V4;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

[Trait("Category", "Unit")]
public class AlertRulesControllerConditionValidationTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    private static (AlertRulesController Controller, NocturneDbContext Db) CreateController(
        IAlertRuleConditionValidator validator, ILogger<AlertRulesController>? logger = null,
        IAlertReferenceService? references = null)
    {
        var options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var ctx = new NocturneDbContext(options) { TenantId = Tenant };
        var controller = new AlertRulesController(
            TestRelayGate.Off,
            new TestNocturneDbContextFactory(ctx),
            new TenantMembershipRepository(new TestNocturneDbContextFactory(ctx), AccountLinkRoutes.Off),
            new SubjectRepository(new TestNocturneDbContextFactory(ctx), AccountLinkRoutes.Off, time: TimeProvider.System),
            new AlertRepository(new TestNocturneDbContextFactory(ctx)),
            new AlertRuleRepository(new TestNocturneDbContextFactory(ctx), TimeProvider.System),
            new DndWindowRepository(new TestNocturneDbContextFactory(ctx), TimeProvider.System),
            SettableTenantAccessor.Resolved(ctx.TenantId),
            references ?? Mock.Of<IAlertReferenceService>(),
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IRuleScopeClassifier>(),
            validator,
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            logger ?? Mock.Of<ILogger<AlertRulesController>>(), TimeProvider.System).AsOwner();
        return (controller, ctx);
    }

    private static object Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public async Task A_save_that_leaves_the_rule_on_is_refused_when_its_auto_resolve_reads_a_deleted_rule(
        bool enabled, bool update, bool refused)
    {
        const string autoResolve = """{"schema_version":2,"type":"alert_state"}""";
        var issue = new RustValidationIssue("auto_resolve", "auto_resolve", "not_found", "alert_id");
        var references = new Mock<IAlertReferenceService>();
        references
            .Setup(s => s.FindMissingAuxiliaryTargetsAsync(autoResolve, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([issue]);
        var (controller, db) = CreateController(new NoConditionIssues(), references: references.Object);
        var body = Json("""{"schema_version":2,"operator":"<","value":70}""");
        var id = Guid.NewGuid();
        if (update)
        {
            db.AlertRules.Add(new AlertRuleEntity
            {
                Id = id, TenantId = Tenant, Name = "Before", ConditionType = AlertConditionType.Threshold,
                ConditionParams = body.ToString()!, ClientConfiguration = "{}", IsEnabled = enabled,
            });
            await db.SaveChangesAsync();
        }

        var result = update
            ? (await controller.UpdateRule(id, new UpdateAlertRuleRequest
            {
                Name = "Low", ConditionType = AlertConditionType.Threshold, ConditionParams = body, IsEnabled = enabled,
                AutoResolveEnabled = true, AutoResolveParams = Json(autoResolve),
            }, CancellationToken.None)).Result
            : (await controller.CreateRule(new CreateAlertRuleRequest
            {
                Name = "Low", ConditionType = AlertConditionType.Threshold, ConditionParams = body, IsEnabled = enabled,
                AutoResolveEnabled = true, AutoResolveParams = Json(autoResolve),
            }, CancellationToken.None)).Result;

        if (refused)
            result.Should().BeOfType<BadRequestObjectResult>().Which.Value
                .Should().BeOfType<ValidationProblemDetails>().Which.Extensions["issues"]
                .Should().BeEquivalentTo(new[] { issue });
        db.ChangeTracker.Clear();
        (await db.AlertRules.CountAsync(r => r.Name == "Low")).Should().Be(refused ? 0 : 1);
    }

    [Fact]
    public async Task CreateRule_returns_the_validators_issues_as_a_validation_problem_and_saves_nothing()
    {
        var validator = new Mock<IAlertRuleConditionValidator>();
        validator
            .Setup(v => v.Validate(AlertConditionType.Composite, It.IsAny<string>(), true, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns(
            [
                new RustValidationIssue("condition", "composite[1].composite", "list_empty", "conditions"),
                new RustValidationIssue("condition", "composite[1].composite", "unknown_value", "operator"),
                new RustValidationIssue("auto_resolve", "auto_resolve", "not_an_object", null),
            ]);
        var (controller, db) = CreateController(validator.Object);

        var result = await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Composite,
            ConditionParams = Json("""{"schema_version": 2, "operator": "and", "conditions": []}"""),
            AutoResolveEnabled = true,
            AutoResolveParams = Json("[]"),
        }, CancellationToken.None);

        var problem = result.Result.Should().BeOfType<BadRequestObjectResult>().Which.Value
            .Should().BeOfType<ValidationProblemDetails>().Which;
        problem.Errors.Should().BeEquivalentTo(new Dictionary<string, string[]>
        {
            ["condition:composite[1].composite"] = ["list_empty:conditions", "unknown_value:operator"],
            ["auto_resolve:auto_resolve"] = ["not_an_object"],
        });
        problem.Extensions["issues"].Should().BeAssignableTo<IReadOnlyList<RustValidationIssue>>()
            .Which.Should().HaveCount(3);
        problem.ShouldSerializeTo("""
            {
              "title": "The rule's conditions cannot be saved.",
              "status": 400,
              "errors": {
                "condition:composite[1].composite": ["list_empty:conditions", "unknown_value:operator"],
                "auto_resolve:auto_resolve": ["not_an_object"]
              },
              "issues": [
                { "scope": "condition", "path": "composite[1].composite", "reason": "list_empty", "field": "conditions" },
                { "scope": "condition", "path": "composite[1].composite", "reason": "unknown_value", "field": "operator" },
                { "scope": "auto_resolve", "path": "auto_resolve", "reason": "not_an_object", "field": null }
              ]
            }
            """);
        (await db.AlertRules.CountAsync()).Should().Be(0);
        validator.Verify(v => v.Validate(
            AlertConditionType.Composite,
            """{"schema_version":2,"operator":"and","conditions":[]}""",
            true,
            "[]",
            null,
            null));
    }

    [NativeFact]
    public async Task A_repeat_with_only_an_interval_saves_with_no_steps()
    {
        var (controller, db) = CreateController(new AlertRuleConditionValidator());
        var renotify = JsonSerializer.Deserialize<AlertRenotify>("""{"intervalMinutes":10}""", JsonSerializerOptions.Web)!;

        var result = await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = Json("""{"schema_version": 2, "operator": "<", "value": 70}"""),
            Renotify = renotify,
        }, CancellationToken.None);

        result.Result.Should().BeOfType<CreatedAtActionResult>();
        var stored = AlertRenotify.FromStored((await db.AlertRules.AsNoTracking().SingleAsync()).Renotify);
        (stored!.IntervalMinutes, stored.Steps.Count).Should().Be((10, 0));
    }

    [NativeTheory]
    [InlineData(new[] { 1 })]
    [InlineData(new[] { 1, 2 })]
    public async Task A_rule_whose_channels_all_wait_for_a_repeat_is_refused(int[] fromLevels)
    {
        var (controller, db) = CreateController(new AlertRuleConditionValidator());

        var result = await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = Json("""{"schema_version": 2, "operator": "<", "value": 70}"""),
            Renotify = new AlertRenotify(5) { Steps = [new AlertEscalationStep(1, 1), new AlertEscalationStep(2, 2)] },
            Channels = [.. fromLevels.Select(l => new CreateAlertRuleChannelRequest
            {
                ChannelType = ChannelType.InApp, Destination = Guid.NewGuid().ToString(), FromLevel = l,
            })],
        }, CancellationToken.None);

        result.Result.ShouldBeProblem(StatusCodes.Status400BadRequest).Detail.Should().Contain("level 0");
        (await db.AlertRules.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task On_unknown_round_trips_create_read_update_and_snapshot()
    {
        var validator = new Mock<IAlertRuleConditionValidator>();
        validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([]);
        var (controller, db) = CreateController(validator.Object);
        var body = Json("""{"schema_version": 2, "operator": "<", "value": 70}""");

        var created = (await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = body,
            OnUnknown = AlertRuleOnUnknown.Met,
        }, CancellationToken.None)).Result.Should().BeOfType<CreatedAtActionResult>().Which.Value
            .Should().BeOfType<AlertRuleResponse>().Which;
        created.OnUnknown.Should().Be(AlertRuleOnUnknown.Met);

        var keptOnUpdate = await controller.UpdateRule(created.Id, new UpdateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = body,
        }, CancellationToken.None);
        keptOnUpdate.Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<AlertRuleResponse>().Which.OnUnknown.Should().Be(AlertRuleOnUnknown.Met, "an update without it keeps the stored word");

        var changed = await controller.UpdateRule(created.Id, new UpdateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = body,
            OnUnknown = AlertRuleOnUnknown.NotMet,
        }, CancellationToken.None);
        changed.Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<AlertRuleResponse>().Which.OnUnknown.Should().Be(AlertRuleOnUnknown.NotMet);

        (await db.AlertRules.AsNoTracking().SingleAsync()).OnUnknown.Should().Be(AlertRuleOnUnknown.NotMet);
        var snapshot = (await new AlertRepository(new TestNocturneDbContextFactory(db)).GetEnabledRulesAsync(CancellationToken.None))
            .Single();
        snapshot.OnUnknown.Should().Be(AlertRuleOnUnknown.NotMet);
    }

    [Fact]
    public async Task Glucose_freshness_round_trips_create_read_update_and_snapshot()
    {
        var validator = new Mock<IAlertRuleConditionValidator>();
        validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([]);
        var (controller, db) = CreateController(validator.Object);
        var body = Json("""{"schema_version": 2, "operator": "<", "value": 70}""");

        var unset = (await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Default",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = body,
        }, CancellationToken.None)).Result.Should().BeOfType<CreatedAtActionResult>().Which.Value
            .Should().BeOfType<AlertRuleResponse>().Which;
        unset.GlucoseFreshnessMinutes.Should().BeNull();

        var created = (await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = body,
            GlucoseFreshnessMinutes = 30,
        }, CancellationToken.None)).Result.Should().BeOfType<CreatedAtActionResult>().Which.Value
            .Should().BeOfType<AlertRuleResponse>().Which;
        created.GlucoseFreshnessMinutes.Should().Be(30);

        var changed = await controller.UpdateRule(created.Id, new UpdateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = body,
            GlucoseFreshnessMinutes = 20,
        }, CancellationToken.None);
        changed.Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<AlertRuleResponse>().Which.GlucoseFreshnessMinutes.Should().Be(20);

        (await db.AlertRules.AsNoTracking().SingleAsync(r => r.Id == created.Id))
            .GlucoseFreshnessMinutes.Should().Be(20);
        var snapshots = await new AlertRepository(new TestNocturneDbContextFactory(db))
            .GetEnabledRulesAsync(CancellationToken.None);
        snapshots.Single(r => r.Id == created.Id).GlucoseFreshnessMinutes.Should().Be(20);
        snapshots.Single(r => r.Id == unset.Id).GlucoseFreshnessMinutes.Should().BeNull();

        var kept = await controller.UpdateRule(created.Id, new UpdateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = body,
        }, CancellationToken.None);
        kept.Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<AlertRuleResponse>().Which.GlucoseFreshnessMinutes
            .Should().Be(20, "an update without it keeps the stored bound");

        var cleared = await controller.UpdateRule(created.Id, new UpdateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = body,
            ClearGlucoseFreshness = true,
        }, CancellationToken.None);
        cleared.Result.Should().BeOfType<OkObjectResult>().Which.Value
            .Should().BeOfType<AlertRuleResponse>().Which.GlucoseFreshnessMinutes
            .Should().BeNull("clearing returns the rule to the engine's default");
        (await db.AlertRules.AsNoTracking().SingleAsync(r => r.Id == created.Id))
            .GlucoseFreshnessMinutes.Should().BeNull();
    }

    [Fact]
    public async Task CreateRule_without_on_unknown_holds()
    {
        var validator = new Mock<IAlertRuleConditionValidator>();
        validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([]);
        var (controller, _) = CreateController(validator.Object);

        var created = (await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = Json("""{"schema_version": 2, "operator": "<", "value": 70}"""),
        }, CancellationToken.None)).Result.Should().BeOfType<CreatedAtActionResult>().Which.Value
            .Should().BeOfType<AlertRuleResponse>().Which;

        created.OnUnknown.Should().Be(AlertRuleOnUnknown.Hold);
    }

    [Fact]
    public async Task UpdateRule_rejects_before_touching_the_stored_rule()
    {
        var validator = new Mock<IAlertRuleConditionValidator>();
        validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([new RustValidationIssue("condition", "threshold", "field_missing", "direction")]);
        var (controller, db) = CreateController(validator.Object);
        var id = Guid.NewGuid();
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = id,
            TenantId = Tenant,
            Name = "Stored",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = """{"schema_version":2,"operator":"<","value":70}""",
        });
        await db.SaveChangesAsync();

        var result = await controller.UpdateRule(id, new UpdateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = Json("""{"schema_version": 2, "value": 70}"""),
        }, CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        (await db.AlertRules.AsNoTracking().SingleAsync()).Name.Should().Be("Stored");
    }

    [Fact]
    public async Task UpdateRule_of_a_missing_rule_is_not_found_whatever_its_conditions()
    {
        var validator = new Mock<IAlertRuleConditionValidator>();
        validator
            .Setup(v => v.Validate(It.IsAny<AlertConditionType>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<AlertRenotify?>()))
            .Returns([new RustValidationIssue("condition", "threshold", "field_missing", "direction")]);
        var (controller, _) = CreateController(validator.Object);

        var result = await controller.UpdateRule(Guid.NewGuid(), new UpdateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = Json("""{"schema_version": 2, "value": 70}"""),
        }, CancellationToken.None);

        result.Result.Should().BeOfType<NotFoundResult>();
    }

    private static AlertRuleEntity LegacyRule(Guid id) => new()
    {
        Id = id,
        TenantId = Tenant,
        Name = "Low",
        ConditionType = AlertConditionType.Threshold,
        ConditionParams = """{"schema_version":2,"operator":"<","value":70,"legacyLabel":"Low"}""",
    };

    [NativeFact]
    public async Task UpdateRule_rejects_an_unknown_property_even_one_the_stored_rule_has()
    {
        var (controller, db) = CreateController(
            new AlertRuleConditionValidator());
        var id = Guid.NewGuid();
        db.AlertRules.Add(LegacyRule(id));
        await db.SaveChangesAsync();

        var result = await controller.UpdateRule(id, new UpdateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = Json("""{"schema_version": 2, "operator": "<", "value": 65, "legacyLabel": "Low"}"""),
        }, CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>().Which.Value
            .Should().BeOfType<ValidationProblemDetails>().Which.Errors
            .Should().BeEquivalentTo(new Dictionary<string, string[]>
            {
                ["condition:threshold"] = ["unknown_field"],
            });
        (await db.AlertRules.AsNoTracking().SingleAsync()).ConditionParams.Should().Contain("legacyLabel");
    }

    [Theory]
    [InlineData("AUS Eastern Standard Time")]
    [InlineData("australia/sydney")]
    [InlineData("")]
    public void Validator_reports_a_zone_that_is_not_exactly_an_iana_id(string zone)
    {
        var issues = new AlertRuleConditionValidator().Validate(
            AlertConditionType.TimeOfDay,
            $$"""{"schema_version": 2, "from": "22:00", "to": "06:00", "timezone": "{{zone}}"}""",
            autoResolveEnabled: false,
            autoResolveParamsJson: null,
            clientConfigurationJson: null,
            null);

        issues.Should().Equal(new RustValidationIssue("condition", "time_of_day", "invalid_field", "timezone"));
    }

    [Fact]
    public void Validator_reports_a_zone_nothing_resolves()
    {
        var validator = new AlertRuleConditionValidator();

        var issues = validator.Validate(
            AlertConditionType.TimeOfDay,
            """{"schema_version": 2, "from": "22:00", "to": "06:00", "timezone": "Not/AZone"}""",
            autoResolveEnabled: true,
            """{"schema_version": 2, "type": "time_of_day", "time_of_day": {"from": "06:00", "to": "07:00", "timezone": "Also/NotAZone"}}""",
            clientConfigurationJson: null,
            null);

        issues.Should().Contain(new RustValidationIssue("condition", "time_of_day", "invalid_field", "timezone"))
            .And.Contain(new RustValidationIssue("auto_resolve", "auto_resolve", "invalid_field", "timezone"));
    }

    [NativeFact]
    public void Validator_checks_the_body_the_enabled_auto_resolve_tree_and_smart_snooze_conditions()
    {
        var validator = new AlertRuleConditionValidator();

        var issues = validator.Validate(
            AlertConditionType.Composite,
            """{"schema_version": 2, "operator": "and", "conditions": [{"type": "sustained", "sustained": {"minutes": 0, "child": {"type": "threshold", "threshold": {"operator": "<", "value": 70}}}}]}""",
            autoResolveEnabled: true,
            """{"schema_version": 2, "type": "alert_state", "alert_state": {"alert_id": ""}}""",
            """{"snooze": {"smartSnooze": true, "conditions": [{"schema_version": 2, "type": "composite", "composite": {"operator": "and", "conditions": []}}]}}""",
            null);

        issues.Should().Equal(
            new RustValidationIssue("condition", "composite[0].sustained", "minutes_not_positive", "minutes"),
            new RustValidationIssue("auto_resolve", "auto_resolve", "invalid_field", "alert_id"),
            new RustValidationIssue("auto_resolve", "auto_resolve", "field_missing", "state"),
            new RustValidationIssue("snooze", "snooze[0].composite", "list_empty", "conditions"));
    }

    [NativeFact]
    public void Validator_skips_trees_that_are_never_evaluated()
    {
        var validator = new AlertRuleConditionValidator();

        var issues = validator.Validate(
            AlertConditionType.Threshold,
            """{"schema_version": 2, "operator": "<", "value": 70}""",
            autoResolveEnabled: false,
            """{"schema_version": 2, "type": "not", "not": {}}""",
            """{"snooze": {"smartSnooze": false, "conditions": [{"type": "warp_drive"}]}}""",
            null);

        issues.Should().BeEmpty();
    }

    [NativeTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateRule_rejects_conditions_past_the_limits_of_a_rule(bool inSnooze)
    {
        var (controller, db) = CreateController(new AlertRuleConditionValidator());
        var conditions = string.Join(',', Enumerable.Repeat(
            inSnooze
                ? """{"schema_version":2,"type":"threshold","threshold":{"operator":"<","value":70}}"""
                : """{"type":"threshold","threshold":{"operator":"<","value":70}}""",
            AlertRuleLimits.MaxConditions + 1));

        var result = await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = inSnooze ? AlertConditionType.Threshold : AlertConditionType.Composite,
            ConditionParams = Json(inSnooze
                ? """{"schema_version":2,"operator":"<","value":70}"""
                : $$"""{"schema_version":2,"operator":"or","conditions":[{{conditions}}]}"""),
            ClientConfiguration = inSnooze
                ? Json($$$"""{"snooze":{"smartSnooze":true,"conditions":[{{{conditions}}}]}}""")
                : null,
        }, CancellationToken.None);

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(400);
        (await db.AlertRules.CountAsync()).Should().Be(0);
    }

    [NativeTheory]
    [InlineData("StateSpanActive", """{"schema_version": 2, "category": "PumpMode", "is_active": true}""", "state_span_active")]
    [InlineData("Sustained",
        """{"schema_version": 2, "minutes": 10, "child": {"type": "not", "not": {"child": {"type": "state_span_active", "state_span_active": {"category": "PumpMode", "is_active": false}}}}}""",
        "sustained[0].not[0].state_span_active")]
    public async Task CreateRule_rejects_a_generic_state_span_on_the_pump_mode_category(
        string type, string conditionParams, string path)
    {
        var (controller, db) = CreateController(
            new AlertRuleConditionValidator());

        var result = await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Suspended",
            ConditionType = Enum.Parse<AlertConditionType>(type),
            ConditionParams = Json(conditionParams),
        }, CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>().Which.Value
            .Should().BeOfType<ValidationProblemDetails>().Which.Errors
            .Should().BeEquivalentTo(new Dictionary<string, string[]>
            {
                [$"condition:{path}"] = ["pump_mode_category:category"],
            });
        (await db.AlertRules.CountAsync()).Should().Be(0);
    }

    [NativeTheory]
    [InlineData("Threshold", """{"schema_version": 2, "operator": "<", "value": 70, "clear_margin": -5}""", "threshold", "margin_negative:clear_margin")]
    [InlineData("Iob", """{"schema_version": 2, "operator": "==", "value": 2, "clear_margin": 1}""", "iob", "margin_on_equality:clear_margin")]
    [InlineData("Cob", """{"schema_version": 2, "operator": ">", "value": 2, "clear_margin": "1"}""", "cob", "invalid_field:clear_margin")]
    [InlineData("SiteAge", """{"schema_version": 2, "operator": ">=", "minutes": 4320, "clear_margin": 5}""", "site_age", "unknown_field")]
    [InlineData("Not",
        """{"schema_version": 2, "child": {"type": "reservoir", "reservoir": {"operator": "<", "value": 20, "clear_margin": -1}}}""",
        "not[0].reservoir", "margin_negative:clear_margin")]
    [InlineData("Sustained",
        """{"schema_version": 2, "minutes": 15, "child": {"type": "composite", "composite": {"operator": "and", "conditions": [{"type": "iob", "iob": {"operator": ">", "value": 1}}, {"type": "threshold", "threshold": {"operator": "<", "value": 70, "clear_margin": 5}}]}}}""",
        "sustained[0].composite[1].threshold", "margin_under_sustained:clear_margin")]
    [InlineData("RateOfChange", """{"schema_version": 2, "operator": "<=", "value": -1, "clear_margin": 1.5}""", "rate_of_change", "margin_past_zero:clear_margin")]
    public async Task CreateRule_rejects_an_invalid_clear_margin(
        string type, string conditionParams, string path, string error)
    {
        var (controller, db) = CreateController(
            new AlertRuleConditionValidator());

        var result = await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = Enum.Parse<AlertConditionType>(type),
            ConditionParams = Json(conditionParams),
        }, CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>().Which.Value
            .Should().BeOfType<ValidationProblemDetails>().Which.Errors
            .Should().BeEquivalentTo(new Dictionary<string, string[]>
            {
                [$"condition:{path}"] = [error],
            });
        (await db.AlertRules.CountAsync()).Should().Be(0);
    }

    [NativeTheory]
    [InlineData("Threshold", """{"schema_version": 2, "operator": "<", "value": 70, "value_from": {"fact": "target_low"}}""", "threshold", "limit_conflict:value_from")]
    [InlineData("Threshold", """{"schema_version": 2, "operator": "<"}""", "threshold", "field_missing:value")]
    [InlineData("Threshold", """{"schema_version": 2, "operator": ">", "value_from": {"fact": "latest_glucose"}}""", "threshold", "self_reference:value_from")]
    [InlineData("Predicted", """{"schema_version": 2, "operator": "<", "within_minutes": 30, "value_from": {"fact": "latest_glucose", "offset": -1000.5}}""", "predicted", "offset_out_of_range:offset")]
    [InlineData("EventualGlucose", """{"schema_version": 2, "operator": "<", "value_from": {"fact": "target_low", "offset": "-10"}}""", "eventual_glucose", "invalid_field:offset")]
    [InlineData("EventualGlucose", """{"schema_version": 2, "operator": "<", "value_from": {"fact": "max_iob"}}""", "eventual_glucose", "unknown_value:fact")]
    [InlineData("Iob", """{"schema_version": 2, "operator": ">", "value": 2, "value_from": {"fact": "target_low"}}""", "iob", "unknown_field")]
    [InlineData("Sustained",
        """{"schema_version": 2, "minutes": 15, "child": {"type": "threshold", "threshold": {"operator": "<", "value_from": {"fact": "target_low"}, "clear_margin": 5}}}""",
        "sustained[0].threshold", "margin_under_sustained:clear_margin")]
    public async Task CreateRule_rejects_an_invalid_limit_from_a_fact(
        string type, string conditionParams, string path, string error)
    {
        var (controller, db) = CreateController(
            new AlertRuleConditionValidator());

        var result = await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Below target",
            ConditionType = Enum.Parse<AlertConditionType>(type),
            ConditionParams = Json(conditionParams),
        }, CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>().Which.Value
            .Should().BeOfType<ValidationProblemDetails>().Which.Errors
            .Should().BeEquivalentTo(new Dictionary<string, string[]>
            {
                [$"condition:{path}"] = [error],
            });
        (await db.AlertRules.CountAsync()).Should().Be(0);
    }

    [NativeTheory]
    [InlineData("""{"schema_version": 2, "operator": "<", "value": 70, "within_minutes": 30, "curve": "iob", "min_of": ["cob"]}""", "selector_conflict:min_of")]
    [InlineData("""{"schema_version": 2, "operator": "<", "value": 70, "within_minutes": 30, "min_of": ["iob"], "max_of": ["cob"]}""", "selector_conflict:max_of")]
    [InlineData("""{"schema_version": 2, "operator": "<", "value": 70, "within_minutes": 30, "min_of": []}""", "list_empty:min_of")]
    [InlineData("""{"schema_version": 2, "operator": "<", "value": 70, "within_minutes": 30, "curve": "ar2"}""", "unknown_value:curve")]
    [InlineData("""{"schema_version": 2, "operator": "<", "value": 70, "within_minutes": 30, "max_of": ["iob", "Cob"]}""", "unknown_value:max_of")]
    public async Task CreateRule_rejects_an_invalid_curve_selection(string conditionParams, string error)
    {
        var (controller, db) = CreateController(
            new AlertRuleConditionValidator());

        var result = await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Low soon",
            ConditionType = AlertConditionType.Predicted,
            ConditionParams = Json(conditionParams),
        }, CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>().Which.Value
            .Should().BeOfType<ValidationProblemDetails>().Which.Errors
            .Should().BeEquivalentTo(new Dictionary<string, string[]>
            {
                ["condition:predicted"] = [error],
            });
        (await db.AlertRules.CountAsync()).Should().Be(0);
    }

    [NativeTheory]
    [InlineData("Predicted", """{"schema_version": 2, "operator": "<", "value": 70, "within_minutes": 30, "min_of": ["iob", "cob", "uam", "zt"]}""")]
    [InlineData("EventualGlucose", """{"schema_version": 2, "operator": "<", "value": 80, "clear_margin": 5}""")]
    [InlineData("CarbsRequired", """{"schema_version": 2, "operator": ">=", "value": 10}""")]
    public async Task CreateRule_saves_a_curve_selection_and_the_loop_conditions(string type, string conditionParams)
    {
        var (controller, db) = CreateController(
            new AlertRuleConditionValidator());

        var result = await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Loop",
            ConditionType = Enum.Parse<AlertConditionType>(type),
            ConditionParams = Json(conditionParams),
        }, CancellationToken.None);

        result.Result.Should().NotBeOfType<BadRequestObjectResult>();
        (await db.AlertRules.CountAsync()).Should().Be(1);
    }

    [NativeTheory]
    [InlineData("GlucoseChange", """{"schema_version": 2, "operator": "<=", "value": -30, "window_minutes": 15, "clear_margin": 10}""")]
    [InlineData("GlucoseExtreme", """{"schema_version": 2, "of": "max", "operator": ">", "value": 250, "window_minutes": 180}""")]
    [InlineData("GlucoseCount", """{"schema_version": 2, "reading": {"operator": "<", "value": 70}, "window_minutes": 60, "count": {"operator": ">=", "value": 3}}""")]
    [InlineData("GlucoseCount", """{"schema_version": 2, "reading": {"operator": ">", "value": 180}, "window_minutes": 5, "percent": {"operator": ">=", "value": 50.5}}""")]
    public async Task CreateRule_saves_the_windowed_conditions(string type, string conditionParams)
    {
        var (controller, db) = CreateController(
            new AlertRuleConditionValidator());

        var result = await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Window",
            ConditionType = Enum.Parse<AlertConditionType>(type),
            ConditionParams = Json(conditionParams),
        }, CancellationToken.None);

        result.Result.Should().NotBeOfType<BadRequestObjectResult>();
        (await db.AlertRules.CountAsync()).Should().Be(1);
    }

    [NativeTheory]
    [InlineData("GlucoseChange", """{"schema_version": 2, "operator": "<=", "value": -30, "window_minutes": 4}""", "glucose_change", "window_out_of_range:window_minutes")]
    [InlineData("GlucoseExtreme", """{"schema_version": 2, "of": "min", "operator": "<", "value": 70, "window_minutes": 181}""", "glucose_extreme", "window_out_of_range:window_minutes")]
    [InlineData("GlucoseChange", """{"schema_version": 2, "operator": "<=", "value": -30, "window_minutes": 15, "clear_margin": 31}""", "glucose_change", "margin_past_zero:clear_margin")]
    [InlineData("GlucoseExtreme", """{"schema_version": 2, "of": "median", "operator": "<", "value": 70, "window_minutes": 60}""", "glucose_extreme", "unknown_value:of")]
    [InlineData("GlucoseCount", """{"schema_version": 2, "reading": {"operator": "<", "value": 70}, "window_minutes": 60, "count": {"operator": ">=", "value": 3}, "percent": {"operator": ">=", "value": 10}}""", "glucose_count", "selector_conflict:percent")]
    [InlineData("GlucoseCount", """{"schema_version": 2, "reading": {"operator": "<", "value": 70}, "window_minutes": 60}""", "glucose_count", "field_missing:count")]
    [InlineData("GlucoseCount", """{"schema_version": 2, "reading": {"operator": "<", "value": 70}, "window_minutes": 60, "count": {"operator": ">=", "value": 2.5}}""", "glucose_count", "invalid_field:count")]
    [InlineData("GlucoseCount", """{"schema_version": 2, "reading": {"operator": "<", "value": 70}, "window_minutes": 60, "percent": {"operator": ">=", "value": 101}}""", "glucose_count", "invalid_field:percent")]
    [InlineData("GlucoseCount", """{"schema_version": 2, "window_minutes": 60, "count": {"operator": ">=", "value": 3}}""", "glucose_count", "field_missing:reading")]
    [InlineData("GlucoseCount", """{"schema_version": 2, "reading": {"operator": "<", "value": 70}, "window_minutes": 60, "count": {"operator": ">=", "value": 3}, "clear_margin": 1}""", "glucose_count", "unknown_field")]
    public async Task CreateRule_rejects_an_invalid_windowed_condition(
        string type, string conditionParams, string path, string error)
    {
        var (controller, db) = CreateController(
            new AlertRuleConditionValidator());

        var result = await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Window",
            ConditionType = Enum.Parse<AlertConditionType>(type),
            ConditionParams = Json(conditionParams),
        }, CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>().Which.Value
            .Should().BeOfType<ValidationProblemDetails>().Which.Errors
            .Should().BeEquivalentTo(new Dictionary<string, string[]>
            {
                [$"condition:{path}"] = [error],
            });
        (await db.AlertRules.CountAsync()).Should().Be(0);
    }

    [NativeFact]
    public async Task CreateRule_saves_a_valid_clear_margin_as_written()
    {
        var (controller, db) = CreateController(
            new AlertRuleConditionValidator());

        var result = await controller.CreateRule(new CreateAlertRuleRequest
        {
            Name = "Low",
            ConditionType = AlertConditionType.Threshold,
            ConditionParams = Json("""{"schema_version": 2, "operator": "<", "value": 70, "clear_margin": 5}"""),
        }, CancellationToken.None);

        result.Result.Should().NotBeOfType<BadRequestObjectResult>();
        var stored = await db.AlertRules.SingleAsync();
        JsonDocument.Parse(stored.ConditionParams).RootElement.GetProperty("clear_margin").GetDecimal()
            .Should().Be(5m);
    }
}
