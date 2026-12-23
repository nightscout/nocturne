using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.InMemory.Storage.Internal;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Infrastructure.Data.Tests.Repositories;

/// <summary>
/// Tenant scoping of <see cref="AlertRepository"/>: a method without a tenant reads the scope's, one
/// with a tenant pins it over the scope's.
/// </summary>
/// <remarks>
/// EF InMemory honours the <c>e.TenantId == context.TenantId</c> global filter but has no Row-Level
/// Security; <c>AlertRepositorySweepIntegrationTests</c> covers the same reads under RLS.
/// </remarks>
public class AlertRepositoryTenantScopingTests
{
    private static readonly Guid TenantA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    [Fact]
    public async Task GetEnabledRulesAsync_ReadsTheScopesTenantOnly()
    {
        var options = NewStore();
        await SeedAsync(options, ctx =>
        {
            ctx.Tenants.AddRange(NewTenant(TenantA), NewTenant(TenantB));
            ctx.AlertRules.AddRange(
                NewRule(TenantA, "Overnight Low"),
                NewRule(TenantB, "High"),
                NewRule(TenantB, "Low"));
        });

        var repo = Repository(options, scopeTenant: TenantA);

        var rules = await repo.GetEnabledRulesAsync(CancellationToken.None);

        rules.Select(r => r.Name).Should().BeEquivalentTo(["Overnight Low"]);
    }

    [Fact]
    public async Task GetRulesAsync_ReturnsEveryRuleOfTheTenantInSortOrderWithItsChannels()
    {
        var options = NewStore();
        var second = NewRule(TenantA, "Second");
        second.SortOrder = 2;
        second.Description = "described";
        second.ManagedBy = "tracker:1";
        second.ReviewReason = "repaired";
        var first = NewRule(TenantA, "First");
        first.SortOrder = 1;
        first.IsEnabled = false;
        await SeedAsync(options, ctx =>
        {
            ctx.AlertRules.AddRange(second, first, NewRule(TenantB, "Other tenant"));
            ctx.AlertRuleChannels.AddRange(
                NewChannel(TenantA, second.Id, sortOrder: 1, "https://b.example", secret: "ciphertext"),
                NewChannel(TenantA, second.Id, sortOrder: 0, "https://a.example"));
        });
        var repo = Repository(options, scopeTenant: TenantA);

        var rules = await repo.GetRulesAsync(CancellationToken.None);

        rules.Select(r => (r.Rule.Name, r.IsEnabled)).Should().Equal(("First", false), ("Second", true));
        var record = rules[1];
        (record.Description, record.ManagedBy, record.ReviewReason)
            .Should().Be(("described", "tracker:1", "repaired"));
        record.Channels.Select(c => (c.Destination, c.Secret))
            .Should().Equal(("https://a.example", (string?)null), ("https://b.example", "ciphertext"));
        rules[0].Channels.Should().BeEmpty();
    }

    [Fact]
    public async Task GetRuleAsync_ReturnsNullForAnotherTenantsRule()
    {
        var options = NewStore();
        var mine = NewRule(TenantA, "Mine");
        var theirs = NewRule(TenantB, "Theirs");
        await SeedAsync(options, ctx => ctx.AlertRules.AddRange(mine, theirs));
        var repo = Repository(options, scopeTenant: TenantA);

        (await repo.GetRuleAsync(theirs.Id, CancellationToken.None)).Should().BeNull();
        (await repo.GetRuleAsync(mine.Id, CancellationToken.None))!.Rule.Name.Should().Be("Mine");
    }

    [Fact]
    public async Task GetRuleSnapshotsAsync_ReturnsEveryRuleOfTheGivenTenantInSortOrder_NotTheScopes()
    {
        var options = NewStore();
        var second = NewRule(TenantA, "Second");
        second.SortOrder = 2;
        var first = NewRule(TenantA, "First");
        first.SortOrder = 1;
        first.IsEnabled = false;
        await SeedAsync(options, ctx => ctx.AlertRules.AddRange(second, first, NewRule(TenantB, "Other tenant")));
        var repo = Repository(options, scopeTenant: TenantB);

        var rules = await repo.GetRuleSnapshotsAsync(TenantA, CancellationToken.None);

        rules.Select(r => r.Name).Should().Equal("First", "Second");
    }

    [Fact]
    public async Task GetUnacknowledgedExcursionIdsAsync_ReturnsOpenUnacknowledgedExcursionsOfTheManagedRules()
    {
        var options = NewStore();
        var managed = NewRule(TenantA, "Managed");
        managed.ManagedBy = "tracker:1";
        var otherOwner = NewRule(TenantA, "Other owner");
        otherOwner.ManagedBy = "tracker:2";
        var otherTenant = NewRule(TenantB, "Other tenant");
        otherTenant.ManagedBy = "tracker:1";
        var start = new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);
        var open = Guid.NewGuid();
        await SeedAsync(options, ctx =>
        {
            ctx.AlertRules.AddRange(managed, otherOwner, otherTenant);
            ctx.AlertExcursions.AddRange(
                new AlertExcursionEntity { Id = open, TenantId = TenantA, AlertRuleId = managed.Id, StartedAt = start },
                new AlertExcursionEntity
                {
                    Id = Guid.NewGuid(), TenantId = TenantA, AlertRuleId = managed.Id, StartedAt = start,
                    AcknowledgedAt = start.AddMinutes(1),
                },
                new AlertExcursionEntity
                {
                    Id = Guid.NewGuid(), TenantId = TenantA, AlertRuleId = managed.Id, StartedAt = start,
                    EndedAt = start.AddMinutes(1),
                },
                new AlertExcursionEntity { Id = Guid.NewGuid(), TenantId = TenantA, AlertRuleId = otherOwner.Id, StartedAt = start },
                new AlertExcursionEntity { Id = Guid.NewGuid(), TenantId = TenantB, AlertRuleId = otherTenant.Id, StartedAt = start });
        });
        var repo = Repository(options, scopeTenant: TenantA);

        var ids = await repo.GetUnacknowledgedExcursionIdsAsync("tracker:1", CancellationToken.None);

        ids.Should().Equal(open);
    }

    [Fact]
    public async Task GetAutoResolveExcursionsAsync_LeavesOutARuleThatIsOffOrWhoseAutoResolveIs()
    {
        const string conditions = """{"schema_version":2,"type":"threshold","threshold":{"operator":">","value":80}}""";
        var options = NewStore();
        AlertRuleEntity Rule(string name, bool enabled, bool autoResolve)
        {
            var rule = NewRule(TenantA, name);
            (rule.IsEnabled, rule.AutoResolveEnabled, rule.AutoResolveParams) = (enabled, autoResolve, conditions);
            return rule;
        }
        AlertRuleEntity[] rules =
        [
            Rule("Auto-resolve off, conditions kept", enabled: true, autoResolve: false),
            Rule("Auto-resolve on", enabled: true, autoResolve: true),
            Rule("Rule off", enabled: false, autoResolve: true),
        ];
        await SeedAsync(options, ctx =>
        {
            ctx.AlertRules.AddRange(rules);
            ctx.AlertExcursions.AddRange(rules.Select(r => new AlertExcursionEntity
            {
                Id = Guid.NewGuid(), TenantId = TenantA, AlertRuleId = r.Id, StartedAt = DateTime.UtcNow,
            }));
        });

        var excursions = await Repository(options, scopeTenant: TenantA).GetAutoResolveExcursionsAsync(CancellationToken.None);

        excursions.Select(e => e.Rule.Name).Should().Equal("Auto-resolve on");
    }

    [Fact]
    public async Task CountRulesAsync_CountsTheTenantsRulesEnabledOrNot()
    {
        var options = NewStore();
        var disabled = NewRule(TenantA, "Disabled");
        disabled.IsEnabled = false;
        await SeedAsync(options, ctx => ctx.AlertRules.AddRange(
            NewRule(TenantA, "Enabled"), disabled, NewRule(TenantB, "Other tenant")));
        var repo = Repository(options, scopeTenant: TenantA);

        (await repo.CountRulesAsync(CancellationToken.None)).Should().Be(2);
    }

    [Fact]
    public async Task GetExcursionsInHysteresisAsync_SelectsTheScopesTenantByTrackerState()
    {
        var options = NewStore();
        var legacy = NewRule(TenantA, "Legacy hysteresis");
        var resumed = NewRule(TenantA, "Resumed");
        var otherTenant = NewRule(TenantB, "Other tenant");
        var legacyExcursion = Guid.NewGuid();
        var resumedExcursion = Guid.NewGuid();
        var otherTenantExcursion = Guid.NewGuid();
        var start = new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);
        await SeedAsync(options, ctx =>
        {
            ctx.Tenants.AddRange(NewTenant(TenantA), NewTenant(TenantB));
            ctx.AlertRules.AddRange(legacy, resumed, otherTenant);
            ctx.AlertExcursions.AddRange(
                new AlertExcursionEntity { Id = legacyExcursion, TenantId = TenantA, AlertRuleId = legacy.Id, StartedAt = start },
                new AlertExcursionEntity
                {
                    Id = resumedExcursion, TenantId = TenantA, AlertRuleId = resumed.Id, StartedAt = start,
                    HysteresisStartedAt = start.AddMinutes(5),
                },
                new AlertExcursionEntity { Id = otherTenantExcursion, TenantId = TenantB, AlertRuleId = otherTenant.Id, StartedAt = start });
            ctx.AlertTrackerState.AddRange(
                new AlertTrackerStateEntity
                {
                    AlertRuleId = legacy.Id, TenantId = TenantA, State = "hysteresis",
                    ActiveExcursionId = legacyExcursion, UpdatedAt = start.AddMinutes(5),
                },
                new AlertTrackerStateEntity
                {
                    AlertRuleId = resumed.Id, TenantId = TenantA, State = "active",
                    ActiveExcursionId = resumedExcursion, UpdatedAt = start.AddMinutes(6),
                },
                new AlertTrackerStateEntity
                {
                    AlertRuleId = otherTenant.Id, TenantId = TenantB, State = "hysteresis",
                    ActiveExcursionId = otherTenantExcursion, UpdatedAt = start.AddMinutes(5),
                });
        });
        var repo = Repository(options, scopeTenant: TenantA);

        var inHysteresis = await repo.GetExcursionsInHysteresisAsync(CancellationToken.None);

        inHysteresis.Should().BeEquivalentTo([new HysteresisExcursionSnapshot(legacyExcursion, TenantA, legacy.Id, null)]);
    }

    [Fact]
    public async Task GetTenantAlertContextAsync_FromAScopeWithNoTenant_ReadsTheGivenTenantsPatientName()
    {
        var options = NewStore();
        await SeedAsync(options, ctx =>
        {
            ctx.Tenants.AddRange(NewTenant(TenantA), NewTenant(TenantB));
            ctx.PatientRecords.AddRange(
                new PatientRecordEntity { Id = Guid.NewGuid(), TenantId = TenantA, PreferredName = "Alex" },
                new PatientRecordEntity { Id = Guid.NewGuid(), TenantId = TenantB, PreferredName = "Blake" });
        });
        var repo = Repository(options, scopeTenant: Guid.Empty);

        var context = await repo.GetTenantAlertContextAsync(TenantA, CancellationToken.None);

        context!.SubjectName.Should().Be("Alex");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GetTenantAlertContextAsync_WithNoUsablePreferredName_CarriesNoSubjectName(string? preferredName)
    {
        var options = NewStore();
        await SeedAsync(options, ctx =>
        {
            ctx.Tenants.Add(NewTenant(TenantA));
            ctx.PatientRecords.Add(
                new PatientRecordEntity { Id = Guid.NewGuid(), TenantId = TenantA, PreferredName = preferredName });
        });
        var repo = Repository(options, scopeTenant: Guid.Empty);

        var context = await repo.GetTenantAlertContextAsync(TenantA, CancellationToken.None);

        context!.SubjectName.Should().BeNull();
        context.AlertSubjectName.Should().Be(context.DisplayName);
    }

    [Fact]
    public async Task GetTenantAlertContextAsync_WithNoPatientRecord_CarriesNoSubjectName()
    {
        var options = NewStore();
        await SeedAsync(options, ctx => ctx.Tenants.Add(NewTenant(TenantA)));
        var repo = Repository(options, scopeTenant: Guid.Empty);

        var context = await repo.GetTenantAlertContextAsync(TenantA, CancellationToken.None);

        context!.SubjectName.Should().BeNull();
    }

    [Fact]
    public async Task GetExcursionRuleAsync_ReturnsTheExcursionsRule_WithinTheScopesTenantOnly()
    {
        var options = NewStore();
        var lowRule = NewRule(TenantA, "Overnight Low");
        var otherRule = NewRule(TenantB, "High");
        var excursion = Guid.NewGuid();
        var otherTenantExcursion = Guid.NewGuid();
        await SeedAsync(options, ctx =>
        {
            ctx.Tenants.AddRange(NewTenant(TenantA), NewTenant(TenantB));
            ctx.AlertRules.AddRange(lowRule, otherRule);
            ctx.AlertExcursions.AddRange(
                new AlertExcursionEntity { Id = excursion, TenantId = TenantA, AlertRuleId = lowRule.Id, StartedAt = DateTime.UtcNow },
                new AlertExcursionEntity { Id = otherTenantExcursion, TenantId = TenantB, AlertRuleId = otherRule.Id, StartedAt = DateTime.UtcNow });
        });
        var repo = Repository(options, scopeTenant: TenantA);

        (await repo.GetExcursionRuleAsync(excursion, CancellationToken.None))
            .Should().Be(new ExcursionRuleSnapshot(lowRule.Id, "Overnight Low"));
        (await repo.GetExcursionRuleAsync(otherTenantExcursion, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task DeleteExcursionMutesAsync_DeletesEveryMuteOfTheClosedExcursionAndNoOther()
    {
        // SQLite rather than InMemory: the delete is a set-based ExecuteDelete.
        using var store = TestDbContextFactory.CreateSqliteWithTenant(TenantA, "a");
        var rule = NewRule(TenantA, "Low");
        var closed = Guid.NewGuid();
        var stillOpen = Guid.NewGuid();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        await using (var seed = store.CreateContext())
        {
            seed.Subjects.AddRange(
                new SubjectEntity { Id = alice, Name = "Alice" },
                new SubjectEntity { Id = bob, Name = "Bob" });
            seed.AlertRules.Add(rule);
            seed.AlertExcursions.AddRange(
                new AlertExcursionEntity { Id = closed, TenantId = TenantA, AlertRuleId = rule.Id, StartedAt = DateTime.UtcNow },
                new AlertExcursionEntity { Id = stillOpen, TenantId = TenantA, AlertRuleId = rule.Id, StartedAt = DateTime.UtcNow });
            seed.AlertExcursionMutes.AddRange(
                Mute(alice, closed), Mute(bob, closed), Mute(alice, stillOpen));
            await seed.SaveChangesAsync();
        }

        await new AlertRepository(store.ContextFactory.AsNocturneFactory())
            .DeleteExcursionMutesAsync(closed, CancellationToken.None);

        await using var read = store.CreateContext();
        (await read.AlertExcursionMutes.Select(m => new { m.SubjectId, m.AlertExcursionId }).ToListAsync())
            .Should().BeEquivalentTo([new { SubjectId = alice, AlertExcursionId = stillOpen }]);

        static AlertExcursionMuteEntity Mute(Guid subjectId, Guid excursionId) => new()
        {
            Id = Guid.NewGuid(), TenantId = TenantA, SubjectId = subjectId, AlertExcursionId = excursionId,
        };
    }

    private static DbContextOptions<NocturneDbContext> NewStore() =>
        new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase($"alert_repo_tests_{Guid.NewGuid()}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

    private static async Task SeedAsync(DbContextOptions<NocturneDbContext> options, Action<NocturneDbContext> seed)
    {
        await using var ctx = new NocturneDbContext(options);
        seed(ctx);
        await ctx.SaveChangesAsync();
    }

    private static TenantEntity NewTenant(Guid id) => new()
    {
        Id = id,
        Slug = id.ToString("N")[..8],
        DisplayName = id.ToString("N")[..8],
        IsActive = true,
    };

    private static AlertRuleEntity NewRule(
        Guid tenantId, string name, AlertConditionType type = AlertConditionType.Threshold) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        Name = name,
        ConditionType = type,
        ConditionParams = "{}",
        ClientConfiguration = "{}",
        Severity = AlertRuleSeverity.Warning,
        IsEnabled = true,
        SortOrder = 0,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
    };

    private static AlertRuleChannelEntity NewChannel(
        Guid tenantId, Guid ruleId, int sortOrder, string destination, string? secret = null) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        AlertRuleId = ruleId,
        ChannelType = ChannelType.Webhook,
        Destination = destination,
        Secret = secret,
        SortOrder = sortOrder,
    };

    /// <summary>A repository whose scope is resolved to <paramref name="scopeTenant"/>.</summary>
    private static AlertRepository Repository(DbContextOptions<NocturneDbContext> options, Guid scopeTenant) =>
        new(new SuppliedContextFactory(() => new NocturneDbContext(options) { TenantId = scopeTenant }));

    /// <summary>The tenants table has no tenant of its own, so the read names the one it is about.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetTenantAlertContextAsync_IsTheAskedTenants(bool first)
    {
        var options = NewStore();
        await SeedAsync(options, ctx => ctx.Tenants.AddRange(NewTenant(TenantA), NewTenant(TenantB)));
        var asked = first ? TenantA : TenantB;

        var read = await Repository(options, scopeTenant: asked).GetTenantAlertContextAsync(asked, CancellationToken.None);

        read!.TenantId.Should().Be(asked);
    }
}
