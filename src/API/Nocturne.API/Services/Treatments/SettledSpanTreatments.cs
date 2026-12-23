using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Tells the clients of the legacy <c>treatments</c> collection of a treatment whose state span another span ended or
/// released (<see cref="RecordTypeChange.Settled"/>), such as an override that a new one ended.
/// </summary>
/// <remarks>
/// <see cref="TreatmentService"/> announces the treatments a write was given and knows of no other. The clients are
/// told through <see cref="SignalRTreatmentEventSink"/> alone, not through every sink, so this gives write-back no call.
/// What a V4 action changed beside its record reaches write-back through <see cref="V4TreatmentChanges"/>. The projection
/// is resolved when a span is told of, as it reads through the repositories that publish to this subscriber.
/// </remarks>
internal sealed class SettledSpanTreatments(
    IServiceProvider services, SignalRTreatmentEventSink clients, ILogger<SettledSpanTreatments> logger)
    : IRecordChangeSubscriber
{
    public RecordChangeStage Stage => RecordChangeStage.Announce;

    /// <remarks>
    /// The write has committed, so the read is uncancellable, and one that fails is only logged: the client then shows
    /// the old end until its next read.
    /// </remarks>
    public async Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        var settled = batch.Changes
            .Where(change => change.Origin == WriteOrigin.Live && change.RecordType == typeof(StateSpan) && change.Settled.Count > 0)
            .SelectMany(change => change.Updated.Cast<StateSpan>()
                .Where(span => span.RecordId is { } id && change.Settled.Contains(id)))
            .Where(LegacyTreatmentTables.ServesStateSpan)
            .DistinctBy(span => span.RecordId)
            .ToDictionary(span => span.RecordId!.Value.ToString(), span => span.Source, StringComparer.Ordinal);
        if (settled.Count == 0)
            return;

        IReadOnlyDictionary<string, Treatment> served;
        try
        {
            served = await services.GetRequiredService<IV4ToLegacyProjectionService>()
                .GetProjectedStateSpanTreatmentsAsync(settled.Keys, CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "{Count} treatments whose end another one moved could not be read", settled.Count);
            return;
        }

        foreach (var (id, treatment) in served)
            treatment.DataSource ??= settled[id];
        await clients.OnServedChangedAsync(
            created: [], updated: [.. served.Values.DistinctBy(treatment => treatment.Id)], removed: [], CancellationToken.None);
    }
}
