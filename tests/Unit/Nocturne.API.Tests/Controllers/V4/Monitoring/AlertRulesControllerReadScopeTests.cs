using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Monitoring;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Tests.Services.Relay;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V4.Monitoring;

/// <summary>
/// The conditions of a saved rule are over data its author may read (<see cref="AlertRuleScopeGuard"/>). What a
/// stored rule tests already stays, whoever saves it.
/// </summary>
[Trait("Category", "Unit")]
public class AlertRulesControllerReadScopeTests
{
    private static readonly Guid Tenant = Guid.CreateVersion7();

    private const string Low = """{"schema_version":2,"operator":"<","value":70}""";
    private const string Reservoir = """{"schema_version":2,"operator":"<=","value":20}""";
    private const string LowReservoirTree = """{"schema_version":2,"type":"reservoir","reservoir":{"operator":"<=","value":20}}""";
    private const string SnoozeWhileReservoir =
        """{"snooze":{"smartSnooze":false,"conditions":[{"schema_version":2,"type":"reservoir","reservoir":{"operator":"<=","value":20}}]}}""";

    private readonly NocturneDbContext _db = new(new DbContextOptionsBuilder<NocturneDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options)
    { TenantId = Tenant };

    [Theory]
    [InlineData(AlertConditionType.Reservoir, Reservoir, null, null)]
    [InlineData(AlertConditionType.Threshold, Low, LowReservoirTree, null)]
    [InlineData(AlertConditionType.Threshold, Low, null, SnoozeWhileReservoir)]
    public async Task ARuleOverDataItsAuthorMayNotRead_IsRefusedAndNamesThePermission(
        AlertConditionType type, string body, string? autoResolve, string? clientConfiguration)
    {
        var refused = await ControllerFor(Scope.AlertsReadWrite, Scope.GlucoseRead)
            .CreateRule(New(type, body, autoResolve, clientConfiguration), CancellationToken.None);

        ShouldNameDevices(refused.Result);
        (await _db.AlertRules.CountAsync()).Should().Be(0);

        (await ControllerFor(Scope.AlertsReadWrite, Scope.GlucoseRead, Scope.DevicesRead)
            .CreateRule(New(type, body, autoResolve, clientConfiguration), CancellationToken.None))
            .Result.Should().BeOfType<CreatedAtActionResult>();
    }

    [Fact]
    public async Task AStoredRuleKeepsItsConditions_WhenOneWhoMayNotReadThemChangesTheRest()
    {
        var rule = await SeedAsync(AlertConditionType.Reservoir, Reservoir);

        (await ControllerFor(Scope.AlertsReadWrite)
            .UpdateRule(rule, Change("Renamed", AlertConditionType.Reservoir, Reservoir), CancellationToken.None))
            .Result.Should().BeOfType<OkObjectResult>();

        (await StoredAsync(rule)).Name.Should().Be("Renamed");
    }

    [Theory]
    [InlineData(AlertConditionType.Reservoir, """{"schema_version":2,"operator":"<=","value":50}""", null, null)]
    [InlineData(AlertConditionType.Threshold, Low, LowReservoirTree, null)]
    [InlineData(AlertConditionType.Threshold, Low, null, SnoozeWhileReservoir)]
    public async Task ChangedConditions_AreJudgedAgain(
        AlertConditionType type, string body, string? autoResolve, string? clientConfiguration)
    {
        var rule = type == AlertConditionType.Reservoir
            ? await SeedAsync(type, Reservoir)
            : await SeedAsync(type, Low);

        var refused = await ControllerFor(Scope.AlertsReadWrite, Scope.GlucoseRead)
            .UpdateRule(rule, Change("Renamed", type, body, autoResolve, clientConfiguration), CancellationToken.None);

        ShouldNameDevices(refused.Result);
        (await StoredAsync(rule)).Name.Should().Be("Stored");
    }

    [Fact]
    public async Task AStoredAutoResolveTree_IsJudgedWhenItIsTurnedOn()
    {
        var rule = await SeedAsync(AlertConditionType.Threshold, Low, LowReservoirTree);

        ShouldNameDevices((await ControllerFor(Scope.AlertsReadWrite, Scope.GlucoseRead)
            .UpdateRule(rule, Change("Renamed", AlertConditionType.Threshold, Low, LowReservoirTree), CancellationToken.None)).Result);
    }

    [Theory]
    [InlineData(RoleSeeds.Owner)]
    [InlineData(RoleSeeds.Admin)]
    [InlineData(RoleSeeds.Caretaker)]
    public void ASeedRoleThatWritesAlerts_MaySaveEveryCondition(string role)
    {
        var granted = Scope.NormalizeMemberPermissions(RoleSeeds.Permissions[role]).ToHashSet();
        Scope.Satisfies(granted, Scope.AlertsReadWrite).Should().BeTrue();

        var bodies = Enum.GetValues<AlertConditionType>().Where(kind => kind != AlertConditionType.StateSpanActive)
            .Select(kind => (Kind: kind, Body: """{"schema_version":2}"""))
            .Concat(Enum.GetValues<StateSpanCategory>().Select(category => (
                Kind: AlertConditionType.StateSpanActive,
                Body: $$"""{"schema_version":2,"category":"{{category}}","is_active":true}""")));
        foreach (var (kind, body) in bodies)
        {
            AlertRuleScopeGuard.FindMissingScope(
                    new ReplayRuleOverride(null, "rule", kind, body, AlertRuleSeverity.Warning, false, false, null), null, granted)
                .Should().BeNull($"{role} may save {kind} {body}");
        }
    }

    private static void ShouldNameDevices(IActionResult? result)
    {
        var problem = result.ShouldBeProblem(StatusCodes.Status403Forbidden);
        problem.Extensions[ProblemCodeExtensions.CodeExtension].Should().Be(AlertRulesController.RuleDataUnreadableCode);
        problem.Extensions[ScopeForbiddenResult.ScopesExtension].Should().BeEquivalentTo(new[] { Scope.DevicesRead });
        problem.Detail.Should().NotContain(Scope.DevicesRead);
    }

    private static CreateAlertRuleRequest New(
        AlertConditionType type, string body, string? autoResolve, string? clientConfiguration) => new()
    {
        Name = "New",
        ConditionType = type,
        ConditionParams = Json(body),
        AutoResolveEnabled = autoResolve is not null,
        AutoResolveParams = Json(autoResolve),
        ClientConfiguration = Json(clientConfiguration),
    };

    private static UpdateAlertRuleRequest Change(
        string name, AlertConditionType type, string body, string? autoResolve = null, string? clientConfiguration = null) => new()
    {
        Name = name,
        ConditionType = type,
        ConditionParams = Json(body),
        IsEnabled = true,
        AutoResolveEnabled = autoResolve is not null,
        AutoResolveParams = Json(autoResolve),
        ClientConfiguration = Json(clientConfiguration),
    };

    private static object? Json(string? json) => json is null ? null : JsonSerializer.Deserialize<JsonElement>(json);

    private Task<AlertRuleEntity> StoredAsync(Guid rule) => _db.AlertRules.AsNoTracking().SingleAsync(r => r.Id == rule);

    private async Task<Guid> SeedAsync(AlertConditionType type, string body, string? autoResolve = null)
    {
        var rule = new AlertRuleEntity
        {
            Id = Guid.CreateVersion7(), TenantId = Tenant, Name = "Stored", ConditionType = type, ConditionParams = body,
            IsEnabled = true, AutoResolveParams = autoResolve,
        };
        _db.AlertRules.Add(rule);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return rule.Id;
    }

    private AlertRulesController ControllerFor(params string[] scopes)
    {
        var contexts = new TestNocturneDbContextFactory(_db);
        var controller = new AlertRulesController(
            TestRelayGate.Off,
            contexts,
            new TenantMembershipRepository(contexts, AccountLinkRoutes.Off),
            new SubjectRepository(contexts, AccountLinkRoutes.Off, TimeProvider.System),
            new AlertRepository(contexts),
            new AlertRuleRepository(contexts, TimeProvider.System),
            new DndWindowRepository(contexts, TimeProvider.System),
            SettableTenantAccessor.Resolved(Tenant),
            Mock.Of<IAlertReferenceService>(),
            Mock.Of<IAlertDeliveryService>(),
            Mock.Of<IRuleScopeClassifier>(),
            new NoConditionIssues(),
            Mock.Of<ISecretEncryptionService>(),
            Rearms.Unannounced(),
            new AlertRuleRetirement(Mock.Of<IExcursionTracker>(), Mock.Of<IExcursionResolutionHandler>(), Mock.Of<IUnevaluableRuleNotice>(), Mock.Of<IAlertSupersessionCheck>()),
            Mock.Of<ILogger<AlertRulesController>>(), TimeProvider.System).AsOwner();
        controller.HttpContext.Items[AuthContextKeys.GrantedScopes] = scopes.ToHashSet();
        return controller;
    }
}
