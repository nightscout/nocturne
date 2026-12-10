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
        AlertConditionType type, object conditionPayload, List<Guid>? supersedes = null)
    {
        await using var db = new NocturneDbContext(_options) { TenantId = _tenantId };
        var id = Guid.NewGuid();
        db.AlertRules.Add(new AlertRuleEntity
        {
            Id = id,
            TenantId = _tenantId,
            Name = "Test",
            ConditionType = type,
            ConditionParams = ConditionSchema.Stamp(JsonSerializer.Serialize(conditionPayload, JsonOptions)),
            ClientConfiguration = "{}",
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

        (await _sut.CheckSupersedesAsync(higher, [lower], CancellationToken.None)).Should().BeNull();
        (await _sut.CheckSupersedesAsync(null, [lower], CancellationToken.None)).Should().BeNull();
    }

    [NativeFact]
    public async Task CheckSupersedes_ItsOwnId_IsRefused()
    {
        var rule = await SeedThresholdAsync();

        (await _sut.CheckSupersedesAsync(rule, [rule], CancellationToken.None)).Should().NotBeNull();
    }

    [NativeFact]
    public async Task CheckSupersedes_AnIdThatIsNotTheTenantsRule_IsRefused()
    {
        var rule = await SeedThresholdAsync();

        (await _sut.CheckSupersedesAsync(rule, [Guid.NewGuid()], CancellationToken.None)).Should().NotBeNull();
    }

    [NativeFact]
    public async Task CheckSupersedes_ACycleThroughAnotherRule_IsRefused()
    {
        var top = await SeedThresholdAsync();
        var middle = await SeedThresholdAsync(top);

        (await _sut.CheckSupersedesAsync(top, [middle], CancellationToken.None)).Should().NotBeNull();
    }

    [NativeFact]
    public async Task CheckSupersedes_TwoRulesSupersedingOneRule_IsNotACycle()
    {
        var lower = await SeedThresholdAsync();
        await SeedThresholdAsync(lower);
        var other = await SeedThresholdAsync();

        (await _sut.CheckSupersedesAsync(other, [lower], CancellationToken.None)).Should().BeNull();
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
