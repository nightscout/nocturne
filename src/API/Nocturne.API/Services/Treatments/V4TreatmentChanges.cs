using System.Collections.Concurrent;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// The rows of treatments one V4 action wrote, as the repositories report them, for <see cref="V4TreatmentWrites"/>, and
/// the meals a v1 or v3 write left joined from records that do not go upstream as one (<see cref="SendMealsAsync"/>).
/// It is apart from it because every repository depends on its subscribers, so one cannot depend on a repository.
/// </summary>
/// <remarks>
/// The send has a scope of its own, so an upstream that is slow or gone holds the answer for <see cref="AnswerWithin"/>
/// at most and the send goes on after it. The scope reads as no one, since the caller is told nothing of what it reads
/// and a member limited to the last day may write a dose dated before it. A send still going when the API stops is
/// lost, as is any the upstream refused: the next edit of the treatment sends it, and a deleted one keeps its copy.
/// </remarks>
internal sealed class V4TreatmentChanges(
    IServiceScopeFactory scopes, ITenantAccessor tenant, ILogger<V4TreatmentChanges> logger) : IRecordChangeSubscriber, IV4TreatmentWrites
{
    private const string AuditEndpoint = "write-back:v4";

    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(5);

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

    /// <summary>
    /// The rows whose dose or time a v1 or v3 write gave, of which only those in one of its meals are sent; null for a V4
    /// action, whose <see cref="Written"/> holds them all.
    /// </summary>
    public IReadOnlySet<Guid>? Touched { get; private init; }

    /// <summary>Whether a connector stored the record, other than the Nightscout one, whose records upstream holds itself.</summary>
    public static bool IsOfAConnector(string? dataSource) =>
        DataSources.IsConnector(dataSource) && !DataSources.IsNightscoutConnector(dataSource);

    /// <summary>Whether what the scope writes is kept, which it is only during a V4 action.</summary>
    private bool _collecting;

    private bool IsEmpty => Written.IsEmpty && Deleted.IsEmpty && LeftGroups.IsEmpty && CarbsWithFoods.IsEmpty;

    public void Begin() => _collecting = true;

    public async Task EndAsync()
    {
        _collecting = false;
        if (!IsEmpty)
            await SendInTimeAsync();
    }

    /// <summary>
    /// Sends the meals whose boluses are <paramref name="boluses"/>, as a V4 action that edited them does: each half to
    /// the document that holds it.
    /// </summary>
    /// <param name="boluses">The boluses of the meals.</param>
    /// <param name="written">What the write did.</param>
    public Task SendMealsAsync(IReadOnlyCollection<Guid> boluses, LinkedCopies written)
    {
        var meals = new V4TreatmentChanges(scopes, tenant, logger) { Touched = written.Dosed };
        foreach (var id in boluses)
            meals.Written[id] = new Row(typeof(Bolus), id, 0, id.ToString(), null, null, null, id);
        foreach (var id in written.Inserted.SelectMany(ids => ids))
            meals.Created[id] = 0;
        return meals.SendInTimeAsync();
    }

    private async Task SendInTimeAsync()
    {
        var caller = tenant.Context;
        Task sending;
        using (ExecutionContext.SuppressFlow())
            sending = Task.Run(() => SendAsync(caller));
        await Task.WhenAny(sending, Task.Delay(AnswerWithin));
    }

    private async Task SendAsync(TenantContext? caller)
    {
        try
        {
            await using var scope = TenantJobScope.Open(scopes, caller, AuditEndpoint);
            await scope.ServiceProvider.GetRequiredService<V4TreatmentWrites>().SendAsync(this);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "{Written} written and {Deleted} deleted treatment records were not sent upstream", Written.Count, Deleted.Count);
        }
    }

    public void Regrouped(IV4Record moved, Guid? left)
    {
        if (!_collecting || RowOf(moved) is not { } row)
            return;

        Written[row.Id] = row;
        if (left is { } group)
            LeftGroups[(group, row.Id)] = 0;
    }

    public void FoodsWritten(Guid carbIntakeId)
    {
        if (_collecting)
            CarbsWithFoods[carbIntakeId] = 0;
    }

    public RecordChangeStage Stage => RecordChangeStage.HandOff;

    public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        if (!_collecting)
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
