using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Caching;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Models.Goals;

namespace Nocturne.API.Tests.Services.Demo;

/// <summary>
/// The goals of every site, held in memory, with the writes of <see cref="IGoalRepository"/> as the repository makes
/// them: a set goal is active at once, a proposal waits, a next step an owner puts in force moves the goal it follows to
/// reached or retired. Names in a record are the subject ids, since there is no subjects table to read them from. A goal's
/// <see cref="Goal.CreatedAt"/> is when it was written by <paramref name="clock"/>, as the database stamps it, whatever date
/// the write gives its record.
/// </summary>
internal sealed class InMemoryGoals(TimeProvider clock)
{
    private readonly Dictionary<Guid, List<Goal>> _sites = [];
    private readonly TimeProvider _clock = clock;

    /// <summary>Every site that holds a goal, and the goals of each, oldest first.</summary>
    public IReadOnlyDictionary<Guid, List<Goal>> Sites => _sites;

    /// <summary>Refuses every reached event, as when the judging job has recorded one first.</summary>
    public bool RefuseReached { get; set; }

    /// <summary>Each cache family a scope's tenant cache was told to clear, with the scope's tenant, in order.</summary>
    public List<(Guid TenantId, string Family)> ClearedFamilies { get; } = [];

    /// <summary>Every clear of a cache family throws, after it is recorded.</summary>
    public bool FailClears { get; set; }

    /// <summary>The token each clear of a cache family was given, in order.</summary>
    public List<CancellationToken> ClearTokens { get; } = [];

    /// <summary>
    /// A scope factory whose scopes resolve a tenant accessor, this store's repository for that tenant, and a tenant cache
    /// that records each family it clears in <see cref="ClearedFamilies"/>.
    /// </summary>
    public IServiceScopeFactory Scopes() =>
        new ServiceCollection()
            .AddScoped<ITenantAccessor, HttpContextTenantAccessor>()
            .AddScoped<IGoalRepository>(sp => For(sp.GetRequiredService<ITenantAccessor>().TenantId))
            .AddScoped<ITenantCache>(sp =>
            {
                var tenantId = sp.GetRequiredService<ITenantAccessor>().TenantId;
                var cache = new Mock<ITenantCache>();
                cache.Setup(c => c.RemoveFamilyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .Returns<string, CancellationToken>((family, token) =>
                    {
                        ClearedFamilies.Add((tenantId, family));
                        ClearTokens.Add(token);
                        return FailClears ? Task.FromException(new TimeoutException("The cache did not answer.")) : Task.CompletedTask;
                    });
                return cache.Object;
            })
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

    /// <summary>The repository of the site <paramref name="tenantId"/>.</summary>
    public IGoalRepository For(Guid tenantId) => new Site(this, tenantId);

    private List<Goal> Of(Guid tenantId) =>
        _sites.TryGetValue(tenantId, out var goals) ? goals : _sites[tenantId] = [];

    private sealed class Site(InMemoryGoals store, Guid tenantId) : IGoalRepository
    {
        private List<Goal> Goals => store.Of(tenantId);

        public Task<IReadOnlyList<Goal>> GetAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Goal>>([.. Goals]);

        public Task<Goal?> GetAsync(Guid goalId, CancellationToken ct) => Task.FromResult(Goals.FirstOrDefault(g => g.Id == goalId));

        public Task<GoalWrite> CreateAsync(GoalDraft draft, Guid subjectId, bool byOwner, DateTime now, CancellationToken ct)
        {
            if (draft.PreviousGoalId is { } previousId)
            {
                if (Goals.FirstOrDefault(g => g.Id == previousId) is not { State: GoalState.Active } previous)
                    return Task.FromResult(GoalWrite.Refused(GoalChange.PredecessorReplaced));
                if (byOwner)
                    Replace(previous, subjectId, now);
            }
            else if (Goals.Any(g => g.Field == draft.Field && g.State == GoalState.Active))
            {
                return Task.FromResult(GoalWrite.Refused(GoalChange.ActiveForFact));
            }

            var goal = new Goal(
                Guid.CreateVersion7(), draft.Dataset, draft.Field, draft.Days, draft.Comparison, draft.Value, draft.DueOn,
                byOwner ? GoalState.Active : GoalState.Proposed, draft.PreviousGoalId, subjectId, byOwner ? subjectId : null,
                byOwner ? now : null, null, store._clock.GetUtcNow().UtcDateTime,
                [new GoalEvent(byOwner ? GoalEventKind.Set : GoalEventKind.Proposed, subjectId, subjectId.ToString(), now)]);
            Goals.Add(goal);
            return Task.FromResult(new GoalWrite(GoalChange.Changed, goal));
        }

        public Task<GoalWrite> AcceptAsync(Guid goalId, Guid subjectId, DateTime now, CancellationToken ct)
        {
            var index = Goals.FindIndex(g => g.Id == goalId);
            if (index < 0 || Goals[index].State != GoalState.Proposed)
                return Task.FromResult(GoalWrite.Refused(GoalChange.WrongState));

            var goal = Goals[index] with
            {
                State = GoalState.Active,
                AgreedBy = subjectId,
                AgreedAt = now,
                Events = [.. Goals[index].Events, new GoalEvent(GoalEventKind.Agreed, subjectId, subjectId.ToString(), now)],
            };
            Goals[index] = goal;
            return Task.FromResult(new GoalWrite(GoalChange.Changed, goal));
        }

        public Task<GoalWrite> DeclineAsync(Guid goalId, Guid subjectId, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<GoalWrite> RetireAsync(Guid goalId, Guid subjectId, DateTime now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> RecordReachedAsync(Guid goalId, DateTime at, CancellationToken ct)
        {
            var index = Goals.FindIndex(g => g.Id == goalId);
            if (store.RefuseReached || index < 0 || Goals[index] is not { State: GoalState.Active, ReachedAt: null })
                return Task.FromResult(false);

            Goals[index] = Goals[index] with { Events = [.. Goals[index].Events, new GoalEvent(GoalEventKind.Reached, null, null, at)] };
            return Task.FromResult(true);
        }

        public Task<int> RemoveProposalsAsync(IReadOnlyCollection<Guid> goalIds, DateTime now, CancellationToken ct) =>
            Task.FromResult(Goals.RemoveAll(g => goalIds.Contains(g.Id) && g.State == GoalState.Proposed));

        private void Replace(Goal previous, Guid subjectId, DateTime now)
        {
            var index = Goals.IndexOf(previous);
            Goals[index] = previous with
            {
                State = previous.ReachedAt is null ? GoalState.Retired : GoalState.Reached,
                EndedAt = now,
                Events = [.. previous.Events, new GoalEvent(GoalEventKind.Replaced, subjectId, subjectId.ToString(), now)],
            };
        }
    }
}
