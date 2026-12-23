using System.Collections.Concurrent;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Sends upstream what one V4 action wrote to the records v1 and v3 serve as treatments, as the treatments they are
/// served as once the action ends (<see cref="SendsTreatmentsUpstreamAttribute"/>). It hears of the records from the
/// repositories, so a create, an edit, a delete, a restore and what any of them writes beside the record it names
/// all reach it, and each treatment is sent once.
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
    ITreatmentStore store,
    LegacyTreatmentRepositories repositories,
    IWriteBackSentRecords sentRecords,
    ILogger<V4TreatmentWrites> logger,
    ITreatmentUpstream? upstream = null) : IRecordChangeSubscriber
{
    /// <summary>A stored row of a treatment.</summary>
    /// <param name="Key">What upstream finds its own document by: its legacy id, else its uuid.</param>
    private sealed record Row(Type Model, Guid Id, long Mills, string Key, string? LegacyId, Guid? CorrelationId, string? DataSource);

    private readonly ConcurrentDictionary<Guid, Row> _written = new();
    private readonly ConcurrentDictionary<Guid, Row> _deleted = new();
    private readonly ConcurrentDictionary<Guid, byte> _created = new();
    private readonly ConcurrentDictionary<Guid, byte> _groups = new();
    private bool _collecting;

    public RecordChangeStage Stage => RecordChangeStage.HandOff;

    public Task OnChangedAsync(RecordsChanged batch, CancellationToken ct)
    {
        if (!_collecting)
            return Task.CompletedTask;

        foreach (var change in batch.Changes.Where(c => c.Origin == WriteOrigin.Live))
        {
            foreach (var row in change.Created.Select(RowOf).OfType<Row>())
            {
                _created[row.Id] = 0;
                _written[row.Id] = row;
            }

            foreach (var row in change.Updated.Select(RowOf).OfType<Row>())
                _written[row.Id] = row;
            foreach (var row in change.Deleted.Select(RowOf).OfType<Row>())
                _deleted[row.Id] = row;
        }

        return Task.CompletedTask;
    }

    /// <summary>Starts keeping what the scope writes.</summary>
    public void Collect() => _collecting = upstream is not null;

    /// <summary>Says a record left the group <paramref name="correlationId"/>, whose meal is then another.</summary>
    public void LeftGroup(Guid correlationId) => _groups[correlationId] = 0;

    /// <summary>Says a part of <paramref name="record"/> was written that no change names, as the foods of its carbs are.</summary>
    public void Touch(IV4Record record)
    {
        if (RowOf(record) is { } row)
            _written[row.Id] = row;
    }

    private static Row? RowOf(object record) => record switch
    {
        DeviceEvent { IsInferred: true } or ProfileActivation => null,
        IV4Record v4 when LegacyTreatmentTables.Models.Contains(v4.GetType()) =>
            new(v4.GetType(), v4.Id, v4.Mills, v4.LegacyId ?? v4.Id.ToString(), v4.LegacyId, v4.CorrelationId, v4.DataSource),
        StateSpan { RecordId: { } id, OriginalId: { } legacyId } span when LegacyTreatmentTables.ServesStateSpan(span) =>
            new(typeof(StateSpan), id, span.StartMills, legacyId, legacyId, null, span.Source),
        _ => null,
    };

    /// <summary>
    /// Sends what was kept. The writes have committed, so nothing here is cancelled by the request, and a failure is
    /// logged rather than answered for them.
    /// </summary>
    public async Task SendAsync()
    {
        _collecting = false;
        if (upstream is null || (_written.IsEmpty && _deleted.IsEmpty && _groups.IsEmpty))
            return;

        try
        {
            if (await upstream.IsReadyAsync(CancellationToken.None))
                await SendKeptAsync(upstream);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "{Written} written and {Deleted} deleted treatment records were not sent upstream", _written.Count, _deleted.Count);
        }
    }

    private async Task SendKeptAsync(ITreatmentUpstream to)
    {
        var ct = CancellationToken.None;
        foreach (var id in _deleted.Keys)
            _written.TryRemove(id, out _);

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
            if (parts.All(p => _created.ContainsKey(p.Row.Id)))
                created.Add(treatment);
            else
                updated.Add((treatment, [.. parts.Where(p => p.Row.Key != key && !_created.ContainsKey(p.Row.Id)).Select(p => p.Row.Key).Distinct()]));
        }

        if (created.Count > 0)
            await to.OnCreatedAsync(created, ct);
        foreach (var (treatment, absorbed) in updated)
            await to.AbsorbAsync(treatment, absorbed, ct);

        var gone = _deleted.Values.Where(r => !stillServed.Contains(r.Key) && !DataSources.IsNightscoutConnector(r.DataSource)).ToList();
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
        var rows = new Dictionary<Guid, Row>(_written);
        List<Row> touched = [.. _written.Values, .. _deleted.Values];
        List<Guid> groups =
        [
            .. touched.Where(r => r.Model == typeof(Bolus) || r.Model == typeof(CarbIntake)).Select(r => r.CorrelationId).OfType<Guid>()
                .Concat(_groups.Keys).Distinct(),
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
            foreach (var row in found.Select(RowOf).OfType<Row>())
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
