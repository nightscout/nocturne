using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.AidConfigurations;

/// <summary>
/// Adds the configuration an upload holds to the history: that of a device status, which the decomposer hands over,
/// and that of the <c>aaps</c> settings document, heard of through its write or read by a connector on a followed site.
/// </summary>
/// <remarks>
/// The upload is stored before this runs, so a history the database refuses is logged and the upload stands. AAPS
/// repeats its configuration, so the next report makes up for a lost one.
/// </remarks>
internal sealed class AidConfigurationRecorder(
    IAidConfigurationRepository history, TimeProvider time, ILogger<AidConfigurationRecorder> logger)
    : IRecordChangeSubscriber
{
    /// <remarks>Before clients are told, so that a client fan-out that throws cannot lose the report.</remarks>
    public RecordChangeStage Stage => RecordChangeStage.HandOff;

    public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct) =>
        RecordAsync(
            batch.Changes
                .Where(change => change.RecordType == typeof(Settings))
                .SelectMany(change => change.Created.Concat(change.Updated))
                .Cast<Settings>()
                .Select(Read),
            ct);

    /// <returns>Whether the history took the report, or there was none in <paramref name="document"/>.</returns>
    public Task<bool> RecordAsync(Settings document, CancellationToken ct) => RecordAsync([Read(document)], ct);

    private AidConfigurationObservation? Read(Settings document) =>
        AapsConfigurationReader.OfDocument(document, time.GetUtcNow().UtcDateTime);

    public Task RecordAsync(IEnumerable<DeviceStatusExtras> statuses, CancellationToken ct) =>
        RecordAsync(statuses.Select(AapsConfigurationReader.OfStatus), ct);

    private async Task<bool> RecordAsync(IEnumerable<AidConfigurationObservation?> reports, CancellationToken ct)
    {
        List<AidConfigurationObservation> held = [.. reports.OfType<AidConfigurationObservation>()];
        if (held.Count == 0)
            return true;

        try
        {
            await history.RecordAsync(held, ct);
            return true;
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "Could not add {Count} AID configuration report(s) to the history", held.Count);
            return false;
        }
    }
}
