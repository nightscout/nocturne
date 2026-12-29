using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Xunit;

namespace Nocturne.API.Tests.Authorization;

/// <summary>
/// Guards the read side of the alert replay surface. Both actions are POSTs that persist nothing,
/// so the write sweep exempts them, but the response carries the tenant's glucose, treatment and
/// device history as fact timelines over a caller-chosen window.
/// </summary>
[Trait("Category", "Unit")]
public class AlertReplayReadScopeTests
{
    private static AlertReplayResult OneTimelinePerCategory() =>
        new(DateTime.UnixEpoch, DateTime.UnixEpoch.AddHours(24), [])
        {
            FactTimelines = new Dictionary<string, IReadOnlyList<FactSnapshotPoint>>(StringComparer.Ordinal)
            {
                ["latest_glucose"] = [new FactSnapshotPoint(1, 42m)],
                ["iob"] = [new FactSnapshotPoint(1, 1.5m)],
                ["reservoir"] = [new FactSnapshotPoint(1, 80m)],
            },
        };

    private static IReadOnlySet<string> Granted(params string[] scopes) =>
        new HashSet<string>(scopes, StringComparer.Ordinal);

    /// <summary>The maximum a guest link can hold that is not the alerts category.</summary>
    private static string[] GuestScopesWithoutAlerts() =>
        Scope.Normalize([Scope.HealthRead, Scope.TherapyRead, Scope.ReportsRead]).ToArray();

    private static string[] ViewerScopes() =>
        Scope.NormalizeMemberPermissions(
            RoleSeeds.Permissions[RoleSeeds.Viewer]).ToArray();

    [Fact]
    public void What_met_a_fire_is_shown_by_the_scope_of_its_value()
    {
        var glucose = new AlertMetPoint(0, AlertConditionType.Predicted, ForecastCurve.Cob, 25, 62m);
        var carbs = new AlertMetPoint(1, AlertConditionType.CarbsRequired, null, null, 12m);
        var result = OneTimelinePerCategory() with
        {
            Events =
            [
                new AlertReplayEvent(DateTime.UnixEpoch, Guid.NewGuid(), "low soon", AlertRuleSeverity.Warning) { MetBy = [glucose, carbs] },
            ],
        };
        IReadOnlyList<AlertMetPoint>? For(params string[] scopes) =>
            AlertReplayReadScopeGuard.Redact(result, Granted(scopes)).Events.Single().MetBy;

        For(Scope.AlertsRead).Should().BeNull();
        For(Scope.AlertsRead, Scope.GlucoseRead).Should().Equal(glucose);
        For(Scope.AlertsRead, Scope.TreatmentsRead).Should().Equal(carbs);
        For(Scope.AlertsRead, Scope.GlucoseRead, Scope.TreatmentsRead).Should().Equal(glucose, carbs);

        var target = new AlertMetPoint(0, AlertConditionType.Threshold, null, null, 66m, 70m, AlertLimitFact.TargetLow, -10m);
        AlertMetByReadScopeGuard.Redact([target], Granted(Scope.GlucoseRead))
            .Should().Equal(new AlertMetPoint(0, AlertConditionType.Threshold, null, null, 66m));
        AlertMetByReadScopeGuard.Redact([target], Granted(Scope.GlucoseRead, Scope.TherapyRead)).Should().Equal(target);
    }

    // ── admission ─────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(nameof(AlertReplayController.Replay))]
    [InlineData(nameof(AlertReplayController.ReplayDryRun))]
    [InlineData(nameof(AlertReplayController.FindFirings))]
    public void ViewerRole_IsRefused(string action)
    {
        ViewerScopes().Should().NotContain(Scope.AlertsRead);

        Evaluate(action, authenticated: true, ViewerScopes())
            .Should().BeOfType<ScopeForbiddenResult>("a Viewer holds no alerts scope");
    }

    [Theory]
    [InlineData(nameof(AlertReplayController.Replay))]
    [InlineData(nameof(AlertReplayController.ReplayDryRun))]
    [InlineData(nameof(AlertReplayController.FindFirings))]
    public void GuestSessionWithoutTheAlertsCategory_IsRefused(string action)
    {
        Evaluate(action, authenticated: true, GuestScopesWithoutAlerts())
            .Should().BeOfType<ScopeForbiddenResult>();
    }

    /// <summary>
    /// A public share may hold <see cref="Scope.AlertsRead"/> to show a firing alarm, and replay is
    /// alert configuration, so <see cref="Nocturne.API.Authorization.DenyNoAccountViewerAttribute"/>
    /// refuses it whatever the link shares.
    /// </summary>
    [Theory]
    [InlineData(nameof(AlertReplayController.Replay))]
    [InlineData(nameof(AlertReplayController.ReplayDryRun))]
    [InlineData(nameof(AlertReplayController.FindFirings))]
    public void AnonymousShareLink_IsRefused(string action)
    {
        Scope.PublicShareScopes.Should().Contain(Scope.AlertsRead);

        Evaluate(action, authenticated: false, [.. Scope.PublicShareScopes])
            .Should().BeOfType<ForbidResult>();
    }

    [Theory]
    [InlineData(nameof(AlertReplayController.Replay))]
    [InlineData(nameof(AlertReplayController.ReplayDryRun))]
    [InlineData(nameof(AlertReplayController.FindFirings))]
    public void AlertsGrant_IsAdmitted(string action)
    {
        Evaluate(action, authenticated: true, [Scope.AlertsRead]).Should().BeNull();
        Evaluate(action, authenticated: true, [Scope.AlertsReadWrite]).Should().BeNull();
        Evaluate(action, authenticated: true, [Scope.FullAccess]).Should().BeNull();
    }

    /// <summary>
    /// Every seed role whose job includes authoring or reviewing alert rules must keep reaching the
    /// simulator, or the gate has broken the surface it protects.
    /// </summary>
    [Theory]
    [InlineData(RoleSeeds.Owner)]
    [InlineData(RoleSeeds.Admin)]
    [InlineData(RoleSeeds.Caretaker)]
    [InlineData(RoleSeeds.Clinician)]
    public void AlertHoldingSeedRoles_KeepReachingReplay(string role)
    {
        var scopes = Scope.NormalizeMemberPermissions(
            RoleSeeds.Permissions[role]).ToArray();

        Evaluate(nameof(AlertReplayController.Replay), authenticated: true, scopes).Should().BeNull();
    }

    // ── per-category redaction ────────────────────────────────────────────────────────────────

    [Fact]
    public void Redact_AlertsOnlyGrant_DropsEveryFactTimeline()
    {
        var result = AlertReplayReadScopeGuard.Redact(
            OneTimelinePerCategory(), Granted(Scope.AlertsRead));

        result.FactTimelines.Should().BeEmpty();
    }

    [Fact]
    public void Redact_GlucoseGrant_KeepsOnlyTheGlucoseFacts()
    {
        var result = AlertReplayReadScopeGuard.Redact(
            OneTimelinePerCategory(), Granted(Scope.AlertsRead, Scope.GlucoseRead));

        result.FactTimelines.Keys.Should().BeEquivalentTo(["latest_glucose"]);
    }

    [Fact]
    public void Redact_ReadWriteGrant_SatisfiesTheReadCategory()
    {
        var result = AlertReplayReadScopeGuard.Redact(
            OneTimelinePerCategory(), Granted(Scope.TreatmentsReadWrite));

        result.FactTimelines.Keys.Should().BeEquivalentTo(["iob"]);
    }

    [Fact]
    public void Redact_FullAccess_KeepsEveryFactTimeline()
    {
        var result = AlertReplayReadScopeGuard.Redact(
            OneTimelinePerCategory(), Granted(Scope.FullAccess));

        result.FactTimelines.Should().HaveCount(3);
    }

    [Fact]
    public void Redact_UnknownFactKey_IsDropped()
    {
        var withStray = OneTimelinePerCategory() with
        {
            FactTimelines = new Dictionary<string, IReadOnlyList<FactSnapshotPoint>>(StringComparer.Ordinal)
            {
                ["not_a_declared_fact"] = [new FactSnapshotPoint(1, 1m)],
            },
        };

        AlertReplayReadScopeGuard.Redact(withStray, Granted(Scope.FullAccess))
            .FactTimelines.Should().BeEmpty("a fact with no declared category must fail closed");
    }

    /// <summary>
    /// The categories are declared on the facts themselves, so a new fact cannot reach the wire
    /// under a scope the taxonomy does not know or that no share category governs.
    /// </summary>
    [Fact]
    public void EveryReplayFact_DeclaresAGovernedReadScope()
    {
        var facts = typeof(SensorContext)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.GetCustomAttribute<ReplayFactAttribute>(inherit: false))
            .Where(a => a is not null)
            .Select(a => a!)
            .ToList();

        facts.Should().HaveCountGreaterThan(10, "the scan must find the fact surface");

        foreach (var fact in facts)
        {
            ShareDataCategories.GoverningScopes.Should().Contain(fact.Scope,
                $"replay fact '{fact.Key}' declares '{fact.Scope}', which governs no data category");
        }
    }

    // ── handler wiring ────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(nameof(AlertReplayController.Replay))]
    [InlineData(nameof(AlertReplayController.ReplayDryRun))]
    public async Task Handler_RedactsTheCategoriesTheCallerLacks(string action)
    {
        var service = new Mock<IAlertReplayService>();
        service
            .Setup(s => s.ReplayAsync(
                It.IsAny<DateOnly?>(), It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OneTimelinePerCategory());
        service
            .Setup(s => s.ReplayDryRunAsync(
                It.IsAny<DateOnly?>(), It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<ReplayRuleOverride>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OneTimelinePerCategory());

        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = Granted(Scope.AlertsRead, Scope.DevicesRead);

        var controller = new AlertReplayController(service.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };

        var response = action == nameof(AlertReplayController.Replay)
            ? await controller.Replay(new AlertReplayRequest(null, null), CancellationToken.None)
            : await controller.ReplayDryRun(
                new AlertReplayDryRunRequest(null, null, NewRuleDefinition()), CancellationToken.None);

        var result = response.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<AlertReplayResult>().Subject;

        result.FactTimelines.Keys.Should().BeEquivalentTo(["reservoir"]);
    }

    // ── the rule a request brings ─────────────────────────────────────────────────────────────

    private const string Threshold = """{"schema_version":2,"operator":"<","value":70}""";
    private const string Bolus = """{"schema_version":2,"operator":">=","minutes":60}""";

    public static TheoryData<AlertConditionType, string, string?, string[]> RulesOfARequest => new()
    {
        { AlertConditionType.Threshold, Threshold, null, [Scope.GlucoseRead] },
        { AlertConditionType.Reservoir, """{"schema_version":2,"operator":"<=","value":20}""", null, [Scope.DevicesRead] },
        { AlertConditionType.TimeSinceLastBolus, Bolus, null, [Scope.TreatmentsRead] },
        { AlertConditionType.SleepSessionActive, """{"schema_version":2,"is_active":true}""", null, [Scope.SleepRead] },
        { AlertConditionType.StateSpanActive, """{"schema_version":2,"category":"Exercise","is_active":true}""", null, [Scope.TreatmentsRead] },
        { AlertConditionType.StateSpanActive, """{"schema_version":2,"category":"PumpConnectivity","is_active":true}""", null, [Scope.DevicesRead] },
        {
            AlertConditionType.Threshold, """{"schema_version":2,"operator":"<","value_from":{"fact":"target_low"}}""", null,
            [Scope.GlucoseRead, Scope.TherapyRead]
        },
        {
            AlertConditionType.Composite,
            """{"schema_version":2,"operator":"and","conditions":[{"type":"not","not":{"child":{"type":"threshold","threshold":{"operator":"<","value":70}}}},{"type":"sustained","sustained":{"minutes":5,"child":{"type":"time_since_last_bolus","time_since_last_bolus":{"operator":">=","minutes":60}}}}]}""",
            null, [Scope.GlucoseRead, Scope.TreatmentsRead]
        },
        {
            AlertConditionType.Reservoir, """{"schema_version":2,"operator":"<=","value":20}""",
            """{"schema_version":2,"type":"threshold","threshold":{"operator":"<","value":70}}""", [Scope.DevicesRead, Scope.GlucoseRead]
        },
        { AlertConditionType.TimeOfDay, """{"schema_version":2,"from":"08:00","to":"09:00"}""", null, [] },
    };

    [Theory]
    [MemberData(nameof(RulesOfARequest))]
    public async Task ARuleOfTheRequest_NeedsTheReadScopeOfEveryRecordItTests(
        AlertConditionType type, string conditionParams, string? autoResolveParams, string[] needed)
    {
        var rule = NewRuleDefinition() with
        {
            ConditionType = type,
            ConditionParams = conditionParams,
            AutoResolveEnabled = autoResolveParams is not null,
            AutoResolveParams = autoResolveParams,
        };

        (await AnswersAsync(rule, [Scope.AlertsRead, .. needed])).Should().AllBeOfType<OkObjectResult>();
        foreach (var missing in needed)
        {
            (await AnswersAsync(rule, [Scope.AlertsReadWrite, .. needed.Where(scope => scope != missing)]))
                .Should().AllBeOfType<ScopeForbiddenResult>($"the rule tests what {missing} reads");
        }
    }

    [Fact]
    public void EveryKindOfCondition_HasItsReadScopes()
    {
        foreach (var kind in Enum.GetValues<AlertConditionType>().Where(kind => kind != AlertConditionType.StateSpanActive))
        {
            var definition = NewRuleDefinition();
            AlertRuleScopeGuard.ScopesOf(new ReplayRuleOverride(
                    null, "rule", kind, definition.ConditionParams, definition.Severity, false, false, null))
                .Should().NotContain(Scope.FullAccess, $"{kind} needs an entry in {nameof(AlertRuleScopeGuard)}");
        }
    }

    [Theory]
    [InlineData(RoleSeeds.Owner)]
    [InlineData(RoleSeeds.Admin)]
    [InlineData(RoleSeeds.Caretaker)]
    [InlineData(RoleSeeds.Clinician)]
    public async Task AlertHoldingSeedRoles_TryEveryKindOfRule(string role)
    {
        var scopes = Scope.NormalizeMemberPermissions(RoleSeeds.Permissions[role]).ToArray();
        foreach (var kind in Enum.GetValues<AlertConditionType>())
        {
            var rule = NewRuleDefinition() with
            {
                ConditionType = kind,
                ConditionParams = kind == AlertConditionType.StateSpanActive ? """{"schema_version":2,"category":"Travel","is_active":true}""" : "{}",
            };
            (await AnswersAsync(rule, scopes)).Should().AllBeOfType<OkObjectResult>($"{role} may try a {kind} rule");
        }
    }

    private static async Task<IReadOnlyList<IActionResult?>> AnswersAsync(ReplayRuleDefinition rule, string[] scopes)
    {
        var service = new Mock<IAlertReplayService>();
        service
            .Setup(s => s.ReplayDryRunAsync(
                It.IsAny<DateOnly?>(), It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(),
                It.IsAny<ReplayRuleOverride>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OneTimelinePerCategory());
        service
            .Setup(s => s.FindFiringsAsync(It.IsAny<ReplayRuleOverride>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AlertFiringSearchResult(DateTime.UnixEpoch, DateTime.UnixEpoch, HasReadings: true, Total: 0, []));
        var httpContext = new DefaultHttpContext();
        httpContext.Items["GrantedScopes"] = Granted(scopes);
        var controller = new AlertReplayController(service.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
        return
        [
            (await controller.ReplayDryRun(new AlertReplayDryRunRequest(null, null, rule), CancellationToken.None)).Result,
            (await controller.FindFirings(new AlertFiringSearchRequest(rule), CancellationToken.None)).Result,
        ];
    }

    private static ReplayRuleDefinition NewRuleDefinition() => new(
        Id: null,
        Name: "rule",
        ConditionType: AlertConditionType.Reservoir,
        ConditionParams: "{}",
        Severity: AlertRuleSeverity.Warning,
        AllowThroughDnd: false,
        AutoResolveEnabled: false,
        AutoResolveParams: null);

    private static IActionResult? Evaluate(string actionName, bool authenticated, string[] grantedScopes) =>
        ActionGate.Evaluate(
            typeof(AlertReplayController),
            actionName,
            new HashSet<string>(grantedScopes, StringComparer.Ordinal),
            new AuthContext { IsAuthenticated = authenticated });
}
