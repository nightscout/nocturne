using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Sends, once, each open alert with a send that Do Not Disturb holds back, when no scope covers its
/// rule any more, nobody has answered it and its condition still holds on a recent reading
/// (docs/alerts/engine-semantics.md §7).
/// </summary>
/// <remarks>
/// For an alert that was never sent this is its opening's dispatch, and for one held back at the end of
/// a snooze, a silence or an acknowledgement it is the send due then. The write that clears the mark
/// holds the opening owed (<see cref="IAlertRepository.OweMutedOpeningAsync"/>), and
/// <see cref="IExcursionOpenedHandler"/> sends it, so the sweep finishes a run that dies between.
/// An alert whose condition does not hold now, or is unknown, stays muted and is asked about again by
/// the next sweep. A rule comes after the rules that supersede it, so an alert sent here silences the
/// lower one before that is sent too.
/// </remarks>
public interface IMutedAlertCheck
{
    /// <param name="enabled">The tenant's enabled rules that can be read.</param>
    /// <param name="current">The base context that says what the glucose is now, read only when an alert may be sent.</param>
    /// <param name="ct">The cancellation token.</param>
    Task CheckAsync(
        IReadOnlyList<AlertRuleSnapshot> enabled, Func<CancellationToken, Task<SensorContext>> current, CancellationToken ct);
}

internal sealed class MutedAlertCheck(
    IAlertRepository repository,
    IDoNotDisturbNow doNotDisturb,
    ISensorContextEnricher contextEnricher,
    IAlertEvaluationEngine engine,
    IExcursionOpenedHandler openedHandler,
    ITenantAccessor tenantAccessor,
    TimeProvider timeProvider,
    ILogger<MutedAlertCheck> logger)
    : IMutedAlertCheck
{
    public async Task CheckAsync(
        IReadOnlyList<AlertRuleSnapshot> enabled, Func<CancellationToken, Task<SensorContext>> current, CancellationToken ct)
    {
        try
        {
            await SendAsync(enabled, current, ct);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "The check of muted alerts of tenant {TenantId} did not finish; the sweep runs it again",
                tenantAccessor.TenantId);
        }
    }

    private async Task SendAsync(
        IReadOnlyList<AlertRuleSnapshot> enabled, Func<CancellationToken, Task<SensorContext>> current, CancellationToken ct)
    {
        var muted = await repository.GetMutedAlertsAsync(ct);
        if (muted.Count == 0) return;

        var dnd = await doNotDisturb.ReadAsync(timeProvider.GetUtcNow().UtcDateTime, ct: ct);
        // The quiet hours were read in UTC, so that they are over is a guess.
        if (dnd.ZoneUnread) return;

        var rules = RuleReferenceResolver.FilterEvaluable(
                [.. enabled.Where(rule => muted.Any(alert => alert.AlertRuleId == rule.Id)
                                          && !DndSuppressionGate.IsSuppressed(rule, dnd.Resolution.Scopes))],
                logger,
                enabled.Select(rule => rule.Id).ToHashSet())
            .ToDictionary(rule => rule.Id);
        var released = muted.Where(alert => rules.ContainsKey(alert.AlertRuleId)).ToList();
        if (released.Count == 0) return;

        var context = await contextEnricher.EnrichAsync(
            await current(ct), released.Select(alert => rules[alert.AlertRuleId]).ToList(), ct);
        var supersession = await repository.GetSupersessionAsync(ct);
        foreach (var alert in supersession.Order(released, alert => alert.AlertRuleId))
        {
            var rule = rules[alert.AlertRuleId];
            if (!await engine.HoldsAsync(rule, context, ct))
                continue;

            var now = timeProvider.GetUtcNow().UtcDateTime;
            if (!await repository.OweMutedOpeningAsync(alert, now, ct))
                continue;

            logger.LogInformation(
                "Do Not Disturb no longer covers rule {RuleName}, whose alert instance {InstanceId} it held back; sending it",
                rule.Name, alert.InstanceId);
            await openedHandler.HandleOpenedAsync(
                rule, alert.ExcursionId, now, context, tenantAccessor.TenantId, late: true, metBy: [], callerCloses: false, ct);
        }
    }
}
