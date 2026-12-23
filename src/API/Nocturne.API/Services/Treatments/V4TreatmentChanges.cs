using System.Collections.Concurrent;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// The rows of treatments one V4 action wrote, as the repositories report them, for <see cref="V4TreatmentWrites"/>.
/// It is apart from it because every repository depends on its subscribers, so one cannot depend on a repository.
/// </summary>
internal sealed class V4TreatmentChanges : IRecordChangeSubscriber
{
    /// <summary>A stored row of a treatment.</summary>
    /// <param name="Key">What upstream finds its own document by: its legacy id, else its uuid.</param>
    internal sealed record Row(Type Model, Guid Id, long Mills, string Key, string? LegacyId, Guid? CorrelationId, string? DataSource, object Record);

    public ConcurrentDictionary<Guid, Row> Written { get; } = new();
    public ConcurrentDictionary<Guid, Row> Deleted { get; } = new();
    public ConcurrentDictionary<Guid, byte> Created { get; } = new();

    /// <summary>The correlation ids a record left, whose meals are then others, each with the record.</summary>
    public ConcurrentDictionary<(Guid Group, Guid Record), byte> LeftGroups { get; } = new();

    /// <summary>The carb intakes whose foods were written, which give the treatment they are served as its food type, fat and protein.</summary>
    public ConcurrentDictionary<Guid, byte> CarbsWithFoods { get; } = new();

    /// <summary>Whether what the scope writes is kept, which it is only during a V4 action.</summary>
    public bool Collecting { get; set; }

    public bool IsEmpty => Written.IsEmpty && Deleted.IsEmpty && LeftGroups.IsEmpty && CarbsWithFoods.IsEmpty;

    /// <summary>
    /// Says an edit moved <paramref name="moved"/> out of the group <paramref name="left"/>, whose meal is then another,
    /// or into its first one. The correlation id alone is no change a repository reports.
    /// </summary>
    public void Regrouped(IV4Record moved, Guid? left)
    {
        if (!Collecting || RowOf(moved) is not { } row)
            return;

        Written[row.Id] = row;
        if (left is { } group)
            LeftGroups[(group, row.Id)] = 0;
    }

    /// <summary>Says the foods of a carb intake were written, which no repository reports.</summary>
    public void FoodsWritten(Guid carbIntakeId)
    {
        if (Collecting)
            CarbsWithFoods[carbIntakeId] = 0;
    }

    public RecordChangeStage Stage => RecordChangeStage.HandOff;

    public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        if (!Collecting)
            return Task.CompletedTask;

        foreach (var change in batch.Changes.Where(c => c.Origin == WriteOrigin.Live))
        {
            foreach (var row in change.Created.Select(RowOf).OfType<Row>())
            {
                Created[row.Id] = 0;
                Written[row.Id] = row;
            }

            foreach (var row in change.Updated.Select(RowOf).OfType<Row>())
                Written[row.Id] = row;
            foreach (var row in change.Deleted.Select(RowOf).OfType<Row>())
                Deleted[row.Id] = row;
        }

        return Task.CompletedTask;
    }

    public static Row? RowOf(object record) => record switch
    {
        DeviceEvent { IsInferred: true } or ProfileActivation => null,
        IV4Record v4 when LegacyTreatmentTables.Models.Contains(v4.GetType()) =>
            new(v4.GetType(), v4.Id, v4.Mills, v4.LegacyId ?? v4.Id.ToString(), v4.LegacyId, v4.CorrelationId, v4.DataSource, v4),
        StateSpan { RecordId: { } id, OriginalId: { } legacyId } span when LegacyTreatmentTables.ServesStateSpan(span) =>
            new(typeof(StateSpan), id, span.StartMills, legacyId, legacyId, null, span.Source, span),
        _ => null,
    };
}
