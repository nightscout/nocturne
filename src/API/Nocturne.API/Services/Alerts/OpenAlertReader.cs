using Microsoft.EntityFrameworkCore;
using Nocturne.API.Authorization;
using Nocturne.API.Models.Responses;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>Who reads the open alerts, and what of the other people around an alert they may see.</summary>
/// <param name="Authority">What the caller's acknowledgement would do.</param>
/// <param name="NamesMembers">Whether the caller may see which member acknowledged an alert.</param>
/// <param name="ReceiptsOnlyFor">The actor whose receipts alone the caller may see; null for all of them.</param>
public sealed record OpenAlertViewer(
    AlertAcknowledgementAuthority Authority, bool NamesMembers, AlertActor? ReceiptsOnlyFor);

/// <summary>
/// The tenant's open excursions as a client is served them: the active alerts list and the answer to a
/// phone that follows both read them here.
/// </summary>
public class OpenAlertReader(
    INocturneDbContextFactory contexts,
    IAlertAcknowledgementService acknowledgements,
    ITenantAccessor tenant,
    TimeProvider time)
{
    /// <summary>Every excursion that has not ended, test fires included, newest first.</summary>
    public async Task<List<ActiveExcursionResponse>> ReadAsync(OpenAlertViewer viewer, CancellationToken ct)
    {
        await using var db = await contexts.CreateAsync(ct);

        var excursions = await db.AlertExcursions
            .AsNoTracking()
            .Include(e => e.AlertRule)
            .Include(e => e.Instances)
            .OfCondition(includeTest: true)
            .Where(e => e.EndedAt == null)
            .OrderByDescending(e => e.StartedAt)
            .ToListAsync(ct);

        var mutesOfCaller = viewer.Authority.SubjectId is { } id
            ? await db.AlertExcursionMutes
                .AsNoTracking()
                .Where(m => m.SubjectId == id)
                .ToDictionaryAsync(m => m.AlertExcursionId, ct)
            : [];

        var acknowledgesForEveryone = excursions.Count > 0
            && await acknowledgements.AcknowledgesForEveryoneAsync(tenant.TenantId, viewer.Authority, ct);

        var ruleIds = excursions.Select(e => e.AlertRuleId).ToList();
        var holds = await db.AlertTrackerState
            .AsNoTracking()
            .Where(s => ruleIds.Contains(s.AlertRuleId) && s.HeldSince != null)
            .Select(s => new HeldRuleState(s.AlertRuleId, s.HeldSince!.Value, s.UpdatedAt, s.HeldFacts, s.State))
            .ToDictionaryAsync(s => s.AlertRuleId, AlertHold.Of, ct);

        var receipts = await AlertReceiptService.ReadAsync(
            db, excursions.Select(e => e.Id).ToList(), viewer.ReceiptsOnlyFor, ct);
        var now = time.GetUtcNow().UtcDateTime;
        return excursions.Select(e => new ActiveExcursionResponse
        {
            Hold = holds.GetValueOrDefault(e.AlertRuleId),
            Id = e.Id,
            AlertRuleId = e.AlertRuleId,
            RuleName = e.AlertRule?.Name ?? string.Empty,
            ConditionType = AlertRuleMapper.Readable(e.AlertRule?.ConditionType ?? AlertConditionType.Threshold),
            Severity = AlertRuleMapper.Readable(e.AlertRule?.Severity ?? AlertRuleSeverity.Warning),
            StartedAt = e.StartedAt,
            AcknowledgedAt = e.AcknowledgedAt,
            AcknowledgedBy = viewer.NamesMembers ? e.AcknowledgedBy : null,
            AcknowledgedApp = viewer.NamesMembers ? e.AcknowledgedApp : null,
            AcknowledgementGivenAt = viewer.NamesMembers ? e.AcknowledgementGivenAt : null,
            MutedByCaller = mutesOfCaller.ContainsKey(e.Id),
            MutedAt = mutesOfCaller.GetValueOrDefault(e.Id)?.CreatedAt,
            MutedApp = mutesOfCaller.GetValueOrDefault(e.Id)?.App,
            MuteGivenAt = mutesOfCaller.GetValueOrDefault(e.Id)?.GivenAt,
            AcknowledgesForEveryone = acknowledgesForEveryone,
            MetBy = AlertMetByReadScopeGuard.Redact(
                AlertMetPoints.Read(e.Instances.Where(i => i.MetBy != null).MinBy(i => i.TriggeredAt)?.MetBy),
                viewer.Authority.GrantedScopes),
            Receipts = AlertReceiptResponse.From(receipts[e.Id]),
            HysteresisStartedAt = e.HysteresisStartedAt,
            SnoozedUntil = e.Instances
                .Where(i => i.ResolvedAt == null)
                .Select(i => AlertSnooze.ActiveUntil(i.SnoozedUntil, now))
                .Max(),
            SilencedAt = e.SilencedAt,
            HeldByDoNotDisturb = e.Instances.Any(i => i.ResolvedAt == null && i.SuppressionReason != null),
            ActiveInstances = e.Instances
                .Where(i => i.ResolvedAt == null)
                .Select(i => new ActiveInstanceResponse
                {
                    Id = i.Id,
                    Status = i.Status,
                    TriggeredAt = i.TriggeredAt,
                    SuppressionReason = i.SuppressionReason,
                    SnoozedUntil = AlertSnooze.ActiveUntil(i.SnoozedUntil, now),
                    SnoozeCount = i.SnoozeCount,
                })
                .ToList(),
        }).ToList();
    }
}
