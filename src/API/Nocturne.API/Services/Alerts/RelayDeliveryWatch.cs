using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Falls back from a send through Nocturne Relay that has no status <see cref="Bound"/> after it was
/// handed to the bot, for an urgent alert or one on a low or a fall (<see cref="IsWatched"/>).
/// </summary>
/// <remarks>
/// A timer per send keeps the bound to the second in the process that sent it; the sweep
/// (<see cref="AlertSweepJob"/>) falls back from any such send it finds past the bound, for a
/// process that stopped before its timer ran. <see cref="IAlertDeliveryService.FallBackAsync"/>
/// sends once per alert, so the two never send twice.
/// </remarks>
public sealed class RelayDeliveryWatch(
    IServiceScopeFactory scopes, TimeProvider time, IRuleScopeClassifier classifier, ILogger<RelayDeliveryWatch> logger)
{
    /// <summary>How long a send through the relay may go without a status before its alert falls back.</summary>
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    internal const string AuditEndpoint = "service:relay-delivery-watch";

    internal static string NoStatus => RelayFallbackReasons.Wire(RelayFallbackReason.NoStatus);

    /// <summary>Whether a send of <paramref name="rule"/> at <paramref name="severity"/> is watched: urgent, or one that alerts on a low or a fall.</summary>
    public bool IsWatched(AlertRuleSeverity severity, RuleScope? rule) =>
        severity == AlertRuleSeverity.Critical
        || (rule is not null
            && (rule.ScopeClass == RuleScopeClass.Low
                || (classifier.AlertsOn(rule.ConditionType, rule.ConditionParams) & (RuleAlertsOn.Low | RuleAlertsOn.Fall)) != 0));

    /// <summary>Checks the delivery <see cref="Bound"/> after <paramref name="sentAt"/>.</summary>
    public void Watch(TenantContext tenant, Guid deliveryId, DateTime sentAt)
    {
        var wait = sentAt + Bound - time.GetUtcNow().UtcDateTime;
        _ = RunAsync(tenant, deliveryId, wait < TimeSpan.Zero ? TimeSpan.Zero : wait);
    }

    private async Task RunAsync(TenantContext tenant, Guid deliveryId, TimeSpan wait)
    {
        try
        {
            await Task.Delay(wait, time);
            await CheckAsync(tenant, deliveryId, CancellationToken.None);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, CancellationToken.None))
        {
            logger.LogError(ex, "Could not check the relay send {DeliveryId}; the alert sweep checks it again", deliveryId);
        }
    }

    /// <summary>
    /// Falls back from the delivery when it still has no status, and counts that against the relay:
    /// a send the relay never answers is one it failed.
    /// </summary>
    internal async Task CheckAsync(TenantContext tenant, Guid deliveryId, CancellationToken ct)
    {
        await using var scope = TenantJobScope.Open(scopes, tenant, AuditEndpoint);
        await FallBackFromSilentAsync(scope.ServiceProvider, deliveryId, NoStatus, ct);
    }

    /// <inheritdoc cref="CheckAsync"/>
    internal static async Task FallBackFromSilentAsync(
        IServiceProvider services, Guid deliveryId, string reason, CancellationToken ct)
    {
        if (await services.GetRequiredService<IAlertDeliveryService>().FallBackAsync(deliveryId, reason, onlyWhilePending: true, ct))
            await services.GetRequiredService<IRelayChannelGate>().RecordSendAsync(false, ct);
    }
}
