using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.AppPush;

/// <summary>
/// Asks for a run of the push jobs (<see cref="AppPushRequests"/>) when a live write adds a current glucose reading. An
/// import, a correction and a restored reading ask for none. The jobs decide everything else.
/// </summary>
internal sealed class AppPushSubscriber(
    ITenantAccessor tenant,
    IAppPushSender sender,
    AppPushRequests requests,
    TimeProvider time,
    ILogger<AppPushSubscriber> logger) : IRecordChangeSubscriber
{
    public RecordChangeStage Stage => RecordChangeStage.HandOff;

    public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        try
        {
            if (sender.CanSend && tenant.Context is { } site && AddsCurrentReading(batch))
                requests.Ask(site.TenantId);
        }
        catch (Exception ex)
        {
            // The write has committed, and a fault here would fail the upload.
            logger.LogError(ex, "Could not ask for the pushes of a reading");
        }

        return Task.CompletedTask;
    }

    private bool AddsCurrentReading(RecordsChanged batch)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return batch.Changes.Any(change =>
            change is { Origin: WriteOrigin.Live, Reannounced: false }
            && change.Created.OfType<SensorGlucose>().Any(reading => AppPushDelivery.IsCurrent(reading.Timestamp, now)));
    }
}
