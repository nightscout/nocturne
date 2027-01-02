using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.Infrastructure.Data.Repositories;

/// <summary>
/// Repository for alert orchestration queries and mutations.
/// Methods are virtual to allow mocking with CallBase in tests.
/// </summary>
public class AlertRepository : IAlertRepository
{
    private readonly INocturneDbContextFactory _contexts;
    private readonly ILogger<AlertRepository> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AlertRepository"/> class.
    /// </summary>
    /// <param name="contexts">The database context factory.</param>
    /// <param name="logger">Reports enabled rules that cannot be read.</param>
    public AlertRepository(
        INocturneDbContextFactory contexts,
        ILogger<AlertRepository>? logger = null)
    {
        _contexts = contexts;
        _logger = logger ?? NullLogger<AlertRepository>.Instance;
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<AlertRuleSnapshot>> GetEnabledRulesAsync(CancellationToken ct) =>
        (await ReadEnabledRulesAsync(ct)).Rules;

    /// <inheritdoc/>
    public virtual async Task<EnabledAlertRules> ReadEnabledRulesAsync(CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await ReadEnabledRulesAsync(context, ct);
    }

    /// <inheritdoc/>
    public virtual async Task<EnabledAlertRules> ReadEnabledRulesAsync(Guid tenantId, CancellationToken ct)
    {
        await using var context = await _contexts.CreateForTenantAsync(tenantId, ct);

        return await ReadEnabledRulesAsync(context, ct);
    }

    /// <summary>
    /// The context's tenant's enabled rules, less any whose condition type, severity or scope class no enum
    /// member has (<see cref="AlertRuleMapper.IsReadable(AlertRuleEntity)"/>).
    /// </summary>
    /// <remarks>
    /// Each rule left out is logged as an error every time it is read, and returned as an
    /// <see cref="UnreadableAlertRule"/>, with its stored values as text, for the sweep to tell its
    /// recipients.
    /// </remarks>
    private async Task<EnabledAlertRules> ReadEnabledRulesAsync(NocturneDbContext context, CancellationToken ct)
    {
        var enabled = await context.AlertRules
            .AsNoTracking()
            .Where(r => r.IsEnabled)
            .OrderBy(r => r.SortOrder)
            .ToListAsync(ct);
        var held = enabled.Where(r => !AlertRuleMapper.IsReadable(r)).ToDictionary(r => r.Id);
        if (held.Count == 0)
            return new EnabledAlertRules(enabled.Select(AlertRuleMapper.ToSnapshot).ToList(), []);

        var tenantId = context.TenantId;
        var stored = await context.Database
            .SqlQuery<StoredRule>(
                $"""SELECT id AS "Id", name AS "Name", condition_type AS "ConditionType", condition_params::text AS "ConditionParams", severity AS "Severity", scope_class AS "ScopeClass", allow_through_dnd AS "AllowThroughDnd" FROM alert_rules WHERE tenant_id = {tenantId} AND is_enabled""")
            .ToListAsync(ct);
        var unreadable = stored
            .Where(r => held.ContainsKey(r.Id))
            .Select(r => new UnreadableAlertRule(
                r.Id,
                r.Name,
                r.ConditionType,
                r.ConditionParams,
                r.Severity,
                AlertRuleMapper.Readable(held[r.Id].Severity),
                r.ScopeClass,
                AlertRuleMapper.Readable(held[r.Id].ScopeClass),
                r.AllowThroughDnd))
            .ToList();

        foreach (var rule in unreadable)
        {
            _logger.LogError(
                "Alert rule {AlertRuleId} for tenant {TenantId} is not evaluated: condition type '{ConditionType}', severity '{Severity}' or scope class '{ScopeClass}' is not one the engine knows",
                rule.Id, tenantId, rule.StoredConditionType, rule.StoredSeverity, rule.StoredScopeClass);
        }

        return new EnabledAlertRules(
            enabled.Where(r => !held.ContainsKey(r.Id)).Select(AlertRuleMapper.ToSnapshot).ToList(), unreadable);
    }

    private sealed class StoredRule
    {
        public Guid Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public string ConditionType { get; init; } = string.Empty;
        public string ConditionParams { get; init; } = string.Empty;
        public string Severity { get; init; } = string.Empty;
        public string ScopeClass { get; init; } = string.Empty;
        public bool AllowThroughDnd { get; init; }
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<AlertRuleRecord>> GetRulesAsync(CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        var rules = await RulesWithChannels(context)
            .OrderBy(r => r.SortOrder)
            .ToListAsync(ct);
        return rules.Select(ToRecord).ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<AlertRuleSnapshot>> GetRuleSnapshotsAsync(
        Guid tenantId, CancellationToken ct)
    {
        await using var context = await _contexts.CreateForTenantAsync(tenantId, ct);

        var rules = await context.AlertRules
            .AsNoTracking()
            .OrderBy(r => r.SortOrder)
            .ToListAsync(ct);
        return rules.Select(AlertRuleMapper.ToSnapshot).ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlySet<Guid>> GetDeletedRuleIdsAsync(
        IReadOnlyCollection<Guid> ruleIds, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);
        var named = ruleIds.ToList();

        var stored = await context.AlertRules.AsNoTracking()
            .Where(r => named.Contains(r.Id))
            .Select(r => r.Id)
            .ToListAsync(ct);
        return named.Except(stored).ToHashSet();
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<Guid>> GetOpenExcursionIdsAsync(
        string managedBy, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertExcursions
            .AsNoTracking()
            .OfCondition(includeTest: true)
            .Where(e => e.EndedAt == null)
            .Join(
                context.AlertRules.Where(r => r.ManagedBy == managedBy),
                e => e.AlertRuleId,
                r => r.Id,
                (e, r) => e.Id)
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<AlertRuleRecord?> GetRuleAsync(Guid ruleId, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        var rule = await RulesWithChannels(context).FirstOrDefaultAsync(r => r.Id == ruleId, ct);
        return rule is null ? null : ToRecord(rule);
    }

    /// <inheritdoc/>
    public virtual async Task<int> CountRulesAsync(CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertRules.CountAsync(ct);
    }

    private static IQueryable<AlertRuleEntity> RulesWithChannels(NocturneDbContext context) =>
        context.AlertRules
            .AsNoTracking()
            .Include(r => r.Channels);

    private static AlertRuleRecord ToRecord(AlertRuleEntity r) => AlertRuleMapper.ToRecord(r);

    private const int OpenedInstanceLockClass = 0x4E4F_494E;

    /// <inheritdoc/>
    /// <remarks>See <see cref="AdvisoryLockExtensions"/>.</remarks>
    public virtual async Task<OpenedInstance?> EnsureInstanceAsync(
        Guid excursionId, DateTime triggeredAt, bool whileOpen, IReadOnlyList<AlertMetPoint> metBy, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);
        return await context.ExecuteInTransactionAsync<OpenedInstance?>(async token =>
        {
            await context.LockForTransactionAsync(OpenedInstanceLockClass, excursionId, token);

            if (whileOpen && !await context.AlertExcursions.AnyAsync(e => e.Id == excursionId && e.EndedAt == null, token))
                return null;

            var raised = await context.AlertInstances
                .AsNoTracking()
                .Where(i => i.AlertExcursionId == excursionId && !i.IsTest)
                .OrderBy(i => i.TriggeredAt)
                .Select(i => new OpenedInstance(
                    i.Id, i.SuppressionReason != null, i.AlertExcursion!.SilencedAt != null))
                .FirstOrDefaultAsync(token);
            if (raised is not null)
                return raised;
            var silenced = await context.AlertExcursions
                .AnyAsync(e => e.Id == excursionId && e.SilencedAt != null, token);

            var entity = new AlertInstanceEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = context.TenantId,
                AlertExcursionId = excursionId,
                Status = "triggered",
                TriggeredAt = triggeredAt,
                MetBy = AlertMetPoints.ToJson(metBy)?.GetRawText(),
            };
            context.AlertInstances.Add(entity);
            await context.SaveChangesAsync(token);
            return new OpenedInstance(entity.Id, Suppressed: false, silenced);
        },
        verifySucceeded: async (raised, token) =>
            raised is null || await context.AlertInstances.AnyAsync(i => i.Id == raised.Id, token),
        ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<OwedTransition>> GetOwedTransitionsAsync(
        DateTime takenUpBefore, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        var rows = await context.AlertExcursions
            .AsNoTracking()
            .OfCondition()
            .Concat(context.AlertExcursions.AsNoTracking().ResolvedNotices())
            .Where(e => e.OpenedOwedAt < takenUpBefore || e.ClosedOwedAt < takenUpBefore)
            .Select(e => new { e.Id, e.AlertRuleId, e.OpenedOwedAt, e.ClosedOwedAt, e.EndedAt })
            .ToListAsync(ct);

        var owed = new List<OwedTransition>();
        foreach (var row in rows)
        {
            if (row.OpenedOwedAt is { } opened && opened < takenUpBefore)
                owed.Add(new OwedTransition(
                    row.Id, row.AlertRuleId, ExcursionTransitionType.ExcursionOpened, opened, row.EndedAt));
            if (row.ClosedOwedAt is { } closed && closed < takenUpBefore)
                owed.Add(new OwedTransition(
                    row.Id, row.AlertRuleId, ExcursionTransitionType.ExcursionClosed, closed, row.EndedAt));
        }
        return owed.OrderBy(t => t.TakenUpAt).ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<bool> TakeUpOwedTransitionAsync(
        Guid excursionId, ExcursionTransitionType kind, DateTime seen, DateTime now, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        var excursion = context.AlertExcursions.Where(e => e.Id == excursionId);
        var taken = kind == ExcursionTransitionType.ExcursionOpened
            ? await excursion.Where(e => e.OpenedOwedAt == seen)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.OpenedOwedAt, now), ct)
            : await excursion.Where(e => e.ClosedOwedAt == seen)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.ClosedOwedAt, now), ct);
        return taken == 1;
    }

    /// <inheritdoc/>
    public virtual async Task SettleTransitionAsync(
        Guid excursionId, ExcursionTransitionType kind, DateTime owedAt, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);
        var held = NocturneDbContext.AtStoredPrecision(owedAt);

        var excursion = context.AlertExcursions.Where(e => e.Id == excursionId);
        if (kind == ExcursionTransitionType.ExcursionOpened)
            await excursion.Where(e => e.OpenedOwedAt == held)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.OpenedOwedAt, (DateTime?)null), ct);
        else
            await excursion.Where(e => e.ClosedOwedAt == held)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.ClosedOwedAt, (DateTime?)null), ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> OweCloseIfEndedAsync(Guid excursionId, DateTime now, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        var excursion = await context.AlertExcursions.OfCondition(includeTest: true)
            .Where(e => e.EndedAt != null)
            .Concat(context.AlertExcursions.ResolvedNotices())
            .FirstOrDefaultAsync(e => e.Id == excursionId, ct);
        if (excursion is null)
            return false;
        excursion.ClosedOwedAt = now;
        await context.SaveChangesAsync(ct);
        return true;
    }

    /// <inheritdoc/>
    public virtual async Task<QuietEnd> EndLapsedSnoozeAsync(
        Guid instanceId, DateTime lapsedUntil, DateTime? silencedAt, DateTime? renotifyAt, int level,
        DateTime? renotifyFrom, string? mutedBy, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);
        var at = renotifyAt is { } value ? NocturneDbContext.AtStoredPrecision(value) : (DateTime?)null;
        var from = renotifyFrom is { } clock ? NocturneDbContext.AtStoredPrecision(clock) : (DateTime?)null;

        var (end, _) = await context.ExecuteInTransactionAsync<(QuietEnd End, AlertExcursionEventEntity? Event)>(async token =>
        {
            var excursion = context.AlertExcursions.OfCondition(includeTest: true)
                .Where(e => e.Instances.Any(i => i.Id == instanceId));
            // Rewriting the silence it read holds the excursion's row, so no silence, acknowledgement,
            // hysteresis or close lands between this check and the clear below.
            if (at is not null
                && await excursion.Where(e => e.SilencedAt == silencedAt && e.EndedAt == null
                                              && e.AcknowledgedAt == null && e.HysteresisStartedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.SilencedAt, e => e.SilencedAt), token) == 0)
                return (QuietEnd.Lost, null);

            var instance = context.AlertInstances.OfCondition(includeTest: true)
                .Where(i => i.Id == instanceId && i.SnoozedUntil == lapsedUntil && (at == null || i.ResolvedAt == null));
            var ended = at is null
                ? await instance.ExecuteUpdateAsync(s => s.SetProperty(i => i.SnoozedUntil, (DateTime?)null), token)
                : await instance.ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.SnoozedUntil, (DateTime?)null)
                    .SetProperty(i => i.RenotifiedAt, at)
                    .SetProperty(i => i.RenotifyLevel, level)
                    .SetProperty(i => i.RenotifyCause, AlertRenotifyCauses.SnoozeLapse)
                    .SetProperty(i => i.SuppressionReason, (string?)null), token);
            if (ended == 0)
                return (QuietEnd.Lost, null);
            if (at is null)
            {
                await HoldAsync(
                    context.AlertInstances.OfCondition(includeTest: true).Where(i => i.Id == instanceId),
                    mutedBy, level, AlertRenotifyCauses.SnoozeLapse, token);
                return (QuietEnd.Ended, null);
            }

            var ending = await AppendSnoozeEventAsync(
                context, instanceId, AlertExcursionEventKind.SnoozeEnded, AlertExcursionEventLog.SystemOf(context), at.Value, snoozedUntil: null,
                token);

            if (await excursion.Where(e => e.SilencedAt != null)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.SilencedAt, (DateTime?)null), token) > 0)
            {
                AlertExcursionEventLog.AddSupersessionEnded(context, ending.AlertExcursionId, at.Value);
                await context.SaveChangesAsync(token);
            }
            if (from is not null)
                await excursion.ExecuteUpdateAsync(s => s.SetProperty(e => e.RenotifyFrom, from), token);
            var held = await excursion.Where(e => e.OpenedOwedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.OpenedOwedAt, at), token);
            return (held == 1 ? QuietEnd.EndedHoldingOpening : QuietEnd.Ended, ending);
        },
        // A plain end writes no event, so it is judged by the row. A snooze that lands after the commit
        // can only make it report Lost, which every caller of a plain end ignores.
        verifySucceeded: async (result, token) =>
            result.End == QuietEnd.Lost
            || (result.Event is not null
                ? await context.AnyLandedAsync([result.Event], token)
                : await context.AlertInstances.OfCondition(includeTest: true).AnyAsync(
                    i => i.Id == instanceId && i.SnoozedUntil == null, token)),
        ct: ct);
        return end;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> ExtendLapsedSnoozeAsync(
        Guid instanceId, DateTime lapsedUntil, DateTime snoozedUntil, int snoozeCount, DateTime extendedAt,
        CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);
        var until = NocturneDbContext.AtStoredPrecision(snoozedUntil);

        var extension = await context.ExecuteInTransactionAsync<AlertExcursionEventEntity?>(
            async token =>
                await context.AlertInstances.OfCondition(includeTest: true)
                    .Where(i => i.Id == instanceId && i.SnoozedUntil == lapsedUntil)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(i => i.SnoozedUntil, until)
                        .SetProperty(i => i.SnoozeCount, snoozeCount), token) == 1
                    ? await AppendSnoozeEventAsync(
                        context, instanceId, AlertExcursionEventKind.SnoozeExtended, AlertExcursionEventLog.SystemOf(context), extendedAt, until,
                        token)
                    : null,
            verifySucceeded: async (extension, token) =>
                extension is null || await context.AnyLandedAsync([extension], token),
            ct: ct);
        return extension is not null;
    }

    /// <inheritdoc/>
    public virtual async Task<bool> RecordSnoozesAsync(
        IReadOnlyList<SnoozeClaim> claims, AlertActor actor, DateTime snoozedAt, CancellationToken ct)
    {
        if (claims.Count == 0)
            return false;
        await using var context = await _contexts.CreateAsync(ct);
        var ids = claims.Select(c => c.InstanceId).Distinct().ToList();

        var events = await context.ExecuteInTransactionAsync<IReadOnlyList<AlertExcursionEventEntity>?>(
            async token =>
            {
                // Rewriting the close it read holds each excursion's row, so no close lands between this
                // check and the snoozes below.
                var open = await context.AlertExcursions.OfCondition(includeTest: true)
                    .Where(e => e.EndedAt == null && e.Instances.Any(i => ids.Contains(i.Id)))
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.EndedAt, e => e.EndedAt), token);
                var excursions = await context.AlertInstances.OfCondition(includeTest: true)
                    .Where(i => ids.Contains(i.Id))
                    .Select(i => i.AlertExcursionId)
                    .Distinct()
                    .CountAsync(token);
                if (open != excursions)
                    return null;

                // Every claim is held before any is written, so a lost one leaves the others as they were.
                foreach (var claim in claims)
                    if (await context.AlertInstances.OfCondition(includeTest: true)
                            .Where(i => i.Id == claim.InstanceId && i.ResolvedAt == null
                                        && i.SnoozedUntil == claim.ReadUntil && i.SnoozeCount == claim.ReadCount)
                            .ExecuteUpdateAsync(s => s.SetProperty(i => i.SnoozeCount, i => i.SnoozeCount), token) != 1)
                        return null;

                var written = new List<AlertExcursionEventEntity>(claims.Count);
                foreach (var claim in claims)
                {
                    var until = NocturneDbContext.AtStoredPrecision(claim.SnoozedUntil);
                    await context.AlertInstances.OfCondition(includeTest: true)
                        .Where(i => i.Id == claim.InstanceId)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(i => i.SnoozedUntil, until)
                            .SetProperty(i => i.SnoozeCount, claim.SnoozeCount), token);
                    written.Add(await AppendSnoozeEventAsync(
                        context, claim.InstanceId, AlertExcursionEventKind.Snoozed, actor, snoozedAt, until, token));
                }
                return written;
            },
            verifySucceeded: async (written, token) =>
                written is null || await context.AnyLandedAsync(written, token),
            ct: ct);
        return events is not null;
    }

    /// <summary>
    /// Saves an event of the snooze on <paramref name="instanceId"/>, made by <paramref name="actor"/>, in
    /// the transaction open on <paramref name="context"/>, which has just changed it. A replay of the
    /// transaction adds it again only when the first attempt's commit did not land: its
    /// <c>verifySucceeded</c> stops a replay of one that did.
    /// </summary>
    private static async Task<AlertExcursionEventEntity> AppendSnoozeEventAsync(
        NocturneDbContext context, Guid instanceId, AlertExcursionEventKind kind, AlertActor actor, DateTime occurredAt,
        DateTime? snoozedUntil, CancellationToken ct)
    {
        var instance = await context.AlertInstances.AsNoTracking().OfCondition(includeTest: true)
            .Where(i => i.Id == instanceId)
            .Select(i => new { i.TenantId, i.AlertExcursionId })
            .FirstAsync(ct);
        var added = AlertExcursionEventLog.Add(
            context, instance.TenantId, instance.AlertExcursionId, kind, actor, occurredAt, instanceId, snoozedUntil);
        await context.SaveChangesAsync(ct);
        return added;
    }

    /// <inheritdoc/>
    public virtual async Task<AlertSupersession> GetSupersessionAsync(CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        var rules = await context.AlertRules
            .AsNoTracking()
            .Select(r => new { r.Id, r.Supersedes, r.Severity })
            .ToListAsync(ct);
        var relation = rules
            .Where(r => r.Supersedes is { Count: > 0 })
            .ToDictionary(r => r.Id, r => (IReadOnlyList<Guid>)r.Supersedes!);
        if (relation.Count == 0)
            return AlertSupersession.None;
        var open = await context.AlertExcursions
            .AsNoTracking()
            .OfCondition()
            .Where(e => e.EndedAt == null)
            .Select(e => new
            {
                e.AlertRuleId,
                Muted = e.Instances.Any(i => i.ResolvedAt == null && !i.IsTest && i.SuppressionReason != null),
            })
            .ToListAsync(ct);

        return new AlertSupersession(
            relation,
            rules.ToDictionary(r => r.Id, r => AlertRuleMapper.Readable(r.Severity)),
            open.Select(e => e.AlertRuleId).ToHashSet(),
            open.Where(e => e.Muted).Select(e => e.AlertRuleId).ToHashSet());
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<SupersessionCandidate>> GetSupersessionCandidatesAsync(
        IReadOnlySet<Guid> ruleIds, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);
        var rules = ruleIds.ToList();

        return await context.AlertExcursions
            .AsNoTracking()
            .OfCondition()
            .Where(e => e.EndedAt == null && (e.SilencedAt != null || rules.Contains(e.AlertRuleId)))
            .Select(e => new
            {
                Excursion = e,
                Instance = e.Instances
                    .Where(i => i.ResolvedAt == null && !i.IsTest)
                    .OrderBy(i => i.TriggeredAt)
                    .Select(i => new { i.Id, i.SnoozedUntil, i.SnoozeCount, i.RenotifyCount })
                    .FirstOrDefault(),
                Renotify = context.AlertRules.Where(r => r.Id == e.AlertRuleId).Select(r => r.Renotify).FirstOrDefault(),
            })
            .Select(c => new SupersessionCandidate(
                c.Excursion.Id, c.Excursion.AlertRuleId, c.Excursion.HysteresisStartedAt,
                c.Excursion.AcknowledgedAt, c.Excursion.SilencedAt,
                c.Instance == null ? null : c.Instance.Id,
                c.Instance == null ? null : c.Instance.SnoozedUntil,
                c.Instance == null ? 0 : c.Instance.SnoozeCount,
                c.Instance == null ? 0 : c.Instance.RenotifyCount,
                c.Renotify))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<RepeatCandidate>> GetRepeatCandidatesAsync(CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertExcursions
            .AsNoTracking()
            .OfCondition()
            .Where(e => e.EndedAt == null && e.AcknowledgedAt == null && e.SilencedAt == null
                        && e.Instances.Any(i => i.ResolvedAt == null && !i.IsTest))
            .Join(
                context.AlertRules.Where(r => r.IsEnabled && r.Renotify != null),
                e => e.AlertRuleId, r => r.Id,
                (e, r) => new
                {
                    Excursion = e,
                    r.Renotify,
                    Instance = e.Instances
                        .Where(i => i.ResolvedAt == null && !i.IsTest)
                        .OrderBy(i => i.TriggeredAt)
                        .Select(i => new { i.Id, i.RenotifiedAt, i.RenotifyCount, i.SnoozedUntil, i.SnoozeCount })
                        .First(),
                })
            .Select(c => new RepeatCandidate(
                c.Excursion.Id, c.Excursion.AlertRuleId, c.Instance.Id, c.Renotify!,
                c.Instance.RenotifiedAt, c.Excursion.RenotifyFrom, c.Instance.RenotifyCount,
                c.Excursion.HysteresisStartedAt, c.Instance.SnoozedUntil, c.Instance.SnoozeCount))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<QuietEnd> RecordRepeatAsync(
        RepeatCandidate read, int count, int level, DateTime renotifyAt, DateTime renotifyFrom, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);
        var at = NocturneDbContext.AtStoredPrecision(renotifyAt);
        var from = NocturneDbContext.AtStoredPrecision(renotifyFrom);

        return await context.ExecuteInTransactionJudgedByCommitAsync(async token =>
        {
            var excursion = context.AlertExcursions.OfCondition()
                .Where(e => e.Id == read.ExcursionId && e.EndedAt == null && e.AcknowledgedAt == null
                            && e.SilencedAt == null && e.HysteresisStartedAt == null && e.RenotifyFrom == read.RenotifyFrom);
            // Moving the clock first holds the excursion's row, so no acknowledgement, silence or
            // hysteresis lands between this check and the record below.
            if (await excursion.ExecuteUpdateAsync(s => s.SetProperty(e => e.RenotifyFrom, from), token) == 0)
                return QuietEnd.Lost;

            var recorded = await context.AlertInstances.OfCondition()
                .Where(i => i.Id == read.InstanceId && i.ResolvedAt == null
                            && i.RenotifyCount == read.RenotifyCount && i.RenotifiedAt == read.RenotifiedAt
                            && i.SnoozedUntil == read.SnoozedUntil)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.RenotifyCount, count)
                    .SetProperty(i => i.RenotifyLevel, level)
                    .SetProperty(i => i.RenotifyCause, AlertRenotifyCauses.Interval)
                    .SetProperty(i => i.RenotifiedAt, at)
                    .SetProperty(i => i.SuppressionReason, (string?)null), token);
            // The clock above has moved by now, and a replay re-checks it and returns Lost again, so a
            // Lost here needs no check of the commit. The moved clock stays, so whenever the instance changed
            // after the read (for example it resolved, its snooze moved either way, or the sweep ended a lapsed
            // snooze), the next repeat waits one more interval.
            if (recorded == 0)
                return QuietEnd.Lost;

            var held = await context.AlertExcursions.OfCondition()
                .Where(e => e.Id == read.ExcursionId && e.OpenedOwedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.OpenedOwedAt, at), token);
            return held == 1 ? QuietEnd.EndedHoldingOpening : QuietEnd.Ended;
        },
        standsWithoutCheck: end => end == QuietEnd.Lost,
        ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> StartRepeatClockAsync(RepeatCandidate read, DateTime renotifyFrom, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);
        var from = NocturneDbContext.AtStoredPrecision(renotifyFrom);

        return await context.ExecuteInTransactionJudgedByCommitAsync(
            async token => await context.AlertExcursions.OfCondition()
                .Where(e => e.Id == read.ExcursionId && e.EndedAt == null && e.AcknowledgedAt == null
                            && e.SilencedAt == null && e.HysteresisStartedAt == null && e.RenotifyFrom == null
                            && e.Instances.Any(i => i.Id == read.InstanceId && i.ResolvedAt == null && i.SnoozedUntil == null))
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.RenotifyFrom, from), token) == 1,
            standsWithoutCheck: started => !started,
            ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<MutedAlert>> GetMutedAlertsAsync(CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await MutedInstances(context)
            .AsNoTracking()
            .Where(i => context.AlertExcursions.OfCondition().Where(AwaitsItsSend).Any(e => e.Id == i.AlertExcursionId))
            .OrderBy(i => i.TriggeredAt)
            .Select(i => new MutedAlert(i.AlertExcursionId, i.AlertExcursion!.AlertRuleId, i.Id))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> OweMutedOpeningAsync(MutedAlert alert, DateTime at, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);
        var owedAt = NocturneDbContext.AtStoredPrecision(at);

        return await context.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                // Rewriting the close it read holds the excursion's row, so no answer, silence, hysteresis
                // or close lands between this check and the writes below.
                var excursion = context.AlertExcursions.OfCondition().Where(e => e.Id == alert.ExcursionId);
                if (await excursion.Where(AwaitsItsSend)
                        .ExecuteUpdateAsync(s => s.SetProperty(e => e.EndedAt, e => e.EndedAt), token) == 0
                    || await MutedInstances(context).Where(i => i.Id == alert.InstanceId)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(i => i.SuppressionReason, (string?)null)
                            .SetProperty(i => i.RenotifiedAt, i =>
                                context.AlertDeliveries.Any(d => d.AlertInstanceId == i.Id) ? owedAt : i.RenotifiedAt), token) == 0)
                    return false;

                await excursion.ExecuteUpdateAsync(s => s
                    .SetProperty(e => e.OpenedOwedAt, owedAt)
                    .SetProperty(e => e.RenotifyFrom, e => e.RenotifyFrom == null ? null : owedAt), token);
                return true;
            },
            standsWithoutCheck: owed => !owed,
            ct: ct);
    }

    private static readonly Expression<Func<AlertExcursionEntity, bool>> AwaitsItsSend =
        e => e.EndedAt == null && e.AcknowledgedAt == null && e.SilencedAt == null
             && e.HysteresisStartedAt == null && e.OpenedOwedAt == null;

    private static IQueryable<AlertInstanceEntity> MutedInstances(NocturneDbContext context) =>
        context.AlertInstances.OfCondition()
            .Where(i => i.ResolvedAt == null && i.SuppressionReason != null && i.SnoozedUntil == null);

    /// <inheritdoc/>
    public virtual async Task<bool> SilenceExcursionAsync(
        Guid excursionId, ExcursionSilence silence, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);
        var at = NocturneDbContext.AtStoredPrecision(silence.At);

        return await context.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                if (await context.AlertExcursions.OfCondition()
                        .Where(e => e.Id == excursionId && e.EndedAt == null && e.SilencedAt == null)
                        .ExecuteUpdateAsync(s => s.SetProperty(e => e.SilencedAt, at), token) == 0)
                    return false;
                await AlertExcursionEventLog.AddSupersededAsync(context, excursionId, at, silence.SupersededBy, token);
                await context.SaveChangesAsync(token);
                return true;
            },
            standsWithoutCheck: silenced => !silenced,
            ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task RecordUnheardSupersederAsync(
        Guid excursionId, Guid higherRuleId, DateTime at, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);
        if (await AlertExcursionEventLog.SaysSupersederUnheardAsync(context, excursionId, higherRuleId, ct))
            return;

        await context.ExecuteInTransactionJudgedByCommitAsync(
            async token =>
            {
                // Rewriting the close it read holds the excursion's row, so two checks write one event and
                // no silence lands between the read of the last event and the write.
                if (await context.AlertExcursions.OfCondition()
                        .Where(e => e.Id == excursionId && e.EndedAt == null && e.SilencedAt == null)
                        .ExecuteUpdateAsync(s => s.SetProperty(e => e.EndedAt, e => e.EndedAt), token) == 0
                    || !await AlertExcursionEventLog.AddSupersederUnheardAsync(
                        context, excursionId, NocturneDbContext.AtStoredPrecision(at), higherRuleId, token))
                    return false;
                await context.SaveChangesAsync(token);
                return true;
            },
            standsWithoutCheck: recorded => !recorded,
            ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task<QuietEnd> EndSilenceAsync(
        Guid excursionId, DateTime silencedSince, DateTime endedAt, DateTime? hysteresisStartedAt, DateTime? renotifyAt,
        int level, DateTime? renotifyFrom, string? mutedBy, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);
        var at = renotifyAt is { } value ? NocturneDbContext.AtStoredPrecision(value) : (DateTime?)null;
        var from = renotifyFrom is { } clock ? NocturneDbContext.AtStoredPrecision(clock) : (DateTime?)null;

        return await context.ExecuteInTransactionJudgedByCommitAsync(async token =>
        {
            var silent = context.AlertExcursions.OfCondition()
                .Where(e => e.Id == excursionId && e.EndedAt == null && e.SilencedAt == silencedSince
                            && (at == null || (e.HysteresisStartedAt == hysteresisStartedAt && e.AcknowledgedAt == null)));
            // Rewriting the silence it read holds the excursion's row, as a snooze does before it is
            // recorded, so no snooze lands between the check of the instance and the clear below.
            if (at is not null
                && (await silent.ExecuteUpdateAsync(s => s.SetProperty(e => e.SilencedAt, e => e.SilencedAt), token) == 0
                    || await context.AlertInstances.OfCondition().AnyAsync(
                        i => i.AlertExcursionId == excursionId && i.ResolvedAt == null && i.SnoozedUntil > at, token)))
                return QuietEnd.Lost;
            if (await silent.ExecuteUpdateAsync(s => s.SetProperty(e => e.SilencedAt, (DateTime?)null), token) == 0)
                return QuietEnd.Lost;
            AlertExcursionEventLog.AddSupersessionEnded(context, excursionId, NocturneDbContext.AtStoredPrecision(endedAt));
            await context.SaveChangesAsync(token);
            if (at is null)
            {
                await HoldAsync(
                    context.AlertInstances.OfCondition().Where(i => i.AlertExcursionId == excursionId && i.ResolvedAt == null),
                    mutedBy, level, AlertRenotifyCauses.Release, token);
                return QuietEnd.Ended;
            }

            await context.AlertInstances.OfCondition()
                .Where(i => i.AlertExcursionId == excursionId && i.ResolvedAt == null)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.RenotifiedAt, at)
                    .SetProperty(i => i.RenotifyLevel, level)
                    .SetProperty(i => i.RenotifyCause, AlertRenotifyCauses.Release)
                    .SetProperty(i => i.SuppressionReason, (string?)null), token);
            if (from is not null)
                await context.AlertExcursions.OfCondition()
                    .Where(e => e.Id == excursionId)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.RenotifyFrom, from), token);
            var held = await context.AlertExcursions.OfCondition()
                .Where(e => e.Id == excursionId && e.OpenedOwedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.OpenedOwedAt, at), token);
            return held == 1 ? QuietEnd.EndedHoldingOpening : QuietEnd.Ended;
        },
        standsWithoutCheck: end => end == QuietEnd.Lost,
        ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<AlertInstanceSnapshot>> GetInstancesForExcursionAsync(
        Guid excursionId, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertInstances
            .AsNoTracking()
            .Where(i => i.AlertExcursionId == excursionId)
            .Select(i => new AlertInstanceSnapshot(
                i.Id, i.TenantId, i.AlertExcursionId,
                i.Status, i.TriggeredAt,
                i.SnoozedUntil, i.SnoozeCount))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<ExcursionRuleSnapshot?> GetExcursionRuleAsync(
        Guid excursionId, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertExcursions
            .AsNoTracking()
            .Where(e => e.Id == excursionId)
            .Join(context.AlertRules, e => e.AlertRuleId, r => r.Id,
                (e, r) => new ExcursionRuleSnapshot(
                    r.Id, r.Name, e.UnevaluableConditionVersion != null && e.HeldSince == null, e.HeldSince != null))
            .FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task ResolveInstancesForExcursionAsync(
        Guid excursionId, DateTime resolvedAt, string? resolutionReason, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        await context.ExecuteInTransactionAsync(async token =>
        {
            await context.LockForTransactionAsync(OpenedInstanceLockClass, excursionId, token);
            await context.AlertInstances
                .Where(i => i.AlertExcursionId == excursionId
                            && i.Status != "resolved")
                .ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.Status, "resolved")
                    .SetProperty(i => i.ResolvedAt, resolvedAt)
                    .SetProperty(i => i.ResolutionReason, resolutionReason), token);
        }, ct);
    }

    /// <inheritdoc/>
    public virtual async Task ExpirePendingDeliveriesAsync(
        IReadOnlyList<Guid> instanceIds, CancellationToken ct)
    {
        if (instanceIds.Count == 0) return;

        await using var context = await _contexts.CreateAsync(ct);

        await context.AlertDeliveries
            .Where(d => instanceIds.Contains(d.AlertInstanceId)
                        && d.Status == "pending")
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, "expired"), ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<Guid>> GetUnreportedDeliveriesAsync(
        IReadOnlyCollection<ChannelType> channelTypes, DateTime handedOverBefore, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertDeliveries
            .AsNoTracking()
            .Where(d => d.Status == "pending"
                        && (d.DispatchedAt ?? d.CreatedAt) < handedOverBefore
                        && channelTypes.Contains(d.ChannelType)
                        && (d.FallbackForDeliveryId != null || d.AlertInstance!.AlertExcursion!.OpenedOwedAt == null))
            .OrderBy(d => d.CreatedAt)
            .Select(d => d.Id)
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<DueChatRetry>> GetDueChatRetriesAsync(DateTime now, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertDeliveries
            .AsNoTracking()
            .Where(d => d.RetryAt != null && d.RetryAt <= now && d.Status == "failed"
                        && d.AlertInstance!.AlertExcursion!.HysteresisStartedAt == null)
            .OrderBy(d => d.RetryAt)
            .Select(d => new DueChatRetry(
                d.Id,
                d.AlertInstance!.AlertExcursion!.AlertRule!.Severity,
                d.AlertInstance!.AlertExcursion!.AlertRule!.AllowThroughDnd,
                d.AlertInstance!.AlertExcursion!.AlertRule!.ScopeClass))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<SendOwingFallback>> GetSendsOwingFallbackAsync(
        IReadOnlyCollection<ChannelType> channelTypes, DateTime pendingBefore, DateTime since, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertDeliveries
            .AsNoTracking()
            .Where(d => channelTypes.Contains(d.ChannelType) && !d.IsTest && d.FallbackForDeliveryId == null && d.CreatedAt >= since
                        && ((d.Status == "pending" && d.CreatedAt <= pendingBefore)
                            || (d.Status == "failed" && d.FallbackReason != null))
                        && d.AlertInstance!.ResolvedAt == null
                        && (d.AlertInstance!.AlertExcursion!.AcknowledgedAt == null
                            || d.AlertInstance!.AlertExcursion!.AcknowledgedBy == AlertExcursion.AutoAcknowledgedBy)
                        && !context.AlertDeliveries.Any(f => f.AlertInstanceId == d.AlertInstanceId
                                                             && f.FallbackForDeliveryId != null
                                                             && f.CreatedAt >= d.CreatedAt))
            .OrderBy(d => d.CreatedAt)
            .Select(d => new SendOwingFallback(
                d.Id,
                d.CreatedAt,
                d.Status == "pending",
                d.FallbackReason,
                d.AlertInstance!.AlertExcursion!.AlertRule!.Severity,
                new RuleScope(
                    d.AlertInstance!.AlertExcursion!.AlertRule!.ScopeClass,
                    d.AlertInstance!.AlertExcursion!.AlertRule!.ConditionType,
                    d.AlertInstance!.AlertExcursion!.AlertRule!.ConditionParams)))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<Guid>> GetUnsentFallbacksAsync(
        DateTime createdBefore, DateTime since, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertDeliveries
            .AsNoTracking()
            .Where(d => d.FallbackForDeliveryId != null && d.Status == "pending" && d.DispatchedAt == null
                        && d.CreatedAt <= createdBefore && d.CreatedAt >= since)
            .OrderBy(d => d.CreatedAt)
            .Select(d => d.Id)
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task DeleteExcursionMutesAsync(Guid excursionId, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        await context.AlertExcursionMutes
            .Where(m => m.AlertExcursionId == excursionId)
            .ExecuteDeleteAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<int> CountActiveExcursionsAsync(CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertExcursions
            .AsNoTracking()
            .OfCondition(includeTest: true)
            .Where(e => e.EndedAt == null)
            .CountAsync(ct);
    }

    /// <summary>
    /// Gets alert excursions that are currently in the hysteresis (recovery) period.
    /// </summary>
    /// <remarks>
    /// Selected by the rule's tracker state, which the tracker decides from, rather than by the
    /// excursion's copy of the hysteresis start: a state from before that copy existed is in
    /// hysteresis with no start on either row.
    /// </remarks>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A collection of hysteresis excursion snapshots.</returns>
    public virtual async Task<IReadOnlyList<HysteresisExcursionSnapshot>> GetExcursionsInHysteresisAsync(
        CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertTrackerState
            .AsNoTracking()
            .Where(s => s.State == "hysteresis" && s.ActiveExcursionId != null)
            .Select(s => new HysteresisExcursionSnapshot(
                s.ActiveExcursionId!.Value, s.TenantId, s.AlertRuleId, s.HysteresisStartedAt))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<Guid>> GetDisabledRulesWithOpenExcursionAsync(CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertTrackerState
            .AsNoTracking()
            .Where(s => s.ActiveExcursionId != null)
            .Join(context.AlertRules.Where(r => !r.IsEnabled), s => s.AlertRuleId, r => r.Id, (s, r) => r.Id)
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<string>> GetInAppDestinationsForExcursionAsync(
        Guid excursionId, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await DestinationsForExcursion(context, excursionId, ChannelType.InApp).ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<string>> GetHomeAssistantInstancesSentExcursionAsync(
        Guid excursionId, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await DestinationsForExcursion(context, excursionId, ChannelType.HomeAssistant, deliveredOnly: true)
            .ToListAsync(ct);
    }

    private static IQueryable<string> DestinationsForExcursion(
        NocturneDbContext context, Guid excursionId, ChannelType channelType, bool deliveredOnly = false) =>
        context.AlertDeliveries
            .AsNoTracking()
            .Where(d => d.ChannelType == channelType && (!deliveredOnly || d.Status == "delivered"))
            .Join(context.AlertInstances.AsNoTracking(),
                d => d.AlertInstanceId, i => i.Id, (d, i) => new { d, i })
            .Where(x => x.i.AlertExcursionId == excursionId
                        && !string.IsNullOrEmpty(x.d.Destination))
            .Select(x => x.d.Destination)
            .Distinct();

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<AutoResolveExcursionSnapshot>> GetAutoResolveExcursionsAsync(
        CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        var excursions = await context.AlertExcursions
            .AsNoTracking()
            .OfCondition(includeTest: true)
            .Where(e => e.EndedAt == null)
            .Join(context.AlertRules.AsNoTracking(),
                e => e.AlertRuleId, r => r.Id, (e, r) => new { e, r })
            .Where(x => x.r.IsEnabled
                        && x.r.AutoResolveEnabled
                        && x.r.AutoResolveParams != null)
            .Select(x => new { x.e.Id, x.e.TenantId, Rule = x.r })
            .ToListAsync(ct);
        return excursions
            .Where(x => AlertRuleMapper.IsReadable(x.Rule))
            .Select(x => new AutoResolveExcursionSnapshot(x.Id, x.TenantId, AlertRuleMapper.ToSnapshot(x.Rule)))
            .ToList();
    }

    /// <inheritdoc/>
    public virtual async Task<TenantAlertContext?> GetTenantAlertContextAsync(
        Guid tenantId, CancellationToken ct)
    {
        await using var context = await _contexts.CreateForTenantAsync(tenantId, ct);

        var tenant = await context.Tenants
            .AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => new { t.Id, t.Slug, t.DisplayName, t.IsActive, t.LastReadingAt })
            .FirstOrDefaultAsync(ct);

        if (tenant is null) return null;

        var preferredName = await context.PatientRecords
            .AsNoTracking()
            .Select(p => p.PreferredName)
            .FirstOrDefaultAsync(ct);

        return new TenantAlertContext(
            tenant.Id, string.IsNullOrWhiteSpace(preferredName) ? null : preferredName, tenant.Slug, tenant.DisplayName,
            tenant.IsActive, tenant.LastReadingAt);
    }

    /// <inheritdoc/>
    public virtual async Task<SuppressionMark> MarkInstanceSuppressedAsync(
        Guid instanceId, string reason, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        var instance = await context.AlertInstances
            .FirstOrDefaultAsync(i => i.Id == instanceId, ct);
        if (instance is null) return SuppressionMark.NotMarked;

        // Idempotency: if a suppression reason is already stamped, leave it alone — a
        // second source (e.g. a future quiet-hours bypass code path) shouldn't clobber
        // the original. First writer wins.
        if (instance.SuppressionReason is not null) return SuppressionMark.NotMarked;

        var sent = await context.AlertDeliveries
            .Where(d => d.AlertInstanceId == instanceId
                        && (instance.RenotifiedAt == null || d.CreatedAt >= instance.RenotifiedAt))
            .Select(d => new { Unanswered = d.Status == "pending" && !d.IsTest && d.FallbackForDeliveryId == null })
            .ToListAsync(ct);
        if (sent.Count > 0)
            return sent.Exists(d => d.Unanswered) ? SuppressionMark.SendUnanswered : SuppressionMark.NotMarked;

        instance.SuppressionReason = reason;
        // Suppression closes the active dispatch path. Keep the row around with
        // status="triggered" so Acknowledge / Resolve still work normally.
        await context.SaveChangesAsync(ct);
        return SuppressionMark.Marked;
    }

    /// <summary>
    /// Marks <paramref name="instances"/>, whose quiet just ended, with the Do Not Disturb
    /// <paramref name="reason"/> that holds their send back, and keeps the level and cause it would have had
    /// for <see cref="OweMutedOpeningAsync"/>; nothing without a reason.
    /// </summary>
    private static async Task HoldAsync(
        IQueryable<AlertInstanceEntity> instances, string? reason, int level, string cause, CancellationToken ct)
    {
        if (reason is not null)
            await instances
                .ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.SuppressionReason, i => i.SuppressionReason ?? reason)
                    .SetProperty(i => i.RenotifyLevel, level)
                    .SetProperty(i => i.RenotifyCause, cause), ct);
    }

    private const int NoticeLockClass = 0x4E55_4E56;

    /// <inheritdoc/>
    /// <remarks>
    /// The rule is read again under the lock: a disable commits before its retirement resolves the
    /// rule's notices, so either this sees the rule disabled and records nothing, or the retirement
    /// sees the notice this records. An edit made since the caller read the rule likewise records
    /// nothing for the trees it replaced: the body, the auto-resolve tree or the client configuration
    /// that holds the snooze conditions. See <see cref="AdvisoryLockExtensions"/>.
    /// </remarks>
    public virtual Task<NoticeRecorded?> RecordUnevaluableNoticeAsync(
        AlertRuleSnapshot rule, string conditionVersion, DateTime at, CancellationToken ct) =>
        RecordNoticeAsync(
            rule.Id,
            e => e.UnevaluableConditionVersion = conditionVersion,
            (context, token) => RecordedAsync(UnevaluableRows(context, rule.Id, conditionVersion), token),
            at,
            (context, token) => context.AlertRules.AnyAsync(r => r.Id == rule.Id
                                                                 && r.IsEnabled
                                                                 && r.ConditionType == rule.ConditionType
                                                                 && r.ConditionParams == rule.ConditionParams
                                                                 && r.AutoResolveEnabled == rule.AutoResolveEnabled
                                                                 && r.AutoResolveParams == rule.AutoResolveParams
                                                                 && r.ClientConfiguration == rule.ClientConfiguration, token),
            ct);

    /// <inheritdoc/>
    /// <remarks>
    /// The rule is read by raw SQL, since no entity can hold its condition type or severity.
    /// </remarks>
    public virtual Task<NoticeRecorded?> RecordUnreadableRuleNoticeAsync(
        UnreadableAlertRule rule, string conditionVersion, DateTime at, CancellationToken ct) =>
        RecordNoticeAsync(
            rule.Id,
            e => e.UnevaluableConditionVersion = conditionVersion,
            (context, token) => RecordedAsync(UnevaluableRows(context, rule.Id, conditionVersion), token),
            at,
            async (context, token) => (await context.Database
                .SqlQuery<Guid>(
                    $"""SELECT id AS "Value" FROM alert_rules WHERE id = {rule.Id} AND tenant_id = {context.TenantId} AND is_enabled AND condition_type = {rule.StoredConditionType} AND severity = {rule.StoredSeverity} AND scope_class = {rule.StoredScopeClass} AND condition_params::text = {rule.ConditionParams}""")
                .ToListAsync(token)).Count > 0,
            ct);

    /// <inheritdoc/>
    /// <remarks>
    /// The rule and its tracker state are read again under the lock, which a disable takes before
    /// its retirement resolves the rule's notices, as for <see cref="RecordUnevaluableNoticeAsync"/>.
    /// </remarks>
    public virtual Task<NoticeRecorded?> RecordHeldNoticeAsync(
        Guid ruleId, DateTime heldSince, DateTime at, CancellationToken ct) =>
        RecordNoticeAsync(
            ruleId,
            e =>
            {
                e.HeldSince = heldSince;
                e.UnevaluableConditionVersion = $"held:{heldSince:O}";
            },
            (context, token) => RecordedAsync(HeldRows(context, ruleId, heldSince), token),
            at,
            async (context, token) =>
                await context.AlertRules.AnyAsync(r => r.Id == ruleId && r.IsEnabled, token)
                && await context.AlertTrackerState.AnyAsync(s => s.AlertRuleId == ruleId && s.HeldSince == heldSince, token),
            ct);

    /// <summary>
    /// Records the notice <paramref name="mark"/> marks under the rule's notice lock, unless
    /// <paramref name="standing"/> finds it standing or the rule no longer holds what the caller read.
    /// </summary>
    private async Task<NoticeRecorded?> RecordNoticeAsync(
        Guid ruleId,
        Action<AlertExcursionEntity> mark,
        Func<NocturneDbContext, CancellationToken, Task<NoticeRecorded?>> standing,
        DateTime at,
        Func<NocturneDbContext, CancellationToken, Task<bool>> ruleStillHoldsWhatTheRunRead,
        CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);
        return await context.ExecuteInTransactionJudgedByCommitAsync<NoticeRecorded?>(async token =>
        {
            await context.LockForTransactionAsync(NoticeLockClass, ruleId, token);

            if (!await ruleStillHoldsWhatTheRunRead(context, token))
                return null;

            if (await standing(context, token) is { } current)
            {
                if (current is not { Dispatched: false, OpenedOwedAt: null })
                    return current;

                // Settled without a send, so its send is owed from now: one that stops part-way is then finished.
                await context.AlertExcursions
                    .StandingNotices()
                    .Where(e => e.Id == current.ExcursionId)
                    .ExecuteUpdateAsync(s => s.SetProperty(e => e.OpenedOwedAt, at), token);
                return current with { OpenedOwedAt = at };
            }

            var excursion = new AlertExcursionEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = context.TenantId,
                AlertRuleId = ruleId,
                StartedAt = at,
                EndedAt = AlertExcursionEntity.NoticeStandingEnd,
                OpenedOwedAt = at,
            };
            mark(excursion);
            var instance = new AlertInstanceEntity
            {
                Id = Guid.CreateVersion7(),
                TenantId = context.TenantId,
                AlertExcursionId = excursion.Id,
                Status = "triggered",
                TriggeredAt = at,
            };
            context.AlertExcursions.Add(excursion);
            context.AlertInstances.Add(instance);
            await context.SaveChangesAsync(token);

            return new NoticeRecorded(excursion.Id, instance.Id, Dispatched: false, excursion.OpenedOwedAt);
        },
        standsWithoutCheck: recorded => recorded is null,
        ct: ct);
    }

    /// <inheritdoc/>
    public virtual async Task EndNoticeAsync(Guid excursionId, DateTime at, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        var notice = await context.AlertExcursions
            .StandingNotices()
            .FirstOrDefaultAsync(e => e.Id == excursionId && e.EndedAt > at, ct);
        if (notice is null) return;

        notice.EndedAt = at;
        notice.ClosedOwedAt = at;
        await context.SaveChangesAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<StandingUnevaluableNotice>> GetStandingUnevaluableNoticesAsync(
        Guid? ruleId, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await UnevaluableRows(context, ruleId)
            .Select(n => new StandingUnevaluableNotice(
                n.ExcursionId, n.InstanceId, n.AlertRuleId, n.ConditionVersion!, n.StartedAt, n.Dispatched, n.OpenedOwedAt))
            .ToListAsync(ct);
    }

    /// <summary>A standing notice as every read of one has it.</summary>
    private sealed class NoticeRow
    {
        public Guid ExcursionId { get; init; }
        public Guid InstanceId { get; init; }
        public Guid AlertRuleId { get; init; }
        public bool Dispatched { get; init; }
        public DateTime? OpenedOwedAt { get; init; }
        public DateTime StartedAt { get; init; }
        public DateTime? HeldSince { get; init; }
        public string? ConditionVersion { get; init; }
    }

    private static IQueryable<NoticeRow> NoticeRows(NocturneDbContext context, Guid? ruleId) =>
        context.AlertInstances
            .AsNoTracking()
            .OfStandingNotices()
            .Where(i => ruleId == null || i.AlertExcursion!.AlertRuleId == ruleId)
            .Select(i => new NoticeRow
            {
                ExcursionId = i.AlertExcursionId,
                InstanceId = i.Id,
                AlertRuleId = i.AlertExcursion!.AlertRuleId,
                Dispatched = i.AlertExcursion.OpenedOwedAt == null
                             && context.AlertDeliveries.Any(d => d.AlertInstanceId == i.Id),
                OpenedOwedAt = i.AlertExcursion.OpenedOwedAt,
                StartedAt = i.AlertExcursion.StartedAt,
                HeldSince = i.AlertExcursion.HeldSince,
                ConditionVersion = i.AlertExcursion.UnevaluableConditionVersion,
            });

    private static IQueryable<NoticeRow> UnevaluableRows(
        NocturneDbContext context, Guid? ruleId, string? conditionVersion = null) =>
        NoticeRows(context, ruleId)
            .Where(n => n.HeldSince == null)
            .Where(n => conditionVersion == null || n.ConditionVersion == conditionVersion);

    private static IQueryable<NoticeRow> HeldRows(
        NocturneDbContext context, Guid? ruleId, DateTime? heldSince = null) =>
        NoticeRows(context, ruleId)
            .Where(n => n.HeldSince != null)
            .Where(n => heldSince == null || n.HeldSince == heldSince);

    private static async Task<NoticeRecorded?> RecordedAsync(IQueryable<NoticeRow> rows, CancellationToken ct) =>
        await rows
            .Select(n => new NoticeRecorded(n.ExcursionId, n.InstanceId, n.Dispatched, n.OpenedOwedAt))
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<StandingHeldNotice>> GetStandingHeldNoticesAsync(
        Guid? ruleId, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await HeldRows(context, ruleId)
            .Select(n => new StandingHeldNotice(
                n.ExcursionId, n.InstanceId, n.AlertRuleId, n.HeldSince!.Value, n.Dispatched, n.OpenedOwedAt))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<IReadOnlyList<HeldRuleState>> GetHeldRuleStatesAsync(CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertTrackerState
            .AsNoTracking()
            .Where(s => s.HeldSince != null)
            .Select(s => new HeldRuleState(s.AlertRuleId, s.HeldSince!.Value, s.UpdatedAt, s.HeldFacts, s.State))
            .ToListAsync(ct);
    }

    /// <inheritdoc/>
    public virtual async Task<ILookup<Guid, AlertHoldBack>> GetHoldBacksAsync(CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        var open = await context.AlertHoldBacks
            .AsNoTracking()
            .Where(h => h.EndedAt == null)
            .OrderBy(h => h.StartedAt)
            .ThenBy(h => h.Id)
            .Select(h => new
            {
                h.AlertRuleId,
                HoldBack = new AlertHoldBack(
                    h.HeldBackById,
                    context.AlertRules.Where(r => r.Id == h.HeldBackById).Select(r => r.Name).FirstOrDefault()
                        ?? h.HeldBackByName,
                    h.StartedAt),
            })
            .ToListAsync(ct);
        return open.ToLookup(h => h.AlertRuleId, h => h.HoldBack);
    }

    /// <inheritdoc/>
    public virtual async Task<(IReadOnlyList<AlertHoldBackPeriod> Items, int TotalCount)> GetHoldBackPeriodsAsync(
        Guid? ruleId, int skip, int take, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        var periods = context.AlertHoldBacks.AsNoTracking();
        if (ruleId is { } rule)
            periods = periods.Where(h => h.AlertRuleId == rule);

        var totalCount = await periods.CountAsync(ct);
        var items = await periods
            .OrderByDescending(h => h.StartedAt)
            .ThenByDescending(h => h.Id)
            .Skip(skip)
            .Take(take)
            .Select(h => new AlertHoldBackPeriod(
                h.Id,
                h.AlertRuleId,
                h.AlertRule!.Name,
                h.HeldBackById,
                context.AlertRules.Where(r => r.Id == h.HeldBackById).Select(r => r.Name).FirstOrDefault()
                    ?? h.HeldBackByName,
                h.StartedAt,
                h.EndedAt))
            .ToListAsync(ct);
        return (items, totalCount);
    }

    /// <inheritdoc/>
    public virtual async Task EndHoldBacksAsync(IReadOnlyCollection<Guid> ruleIds, DateTime at, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        await context.AlertHoldBacks
            .Where(h => h.EndedAt == null && ruleIds.Contains(h.AlertRuleId))
            .ExecuteUpdateAsync(s => s.SetProperty(h => h.EndedAt, at), ct);
    }

    /// <inheritdoc/>
    public virtual async Task<bool> HadExcursionOpenAtAsync(Guid ruleId, DateTime at, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertExcursions
            .AsNoTracking()
            .OfCondition()
            .Where(e => e.AlertRuleId == ruleId)
            .ActiveAt(e => e.StartedAt, e => e.EndedAt, at, ActiveEnd.Inclusive)
            .AnyAsync(ct);
    }

    /// <summary>
    /// Gets alert instances whose snooze period has expired.
    /// </summary>
    /// <param name="asOf">The reference timestamp for determining if a snooze has expired.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A collection of expired snoozed instances.</returns>
    public virtual async Task<IReadOnlyList<SnoozedInstanceSnapshot>> GetExpiredSnoozedInstancesAsync(
        DateTime asOf, CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        return await context.AlertInstances
            .AsNoTracking()
            .OfCondition(includeTest: true)
            .Where(i => i.SnoozedUntil != null
                        && i.SnoozedUntil <= asOf
                        && i.Status != "resolved")
            .Join(context.AlertExcursions.OfCondition(includeTest: true),
                i => i.AlertExcursionId,
                e => e.Id,
                (i, e) => new { Instance = i, Excursion = e })
            .Join(context.AlertRules,
                x => x.Excursion.AlertRuleId,
                r => r.Id,
                (x, r) => new SnoozedInstanceSnapshot(
                    x.Instance.Id, x.Instance.TenantId, x.Instance.AlertExcursionId,
                    x.Instance.Status, x.Instance.SnoozedUntil!.Value, x.Instance.SnoozeCount,
                    r.Id, AlertRuleMapper.Readable(r.ConditionType), r.ConditionParams, r.ClientConfiguration,
                    x.Excursion.EndedAt, x.Excursion.HysteresisStartedAt, x.Excursion.AcknowledgedAt))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Returns a snapshot of every active excursion for the tenant, keyed by alert rule id.
    /// Materialises the projection in memory rather than via EF's expression tree so the
    /// <see cref="ActiveAlertSnapshot"/> record constructor can be used directly.
    /// </summary>
    /// <param name="ct">The cancellation token.</param>
    public virtual async Task<IReadOnlyDictionary<Guid, ActiveAlertSnapshot>> GetActiveAlertSnapshotsAsync(
        CancellationToken ct)
    {
        await using var context = await _contexts.CreateAsync(ct);

        var rows = await context.AlertExcursions
            .AsNoTracking()
            .OfCondition(includeTest: true)
            .Where(e => e.EndedAt == null)
            .Select(e => new
            {
                e.AlertRuleId,
                e.StartedAt,
                e.AcknowledgedAt,
                e.AcknowledgedBy,
                UnacknowledgedSince = context.AlertExcursionEvents
                    .Where(v => v.AlertExcursionId == e.Id && v.Kind == AlertExcursionEventKind.Acknowledged)
                    .Max(v => v.EndedAt),
                DeliveredAt = context.AlertDeliveries
                    .Where(d => d.AlertInstance!.AlertExcursionId == e.Id
                                && !d.IsTest && d.Status == "delivered"
                                && ChannelDestinations.OutsideApp.Contains(d.ChannelType))
                    .Min(d => d.DeliveredAt),
            })
            .ToListAsync(ct);

        var dict = new Dictionary<Guid, ActiveAlertSnapshot>(rows.Count);
        foreach (var row in rows)
        {
            // If the same rule has multiple active excursions, keep the earliest — matches the
            // semantics of "the alert is firing" rather than "the latest excursion fires".
            if (!dict.TryGetValue(row.AlertRuleId, out var existing) || row.StartedAt < existing.TriggeredAt)
            {
                dict[row.AlertRuleId] = new ActiveAlertSnapshot(
                    "firing", row.StartedAt, row.AcknowledgedAt, row.UnacknowledgedSince,
                    Earlier(row.DeliveredAt, row.AcknowledgedBy == AlertExcursion.AutoAcknowledgedBy ? null : row.AcknowledgedAt));
            }
        }

        return dict;
    }

    private static DateTime? Earlier(DateTime? a, DateTime? b) => a < b || b is null ? a : b;
}
