using System.Text.Json;
using FluentAssertions;
using Nocturne.Alerts.Corpus;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Alerts;

[Trait("Category", "Unit")]
public class AlertReferenceServiceTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    private readonly DbContextOptions<NocturneDbContext> _options;
    private readonly IDbContextFactory<NocturneDbContext> _factory;
    private readonly AlertReferenceService _sut;

    private readonly Guid _tenantId = Guid.NewGuid();

    public AlertReferenceServiceTests()
    {
        _options = new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase($"alert_reference_tests_{Guid.NewGuid()}")
            .Options;
        using (var db = new NocturneDbContext(_options))
        {
            db.Database.EnsureCreated();
        }
        _factory = TestDbContextFactory.ForOptions(_options, _tenantId);

        var tenantAccessor = SettableTenantAccessor.Resolved(_tenantId);

        _sut = new AlertReferenceService(
            new AlertRepository(_factory.AsNocturneFactory()),
            tenantAccessor,
            NullLogger<AlertReferenceService>.Instance);
    }

    private async Task<Guid> SeedRuleAsync(
        AlertConditionType type, object conditionPayload, List<Guid>? supersedes = null,
        AlertRuleSeverity severity = AlertRuleSeverity.Warning, string name = "Test",
        string? autoResolve = null, bool autoResolves = true, string clientConfiguration = "{}")
    {
        await using var db = new NocturneDbContext(_options) { TenantId = _tenantId };
        var id = Guid.NewGuid();
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = id,
            TenantId = _tenantId,
            Name = name,
            Severity = severity,
            ConditionType = type,
            ConditionParams = ConditionSchema.Stamp(JsonSerializer.Serialize(conditionPayload, JsonOptions)),
            ClientConfiguration = clientConfiguration,
            AutoResolveEnabled = autoResolve is not null && autoResolves,
            AutoResolveParams = autoResolve,
            IsEnabled = true,
            Supersedes = supersedes,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private Task<Guid> SeedThresholdAsync(params Guid[] supersedes) =>
        SeedRuleAsync(AlertConditionType.Threshold, new ThresholdCondition("<", 70m), [.. supersedes]);

    // ---- CheckSupersedesAsync ----

    [NativeFact]
    public async Task CheckSupersedes_TenantRules_AreAccepted()
    {
        var lower = await SeedThresholdAsync();
        var higher = await SeedThresholdAsync();

        (await _sut.CheckSupersedesAsync(higher, AlertRuleSeverity.Warning, [lower], CancellationToken.None)).Should().BeNull();
        (await _sut.CheckSupersedesAsync(null, AlertRuleSeverity.Warning, [lower], CancellationToken.None)).Should().BeNull();
    }

    [NativeFact]
    public async Task CheckSupersedes_ItsOwnId_IsRefused()
    {
        var rule = await SeedThresholdAsync();

        (await _sut.CheckSupersedesAsync(rule, AlertRuleSeverity.Warning, [rule], CancellationToken.None)).Should().NotBeNull();
    }

    [NativeFact]
    public async Task CheckSupersedes_AnIdThatIsNotTheTenantsRule_IsRefused()
    {
        var rule = await SeedThresholdAsync();

        (await _sut.CheckSupersedesAsync(rule, AlertRuleSeverity.Warning, [Guid.NewGuid()], CancellationToken.None)).Should().NotBeNull();
    }

    [NativeFact]
    public async Task CheckSupersedes_ACycleThroughAnotherRule_IsRefused()
    {
        var top = await SeedThresholdAsync();
        var middle = await SeedThresholdAsync(top);

        (await _sut.CheckSupersedesAsync(top, AlertRuleSeverity.Warning, [middle], CancellationToken.None)).Should().NotBeNull();
    }

    [NativeFact]
    public async Task CheckSupersedes_TwoRulesSupersedingOneRule_IsNotACycle()
    {
        var lower = await SeedThresholdAsync();
        await SeedThresholdAsync(lower);
        var other = await SeedThresholdAsync();

        (await _sut.CheckSupersedesAsync(other, AlertRuleSeverity.Warning, [lower], CancellationToken.None)).Should().BeNull();
    }

    private Task<Guid> SeedAsync(string name, AlertRuleSeverity severity, params Guid[] supersedes) =>
        SeedRuleAsync(AlertConditionType.Threshold, new ThresholdCondition("<", 70m), [.. supersedes], severity, name);

    [NativeTheory]
    [InlineData(AlertRuleSeverity.Info, false)]
    [InlineData(AlertRuleSeverity.Warning, false)]
    [InlineData(AlertRuleSeverity.Critical, true)]
    public async Task CheckSupersedes_ALessSevereRuleOverACriticalOne_IsRefused(AlertRuleSeverity severity, bool accepted)
    {
        var lower = await SeedAsync("Urgent low", AlertRuleSeverity.Critical);
        var higher = await SeedAsync("Low", AlertRuleSeverity.Critical);

        foreach (var rule in new Guid?[] { higher, null })
        {
            var refusal = await _sut.CheckSupersedesAsync(rule, severity, [lower], CancellationToken.None);
            if (accepted)
                refusal.Should().BeNull();
            else
                refusal.Should().Contain("'Urgent low'");
        }
    }

    [NativeFact]
    public async Task CheckSupersedes_AMoreSevereRuleBehindAnotherRule_IsRefused()
    {
        var lowest = await SeedAsync("Lowest", AlertRuleSeverity.Critical);
        var middle = await SeedAsync("Middle", AlertRuleSeverity.Critical, lowest);
        var top = await SeedAsync("Top", AlertRuleSeverity.Warning);
        var bridge = await SeedAsync("Bridge", AlertRuleSeverity.Info);

        (await _sut.CheckSupersedesAsync(top, AlertRuleSeverity.Warning, [middle], CancellationToken.None))
            .Should().NotBeNull();
        (await _sut.CheckSupersedesAsync(bridge, AlertRuleSeverity.Info, [], CancellationToken.None)).Should().BeNull();
    }

    [NativeFact]
    public async Task CheckSupersedes_ASeverityChangeAloneThatPutsALessSevereRuleAbove_IsRefusedOnEitherRule()
    {
        var lower = await SeedAsync("Lower", AlertRuleSeverity.Warning);
        var higher = await SeedAsync("Higher", AlertRuleSeverity.Warning, lower);

        (await _sut.CheckSupersedesAsync(higher, AlertRuleSeverity.Info, null, CancellationToken.None))
            .Should().Contain("this rule would supersede rule 'Lower'");
        (await _sut.CheckSupersedesAsync(lower, AlertRuleSeverity.Critical, null, CancellationToken.None))
            .Should().Contain("rule 'Higher' would supersede this rule");
        (await _sut.CheckSupersedesAsync(higher, AlertRuleSeverity.Critical, null, CancellationToken.None)).Should().BeNull();
        (await _sut.CheckSupersedesAsync(lower, AlertRuleSeverity.Info, null, CancellationToken.None)).Should().BeNull();
        (await _sut.CheckSupersedesAsync(higher, AlertRuleSeverity.Info, [], CancellationToken.None)).Should().BeNull();
    }

    [NativeFact]
    public async Task CheckSupersedes_APairStoredBeforeTheRule_DoesNotStopAnEditThatKeepsIt()
    {
        var lower = await SeedAsync("Lower", AlertRuleSeverity.Critical);
        var other = await SeedAsync("Other", AlertRuleSeverity.Critical);
        var higher = await SeedAsync("Higher", AlertRuleSeverity.Warning, lower);

        (await _sut.CheckSupersedesAsync(higher, AlertRuleSeverity.Warning, [lower], CancellationToken.None)).Should().BeNull();
        (await _sut.CheckSupersedesAsync(lower, AlertRuleSeverity.Critical, null, CancellationToken.None)).Should().BeNull();
        (await _sut.CheckSupersedesAsync(higher, AlertRuleSeverity.Warning, [lower, other], CancellationToken.None))
            .Should().Contain("'Other'");
    }

    // ---- FindReferencingRulesAsync ----

    [NativeFact]
    public async Task FindReferencing_DirectAlertStateReference_ReturnsReferencingId()
    {
        var target = await SeedRuleAsync(AlertConditionType.Threshold,
            new ThresholdCondition("<", 70m));
        var referencingId = await SeedRuleAsync(AlertConditionType.AlertState,
            new AlertStateCondition(target, "firing", null));

        var refs = await _sut.FindReferencingRulesAsync(target, CancellationToken.None);

        refs.Should().BeEquivalentTo(new[] { referencingId });
    }

    [NativeFact]
    public async Task FindReferencing_NestedInComposite_ReturnsReferencingId()
    {
        var target = await SeedRuleAsync(AlertConditionType.Threshold,
            new ThresholdCondition("<", 70m));
        var nested = new CompositeCondition("and", new List<ConditionNode>
        {
            new("threshold", Threshold: new ThresholdCondition(">", 250m)),
            new("alert_state", AlertState: new AlertStateCondition(target, "firing", null)),
        });
        var referencingId = await SeedRuleAsync(AlertConditionType.Composite, nested);

        var refs = await _sut.FindReferencingRulesAsync(target, CancellationToken.None);

        refs.Should().BeEquivalentTo(new[] { referencingId });
    }

    [NativeFact]
    public async Task FindReferencing_NoReferences_ReturnsEmpty()
    {
        var target = await SeedRuleAsync(AlertConditionType.Threshold,
            new ThresholdCondition("<", 70m));
        await SeedRuleAsync(AlertConditionType.Threshold, new ThresholdCondition(">", 200m));

        var refs = await _sut.FindReferencingRulesAsync(target, CancellationToken.None);

        refs.Should().BeEmpty();
    }

    [NativeFact]
    public async Task FindReferencing_counts_the_auto_resolve_and_smart_snooze_trees_a_rule_uses_and_no_others()
    {
        var target = await SeedRuleAsync(AlertConditionType.Threshold, new ThresholdCondition("<", 70m));
        var other = new ThresholdCondition("<", 60m);
        var resolving = await SeedRuleAsync(AlertConditionType.Threshold, other, autoResolve: AlertStateTrees.NotFiring(target));
        var snoozing = await SeedRuleAsync(AlertConditionType.Threshold, other,
            clientConfiguration: AlertStateTrees.Snoozing(target));
        await SeedRuleAsync(AlertConditionType.Threshold, other, autoResolve: AlertStateTrees.NotFiring(target), autoResolves: false);
        await SeedRuleAsync(AlertConditionType.Threshold, other,
            clientConfiguration: AlertStateTrees.Snoozing(target, smart: false));

        var refs = await _sut.FindReferencingRulesAsync(target, CancellationToken.None);

        refs.Should().BeEquivalentTo(new[] { resolving, snoozing });
        (await _sut.DetectCycleAsync(target, [resolving], CancellationToken.None))
            .Should().BeFalse("an auto-resolve tree does not decide whether its rule fires");
    }

    [NativeFact]
    public async Task FindMissingAuxiliaryTargets_names_only_a_rule_the_tenant_does_not_have()
    {
        var stored = await SeedRuleAsync(AlertConditionType.Threshold, new ThresholdCondition("<", 70m));

        (await _sut.FindMissingAuxiliaryTargetsAsync(AlertStateTrees.NotFiring(stored), null, CancellationToken.None)).Should().BeEmpty();
        (await _sut.FindMissingAuxiliaryTargetsAsync(AlertStateTrees.NotFiring(Guid.NewGuid()), null, CancellationToken.None))
            .Should().ContainSingle().Which.Should().BeEquivalentTo(new { Scope = "auto_resolve", Reason = "not_found", Field = "alert_id" });
    }

    // ---- DetectCycleAsync ----

    [NativeFact]
    public async Task DetectCycle_SelfReference_ReturnsTrue()
    {
        var ruleId = Guid.NewGuid();
        var cycle = await _sut.DetectCycleAsync(ruleId, [ruleId], CancellationToken.None);

        cycle.Should().BeTrue();
    }

    [NativeFact]
    public async Task DetectCycle_TwoStepCycle_ReturnsTrue()
    {
        // ruleA -> ruleB -> ruleA  (we're updating ruleA's tree to reference ruleB)
        var ruleA = Guid.NewGuid();
        var ruleB = await SeedRuleAsync(AlertConditionType.AlertState,
            new AlertStateCondition(ruleA, "firing", null));

        var cycle = await _sut.DetectCycleAsync(ruleA, [ruleB], CancellationToken.None);

        cycle.Should().BeTrue();
    }

    [NativeFact]
    public async Task DetectCycle_AcyclicChain_ReturnsFalse()
    {
        // ruleA -> ruleB -> ruleC (terminates)
        var ruleA = Guid.NewGuid();
        var ruleC = await SeedRuleAsync(AlertConditionType.Threshold,
            new ThresholdCondition("<", 70m));
        var ruleB = await SeedRuleAsync(AlertConditionType.AlertState,
            new AlertStateCondition(ruleC, "firing", null));

        var cycle = await _sut.DetectCycleAsync(ruleA, [ruleB], CancellationToken.None);

        cycle.Should().BeFalse();
    }

    [NativeFact]
    public async Task DetectCycle_NoRuleId_AlwaysFalse()
    {
        // Create path: ruleId is unknown -> can't form a cycle.
        var cycle = await _sut.DetectCycleAsync(ruleId: null, [Guid.NewGuid()], CancellationToken.None);

        cycle.Should().BeFalse();
    }
}
