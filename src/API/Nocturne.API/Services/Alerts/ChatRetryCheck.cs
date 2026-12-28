using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Sends the failed chat deliveries again whose next try is due (<see cref="ChatRetry"/>), each with the
/// newest reading, until the alert is answered or ends.
/// </summary>
/// <remarks>
/// A try that Do Not Disturb covers stays due and goes out once it ends. One that fails does not stop the
/// next, and the sweep asks for it again.
/// </remarks>
public interface IChatRetryCheck
{
    /// <param name="current">The base context that says what the glucose is now, read only when a try is due.</param>
    /// <param name="ct">The cancellation token.</param>
    Task CheckAsync(Func<CancellationToken, Task<SensorContext>> current, CancellationToken ct);
}

internal sealed class ChatRetryCheck(
    IAlertRepository repository,
    IDoNotDisturbNow doNotDisturb,
    IAlertDeliveryService deliveries,
    TimeProvider timeProvider,
    ILogger<ChatRetryCheck> logger) : IChatRetryCheck
{
    public async Task CheckAsync(Func<CancellationToken, Task<SensorContext>> current, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var due = await repository.GetDueChatRetriesAsync(now, ct);
        if (due.Count == 0) return;

        var scopes = (await doNotDisturb.ReadAsync(now, ct: ct)).Resolution.Scopes;
        SensorContext? context = null;
        foreach (var retry in due)
        {
            if (DndSuppressionGate.SuppressingScope(retry.Severity, retry.AllowThroughDnd, retry.ScopeClass, scopes) is not null)
                continue;

            context ??= await current(ct);
            try
            {
                await deliveries.RetryAsync(retry.DeliveryId, context, ct);
            }
            catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
            {
                logger.LogError(ex, "Sending delivery {DeliveryId} again failed; the next sweep tries it", retry.DeliveryId);
            }
        }
    }
}
