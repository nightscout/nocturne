using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.API.Services.Realtime;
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
/// <param name="services">Holds the projection.</param>
/// <param name="clients">The sends.</param>
/// <param name="logger">Told of a failed read.</param>
/// <param name="overlapping">The writes that overlap this scope's; none in tests of one write.</param>
internal sealed class SettledSpanTreatments(
    IServiceProvider services, SignalRTreatmentEventSink clients, ILogger<SettledSpanTreatments> logger,
    OverlappingWrites? overlapping = null)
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
            .ToDictionary(span => span.RecordId!.Value, span => span.Source);
        if (settled.Count == 0)
            return;

        var projection = services.GetRequiredService<IV4ToLegacyProjectionService>();
        IReadOnlyDictionary<string, Treatment> served;
        try
        {
            served = await projection.GetProjectedStateSpanTreatmentsAsync(
                [.. settled.Keys.Select(id => id.ToString())], CancellationToken.None);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogWarning(ex, "{Count} treatments whose end another one moved could not be read", settled.Count);
            return;
        }

        foreach (var (id, treatment) in served)
            treatment.DataSource ??= settled[Guid.Parse(id)];
        await new ServedTreatmentEvents(clients, overlapping, rows => projection.GetServedRowsAsync(rows, CancellationToken.None),
                logger: logger, withheld: rows => projection.GetWithheldFromLoopsAsync(rows, CancellationToken.None))
            .TellAsync(
                new ToldChanges([.. served.Values.DistinctBy(treatment => treatment.Id).Select(t => new ServedChange(t, Created: false))]),
                settled.Keys);
    }
}
