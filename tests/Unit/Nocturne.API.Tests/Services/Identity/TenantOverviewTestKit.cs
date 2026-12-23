using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.API.Reports;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Platform;
using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Goals;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Abstractions;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Identity;

/// <summary>
/// Owns the databases a test class opens: <see cref="TenantOverviewService"/> reads people on several
/// threads, so each context gets a connection of its own to a shared-cache database.
/// </summary>
public abstract class TenantOverviewDatabases : IDisposable
{
    private readonly List<SqliteTestDatabase> _databases = [];

    protected DbContextOptions<NocturneDbContext> NewOptions()
    {
        var database = TestDbContextFactory.CreateSqliteSharedCache();
        lock (_databases)
            _databases.Add(database);
        return database.Options;
    }

    public void Dispose()
    {
        foreach (var database in _databases)
            database.Dispose();
    }
}

/// <summary>
/// The membership store and the per-tenant scope plumbing the cross-tenant overview and review
/// tests share.
/// </summary>
internal static class TenantOverviewTestKit
{
    /// <summary>
    /// The tenant cache of each scope of <paramref name="services"/>, over one local store, for a reader of the
    /// <c>full</c> partition. Needs the scope's <see cref="ITenantAccessor"/>.
    /// </summary>
    public static void AddTenantCache(IServiceCollection services)
    {
        var local = new MemoryCache(new MemoryCacheOptions());
        var distributed = TestTenantCache.Distributed(local);
        var flights = new CacheFlights();
        var partition = Mock.Of<IReaderCachePartition>(p => p.Current == "full");
        var live = Mock.Of<IDemoModeService>(d => d.IsEnabled == false);
        services.AddScoped<ITenantCache>(sp => new TenantCache(
            distributed, local, flights, sp.GetRequiredService<ITenantAccessor>(), partition, live));
    }

    /// <summary>A caller in no group as staff.</summary>
    public static Mock<ITeamRepository> InNoGroup()
    {
        var teams = new Mock<ITeamRepository>();
        teams.Setup(t => t.GetFirstGroupOfPeopleAsync(It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, Guid>());
        return teams;
    }

    public static Guid SeedMembership(
        DbContextOptions<NocturneDbContext> options,
        Guid subjectId,
        string slug,
        List<string>? rolePermissions,
        List<string>? directPermissions = null,
        bool tenantActive = true,
        bool limitTo24Hours = false,
        DateTime? lastReadingAt = null,
        DateTime? accessEndsAt = null)
    {
        using var db = new NocturneDbContext(options);
        var tenant = new TenantEntity
        {
            Id = Guid.NewGuid(),
            Slug = slug,
            DisplayName = slug,
            IsActive = tenantActive,
            LastReadingAt = lastReadingAt,
        };
        db.Tenants.Add(tenant);

        if (!db.Subjects.Any(s => s.Id == subjectId))
            db.Subjects.Add(new SubjectEntity { Id = subjectId, Name = "Member" });

        var member = new TenantMemberEntity
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            SubjectId = subjectId,
            DirectPermissions = directPermissions,
            LimitTo24Hours = limitTo24Hours,
            AccessEndsAt = accessEndsAt,
        };
        db.TenantMembers.Add(member);

        if (rolePermissions is not null)
        {
            var role = new TenantRoleEntity
            {
                Id = Guid.NewGuid(),
                TenantId = tenant.Id,
                Name = "role",
                Slug = $"role-{slug}",
                Permissions = rolePermissions,
            };
            db.TenantRoles.Add(role);
            db.TenantMemberRoles.Add(new TenantMemberRoleEntity
            {
                Id = Guid.NewGuid(),
                TenantMemberId = member.Id,
                TenantRoleId = role.Id,
            });
        }

        db.SaveChanges();
        return tenant.Id;
    }

    /// <summary>
    /// The per-tenant scope's context factory, pinned to that scope's tenant and recording the
    /// scope's clamp when a context is taken.
    /// </summary>
    public sealed class ScopeContextFactory(
        DbContextOptions<NocturneDbContext> options,
        Func<Guid> tenantId,
        ICategoryReadContext? category = null,
        Dictionary<Guid, bool>? clampSeen = null) : SingleReaderDbContextFactory
    {
        public override ValueTask<NocturneDbContext> CreateAsync(CancellationToken ct = default)
        {
            var context = new NocturneDbContext(options) { TenantId = tenantId() };
            if (clampSeen is not null)
            {
                lock (clampSeen)
                    clampSeen[context.TenantId] = category?.IsHistoryClamped == true;
            }
            return ValueTask.FromResult(context);
        }
    }

    /// <summary>A reason a rule of the caller's, or of <paramref name="team"/>, gives, at <paramref name="level"/>.</summary>
    public static TenantOverviewAttention RuleReason(NotificationUrgency level, TenantOverviewRuleTeam? team) =>
        new(TenantOverviewAttentionKind.FlagRule, level)
        {
            Rule = new TenantOverviewRuleReason(
                Guid.NewGuid(), team is null ? FlagRuleSource.Yours : FlagRuleSource.Team, team, "glucose_statistics",
                "timeBelow", "Time below range", "%", FlagFactGlucose.None, "consensus",
                6.5, FlagRuleComparison.Above, 4, 14, DateTime.UtcNow.AddDays(-14), DateTime.UtcNow, null, null),
        };

    /// <summary>
    /// A run that gives each person the reasons scripted for them, matches the fact filters for everyone but
    /// <see cref="FailingFilters"/>, and records what the overview passed it.
    /// </summary>
    public sealed class ScriptedRules : IViewerFlagRules
    {
        public Dictionary<Guid, IReadOnlyList<TenantOverviewAttention>> Reasons { get; } = [];
        public HashSet<Guid> FailingFilters { get; } = [];

        /// <summary>The people the run says it is still checking the rules for.</summary>
        public HashSet<Guid> StillChecking { get; } = [];
        public List<IReadOnlyList<PeopleFilter>> FactsBegunFor { get; } = [];
        public int Pending { get; init; }
        public bool None { get; init; }
        public bool NeedsLiveReads { get; set; } = true;
        public IReadOnlyList<TenantOverviewRuleTeam> Teams { get; init; } = [];
        public int Begun { get; private set; }
        public List<Guid> Subjects { get; } = [];
        public List<OverviewRuleSet> RuleSets { get; } = [];
        public List<IReadOnlyList<Guid>> PeopleBegunFor { get; } = [];
        public List<bool> CredentialLimits { get; } = [];

        /// <summary>Whether each run was begun to judge goals.</summary>
        public List<bool> GoalsBegunFor { get; } = [];

        /// <summary>What the run states of a person's goals, when the overview passed it the person's goals.</summary>
        public Dictionary<Guid, TenantOverviewGoals> Goals { get; } = [];

        /// <summary>The goals the overview passed the run for each person; null where it passed none.</summary>
        public Dictionary<Guid, IReadOnlyList<Goal>?> GoalsJudged { get; } = [];
        public Dictionary<Guid, DateOnly?> TodayJudged { get; } = [];

        /// <summary>The glucose rate the overview passed the run for each person; null where it passed none.</summary>
        public Dictionary<Guid, decimal?> RateJudged { get; } = [];
        public List<(GlucoseReadTenant Person, SensorGlucose? Latest, IReadOnlyList<TrackerInstance>? Trackers, PumpSnapshot? Pump, OnBoardFigures? OnBoard)> Judged { get; } = [];
        public int? FinishedAfter { get; private set; }

        public Task<IViewerFlagRuleRun?> BeginAsync(
            Guid subjectId, OverviewRuleSet rules, IReadOnlyList<PeopleFilter> facts, IReadOnlyList<GlucoseReadTenant> people,
            bool credentialLimitTo24Hours, CancellationToken ct, bool goals = false)
        {
            Begun++;
            FactsBegunFor.Add(facts);
            Subjects.Add(subjectId);
            RuleSets.Add(rules);
            PeopleBegunFor.Add([.. people.Select(p => p.Tenant.Id)]);
            CredentialLimits.Add(credentialLimitTo24Hours);
            GoalsBegunFor.Add(goals);
            return Task.FromResult<IViewerFlagRuleRun?>(None ? null : new Run(this));
        }

        private sealed class Run(ScriptedRules owner) : IViewerFlagRuleRun
        {
            public int PeopleWithRulesPending => owner.Pending;

            public bool NeedsLiveReads => owner.NeedsLiveReads;

            public IReadOnlyList<TenantOverviewRuleTeam> Teams => owner.Teams;

            public Task<ViewerJudgement> JudgeAsync(
                GlucoseReadTenant person, IServiceProvider personScope, SensorGlucose? latest,
                IReadOnlyList<TrackerInstance>? activeTrackers, PumpSnapshot? pump, OnBoardFigures? onBoard, CancellationToken ct,
                IReadOnlyList<Goal>? goals = null, DateOnly? today = null, decimal? glucoseRate = null)
            {
                lock (owner.Judged)
                {
                    owner.TodayJudged[person.Tenant.Id] = today;
                    owner.RateJudged[person.Tenant.Id] = glucoseRate;
                    owner.Judged.Add((person, latest, activeTrackers, pump, onBoard));
                    owner.GoalsJudged[person.Tenant.Id] = goals;
                }
                return Task.FromResult(new ViewerJudgement(
                    owner.Reasons.GetValueOrDefault(person.Tenant.Id) ?? [],
                    !owner.FailingFilters.Contains(person.Tenant.Id))
                {
                    Goals = goals is null ? null : owner.Goals.GetValueOrDefault(person.Tenant.Id),
                    RulesPending = owner.StillChecking.Contains(person.Tenant.Id),
                });
            }

            public void Finish() => owner.FinishedAfter = owner.Judged.Count;
        }
    }
}
