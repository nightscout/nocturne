using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Row = Nocturne.API.Services.Treatments.V4TreatmentChanges.Row;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Sends upstream what one V4 action wrote to the records v1 and v3 serve as treatments, as the treatments they are
/// served as once the action ends (<see cref="SendsTreatmentsUpstreamAttribute"/>). It hears of the records from the
/// repositories (<see cref="V4TreatmentChanges"/>), so a create, an edit, a delete, a restore and what any of them
/// writes beside the record it names all reach it, and each treatment is sent once.
/// </summary>
/// <remarks>
/// It is a V4 writer's counterpart of <see cref="TreatmentService"/>, whose writes are sent whoever made them, a
/// person or an app. Nothing is kept outside an action, so no connector's publish is sent, and a device event
/// Nocturne inferred stays here. So does a profile switch: a client that follows the upstream may act on one.
/// <para>
/// A meal is one document, under its bolus's key. Carbs sent before their bolus was hold a document of their own,
/// which the meal's absorbs. A half deleted from a meal leaves the other to be sent as it is then served, and the
/// deleted half's document removed when it has another key.
/// </para>
/// </remarks>
internal sealed class V4TreatmentWrites(
    V4TreatmentChanges changes,
    ITreatmentStore store,
    LegacyTreatmentRepositories repositories,
    IWriteBackSentRecords sentRecords,
    ILogger<V4TreatmentWrites> logger,
    ITreatmentUpstream? upstream = null)
{
    /// <summary>Starts keeping what the scope writes.</summary>
    public void Collect() => changes.Collecting = upstream is not null;

    /// <summary>
    /// Says an edit moved <paramref name="moved"/> out of the group <paramref name="left"/>, whose meal is then another,
    /// or into its first one. The correlation id alone is no change a repository reports.
    /// </summary>
    public void Regrouped(IV4Record moved, Guid? left)
    {
        if (!changes.Collecting || V4TreatmentChanges.RowOf(moved) is not { } row)
            return;

        changes.Written[row.Id] = row;
        if (left is { } group)
            changes.LeftGroups[group] = 0;
    }

    /// <summary>
    /// Says the foods of a carb intake were written, which no change names. They give the treatment it is served as its
    /// food type, fat and protein.
    /// </summary>
    public async Task FoodsWrittenAsync(Guid carbIntakeId, CancellationToken ct)
    {
        if (changes.Collecting
            && await repositories.CarbIntakes.GetByIdAsync(carbIntakeId, ct) is { } carbs
            && V4TreatmentChanges.RowOf(carbs) is { } row)
            changes.Written[row.Id] = row;
    }

    /// <summary>
    /// Sends what was kept. The writes have committed, so nothing here is cancelled by the request, and a failure is
    /// logged rather than answered for them.
    /// </summary>
    public async Task SendAsync()
    {
        changes.Collecting = false;
        if (upstream is null || changes.IsEmpty)
            return;

        try
        {
            if (await upstream.IsReadyAsync(CancellationToken.None))
                await SendKeptAsync(upstream);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "{Written} written and {Deleted} deleted treatment records were not sent upstream", changes.Written.Count, changes.Deleted.Count);
        }
    }

    private async Task SendKeptAsync(ITreatmentUpstream to)
    {
        var ct = CancellationToken.None;
        foreach (var id in changes.Deleted.Keys)
            changes.Written.TryRemove(id, out _);

        var rows = await WithSiblingsAsync(ct);
        var served = await ServedAsync(rows, ct);
        var stillServed = new HashSet<string>(StringComparer.Ordinal);
        var created = new List<Treatment>();
        var updated = new List<(Treatment Treatment, string[] Absorbed)>();
        foreach (var parts in rows.Zip(served).Where(p => p.Second is not null).GroupBy(p => p.Second!.Id, p => (Row: p.First, Treatment: p.Second!)))
        {
            var treatment = parts.First().Treatment;
            var key = treatment.LegacyId ?? treatment.RecordId?.ToString();
            if (key is null)
                continue;

            stillServed.Add(key);
            if (parts.All(p => changes.Created.ContainsKey(p.Row.Id)))
                created.Add(treatment);
            else
                updated.Add((treatment, [.. parts.Where(p => p.Row.Key != key && !changes.Created.ContainsKey(p.Row.Id)).Select(p => p.Row.Key).Distinct()]));
        }

        if (created.Count > 0)
            await to.OnCreatedAsync(created, ct);
        foreach (var (treatment, absorbed) in updated)
            await to.AbsorbAsync(treatment, absorbed, ct);

        var gone = changes.Deleted.Values.Where(r => !stillServed.Contains(r.Key) && !DataSources.IsNightscoutConnector(r.DataSource)).ToList();
        var sent = await sentRecords.GetSentDeletedRowsAsync([.. gone.Select(r => r.Id)], ct);
        foreach (var row in gone.Where(r => sent.Contains(r.Id)))
        {
            await to.DeleteUpstreamAsync(
                new Treatment { LegacyId = row.Key, RecordId = row.Id, Mills = row.Mills, DataSource = row.DataSource }, [row.Key], ct);
        }
    }

    /// <summary>
    /// The rows written, and the live rows that shared a treatment with one written or deleted: the bolus and carbs of
    /// its group, and what is stored under its legacy id.
    /// </summary>
    private async Task<IReadOnlyList<Row>> WithSiblingsAsync(CancellationToken ct)
    {
        var rows = new Dictionary<Guid, Row>(changes.Written);
        List<Row> touched = [.. changes.Written.Values, .. changes.Deleted.Values];
        List<Guid> groups =
        [
            .. touched.Where(r => r.Model == typeof(Bolus) || r.Model == typeof(CarbIntake)).Select(r => r.CorrelationId).OfType<Guid>()
                .Concat(changes.LeftGroups.Keys).Distinct(),
        ];
        if (groups.Count > 0)
        {
            Add(await repositories.Boluses.GetByCorrelationIdsAsync(groups, ct));
            Add(await repositories.CarbIntakes.GetByCorrelationIdsAsync(groups, ct));
        }

        List<string> legacyIds = [.. touched.Select(r => r.LegacyId).OfType<string>().Distinct(StringComparer.Ordinal)];
        if (legacyIds.Count > 0)
        {
            foreach (var table in LegacyTreatmentTables.ByServedPrecedence)
                Add(await table.Records.GetByLegacyIdsAsync(repositories, legacyIds, ct));
        }

        return [.. rows.Values];

        void Add(IEnumerable<IV4Record> found)
        {
            foreach (var row in found.Select(V4TreatmentChanges.RowOf).OfType<Row>())
                rows.TryAdd(row.Id, row);
        }
    }

    private async Task<IReadOnlyList<Treatment?>> ServedAsync(IReadOnlyList<Row> rows, CancellationToken ct) =>
        rows.Count == 0
            ? []
            : (await store.ReadBackAsync(
                [
                    .. rows.Select(StoredTreatment (row) =>
                    {
                        var named = new Treatment { Id = row.Id.ToString() };
                        return row.Model == typeof(TempBasal) ? new StoredTreatment.Served(named, row.Id)
                            : row.Model == typeof(StateSpan) ? new StoredTreatment.Unnamed(named)
                            : new StoredTreatment.Named(named, row.Mills);
                    }),
                ], ct)).Served;
}
