using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Sends an open alert again once the engine decided its quiet is over: a lapsed snooze
/// (<see cref="IAlertSnoozeService.ResumeAsync"/>), a released silence
/// (<see cref="AlertSupersessionCheck"/>, docs/alerts/engine-semantics.md §6.5.6) or a repeat
/// interval that passed (<see cref="AlertRepeatCheck"/>, §6.5.7), or an acknowledgement that a long
/// gap ended (<see cref="AcknowledgementEndedHandler"/>, §6.5.8), whose evaluation has recorded the send already.
/// </summary>
/// <remarks>
/// The quiet is ended through the caller's write: with null when Do Not Disturb covers the rule,
/// which sends nothing, and otherwise with the instant of the send, which the same write records as
/// the instance's latest send and holds the excursion's opening owed, so a run that dies after it is
/// finished by the sweep. A write another run won first sends nothing. A repeat is not written at all
/// when Do Not Disturb covers the rule: it stays due, and its level does not climb while nothing is
/// sent. A member's mute skips only that member's channels, so the repeat is recorded and climbs to
/// the channels of the members who did not mute. An excursion that ended while
/// the alert was sent has its close owed again before the opening is settled, so the sweep finishes
/// a run that dies between; the caller runs that close
/// (<see cref="IExcursionResolutionHandler.CloseAgainIfEndedAsync"/>). A quiet that ends under Do Not
/// Disturb marks an instance no channel has had, such as one that opened silent, as suppressed, or every
/// alarm that sounds would take it up and its rule would silence others (docs/alerts/engine-semantics.md
/// §6.5.6). A <c>recorded</c> send has cleared the mark already, so it is marked before its opening is
/// settled; any other is marked only once this run ended the quiet, since the run that won may send it.
/// </remarks>
internal sealed class AlertRenotifier(
    ITenantAccessor tenantAccessor,
    IAlertRepository repository,
    IAlertRuleRepository ruleRepository,
    IAlertDeliveryService deliveryService,
    ISensorContextEnricher contextEnricher,
    ICanonicalGlucoseService canonicalGlucose,
    TimeProvider timeProvider,
    ILogger<AlertRenotifier> logger)
{
    public async Task<Renotification> RenotifyAsync(
        AlertRuleSnapshot rule,
        Guid excursionId,
        Guid instanceId,
        DateTime now,
        Func<DateTime?, Task<QuietEnd>> end,
        CancellationToken ct,
        bool repeat = false,
        bool recorded = false)
    {
        var tenantId = tenantAccessor.TenantId;

        // Same freshness bar as the sweep's snooze context: a stale value would describe a patient
        // who may have moved on, so the re-notification carries no reading instead.
        var latest = (await AlertReadings.SelectAsync(canonicalGlucose, now, ct)).Selected;
        var fresh = latest is not null && AlertReadings.HasValue(latest)
                    && now - latest.Timestamp <= AlertRuleGlucoseFreshness.Default
            ? latest
            : null;
        var trend = fresh is null ? default : await ReadingTrend.ForAsync(fresh, canonicalGlucose, ct);
        var baseContext = new SensorContext
        {
            LatestValue = fresh?.Mgdl.ToDecimal(),
            LatestTimestamp = fresh?.Timestamp,
            TrendRate = trend.Rate,
            TrendBucket = trend.Bucket,
            LastReadingAt = latest?.Timestamp,
            LatestSource = fresh is null ? null : ReadingSource.Of(fresh),
        };

        // The enricher is only consulted for the active DND scopes. If the store cannot be read the
        // alert is delivered: missing a still-standing alert is the worse error.
        var context = baseContext;
        try
        {
            context = await contextEnricher.EnrichAsync(baseContext, [rule], ct);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogError(ex,
                "Failed to enrich context to re-notify alert instance {InstanceId}; delivering without DND check",
                instanceId);
        }

        if (DndSuppressionGate.SuppressingScope(rule, context.ActiveDndScopes) is { } scope)
        {
            // The sweep asks again on every run while a repeat stays due.
            if (repeat)
            {
                logger.LogDebug(
                    "DND (scope {Scope}) covers rule {RuleName}; the repeat of alert instance {InstanceId} waits",
                    scope, rule.Name, instanceId);
                return Renotification.NotSent;
            }
            logger.LogInformation(
                "DND (scope {Scope}) covers rule {RuleName}; alert instance {InstanceId} is not re-notified",
                scope, rule.Name, instanceId);
            var reason = DndSuppressionGate.SuppressionReason(scope);
            if (recorded)
                await repository.MarkInstanceSuppressedAsync(instanceId, reason, ct);
            if (await end(null) != QuietEnd.Lost && !recorded)
                await repository.MarkInstanceSuppressedAsync(instanceId, reason, ct);
            return Renotification.NotSent;
        }

        var inputs = await RuleSendInputs.ReadAsync(rule.Id, tenantId, repository, ruleRepository, ct);
        var payload = AlertPayloads.Build(
            rule, baseContext, tenantId, excursionId, instanceId, inputs.Tenant, inputs.ActiveExcursionCount, now);

        var ended = await end(now);
        if (ended == QuietEnd.Lost)
        {
            logger.LogInformation(
                "Another run ended the quiet of alert instance {InstanceId} first; not re-notifying", instanceId);
            return Renotification.NotSent;
        }

        await deliveryService.RenotifyAsync(instanceId, inputs.Channels, payload, ct);
        var closed = await repository.OweCloseIfEndedAsync(excursionId, timeProvider.GetUtcNow().UtcDateTime, ct);
        if (ended == QuietEnd.EndedHoldingOpening)
            await repository.SettleTransitionAsync(excursionId, ExcursionTransitionType.ExcursionOpened, now, ct);
        return closed ? Renotification.EndedWhileSending : Renotification.Sent;
    }
}

/// <summary>What <see cref="AlertRenotifier.RenotifyAsync"/> did.</summary>
internal enum Renotification
{
    NotSent,
    Sent,

    /// <summary>Sent, and the excursion ended meanwhile: its close is owed again for the caller to run.</summary>
    EndedWhileSending,
}
