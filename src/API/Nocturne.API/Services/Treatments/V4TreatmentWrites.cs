using System.Collections.Concurrent;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Row = Nocturne.API.Services.Treatments.V4TreatmentChanges.Row;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Sends upstream what one V4 action wrote to the records v1 and v3 serve as treatments, as the treatments they are
/// served as once the action ends (<see cref="SendsTreatmentsUpstreamAttribute"/>). The repositories report the
/// records (<see cref="V4TreatmentChanges"/>), so a create, an edit, a delete, a restore and what any of them writes
/// beside the record it names all reach it, and each treatment is sent once.
/// </summary>
/// <remarks>
/// It is a V4 writer's counterpart of <see cref="TreatmentService"/>, whose writes are sent whoever made them, a
/// person or an app. Nothing is kept outside an action, so no connector's publish is sent, and a device event
/// Nocturne inferred stays here, as does a profile switch recorded through V4, which v1 and v3 do not serve either.
/// <para>
/// A meal is one document, under its bolus's key. Carbs sent before their bolus was hold a document of their own,
/// which the meal's absorbs, as what is left of a meal absorbs the document of a half that was deleted. Carbs whose
/// document another client created keep it, and the bolus goes without them. Records under one legacy id share the
/// document of that id, so it carries the dose of each, also when they are served as treatments of their own.
/// </para>
/// </remarks>
internal sealed class V4TreatmentWrites(
    ITreatmentStore store,
    LegacyTreatmentRepositories repositories,
    IWriteBackSentRecords sentRecords,
    ITenantAccessor tenant,
    ILogger<V4TreatmentWrites> logger,
    ITreatmentUpstream? upstream = null)
{
    /// <summary>
    /// Held from the read of what was written until it is sent, one action at a time per tenant: the last send is then
    /// of a read made after every write before it. In-process, so two API processes can still cross.
    /// </summary>
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();

    /// <summary>A document to write.</summary>
    /// <param name="Key">What upstream finds it by.</param>
    /// <param name="Rows">The rows whose content it carries.</param>
    /// <param name="Absorbs">The keys of the documents it takes the place of.</param>
    private sealed record Outgoing(string Key, Treatment Treatment, IReadOnlyList<Row> Rows, HashSet<string> Absorbs);

    /// <summary>
    /// Sends what was kept. The writes have committed, so a failure is logged rather than answered for them.
    /// </summary>
    public async Task SendAsync(V4TreatmentChanges changes)
    {
        if (upstream is null)
            return;

        var gate = Gates.GetOrAdd(tenant.TenantId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            if (await upstream.IsReadyAsync(CancellationToken.None))
                await SendKeptAsync(upstream, changes, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "{Written} written and {Deleted} deleted treatment records were not sent upstream", changes.Written.Count, changes.Deleted.Count);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task SendKeptAsync(ITreatmentUpstream to, V4TreatmentChanges changes, CancellationToken ct)
    {
        foreach (var id in changes.CarbsWithFoods.Keys)
        {
            if (await repositories.CarbIntakes.GetByIdAsync(id, ct) is { } carbs && V4TreatmentChanges.RowOf(carbs) is { } row)
                changes.Written.TryAdd(id, row);
        }

        foreach (var id in changes.Deleted.Keys)
            changes.Written.TryRemove(id, out _);

        var rows = await WithSiblingsAsync(changes, ct);
        var outgoing = await ApartAsync(to, OnePerKey(rows, await ServedAsync(rows, ct)), changes, ct);
        var absorbedByNone = await AbsorbDeletedAsync(outgoing, changes, ct);

        var created = outgoing.Where(o => o.Absorbs.Count == 0 && o.Rows.All(r => changes.Created.ContainsKey(r.Id))).ToList();
        if (created.Count > 0)
            await to.OnCreatedAsync([.. created.Select(o => o.Treatment)], ct);
        foreach (var update in outgoing.Except(created))
            await to.AbsorbAsync(update.Treatment, update.Absorbs, ct);

        foreach (var row in absorbedByNone)
        {
            await to.DeleteUpstreamAsync(
                new Treatment { LegacyId = row.Key, RecordId = row.Id, Mills = row.Mills, DataSource = row.DataSource }, [row.Key], ct);
        }
    }

    /// <summary>What each key's document carries, from the treatments its rows are served as.</summary>
    private static List<Outgoing> OnePerKey(IReadOnlyList<Row> rows, IReadOnlyList<Treatment?> served) =>
    [
        .. rows.Zip(served)
            .Where(part => part.Second is not null)
            .GroupBy(part => part.Second!.Id, part => (Row: part.First, Treatment: part.Second!))
            .Select(parts => (parts.First().Treatment, Rows: parts.Select(p => p.Row).OrderBy(Precedence).ToList()))
            .GroupBy(part => part.Treatment.LegacyId ?? part.Treatment.RecordId?.ToString(), StringComparer.Ordinal)
            .Where(same => same.Key is not null)
            .Select(same => new Outgoing(
                same.Key!, Together([.. same.OrderBy(part => Precedence(part.Rows[0]))]), [.. same.SelectMany(part => part.Rows)], [])),
    ];

    private static int Precedence(Row row)
    {
        for (var at = 0; at < LegacyTreatmentTables.ByServedPrecedence.Count; at++)
        {
            if (LegacyTreatmentTables.ByServedPrecedence[at].Model == row.Model)
                return at;
        }

        return int.MaxValue;
    }

    /// <summary>
    /// The first treatment, with the dose of each other one it lacks. A bolus and carbs with different times go as the
    /// two documents write-back splits a meal with a <see cref="Treatment.PreBolus"/> into.
    /// </summary>
    private static Treatment Together(IReadOnlyList<(Treatment Treatment, List<Row> Rows)> same)
    {
        if (same.Count == 1)
            return same[0].Treatment;

        var whole = same[0].Treatment.ShallowCopy();
        foreach (var (other, _) in same.Skip(1).Where(part => part.Rows.Any(r => r.Model == typeof(CarbIntake)) && whole.Carbs is null))
        {
            whole.Carbs = other.Carbs;
            whole.Fat ??= other.Fat;
            whole.Protein ??= other.Protein;
            whole.FoodType ??= other.FoodType;
            whole.AbsorptionTime ??= other.AbsorptionTime;
            whole.CarbTime ??= other.CarbTime;
            whole.Notes ??= other.Notes;
            if (!PreBolusSplit.IsMealEventType(whole.EventType))
                whole.EventType = TreatmentTypes.MealBolus;
            whole.PreBolus = other.Mills == whole.Mills ? null : (other.Mills - whole.Mills) / 60_000.0;
        }

        return whole;
    }

    /// <summary>
    /// <paramref name="outgoing"/> with each meal whose carbs have a document another client created as its bolus alone,
    /// and as those carbs when the action wrote them. Any other meal absorbs the document its carbs had.
    /// </summary>
    private static async Task<List<Outgoing>> ApartAsync(
        ITreatmentUpstream to, List<Outgoing> outgoing, V4TreatmentChanges changes, CancellationToken ct)
    {
        var result = new List<Outgoing>();
        foreach (var item in outgoing)
        {
            if (item.Rows.FirstOrDefault(r => r.Model == typeof(CarbIntake) && r.Key != item.Key) is not { } carbs
                || item.Rows.FirstOrDefault(r => r.Model == typeof(Bolus)) is not { } bolus)
            {
                result.Add(item);
                continue;
            }

            var apart = !changes.Created.ContainsKey(carbs.Id)
                && (DataSources.IsNightscoutConnector(carbs.DataSource) || await to.HoldsAnothersAsync(carbs.Key, ct));
            if (!apart)
            {
                if (!changes.Created.ContainsKey(carbs.Id))
                    item.Absorbs.Add(carbs.Key);
                result.Add(item);
                continue;
            }

            result.Add(item with { Treatment = HalfOf(item.Treatment, bolus), Rows = [.. item.Rows.Where(r => r != carbs)] });
            if (changes.Written.ContainsKey(carbs.Id))
                result.Add(new Outgoing(carbs.Key, HalfOf(item.Treatment, carbs), [carbs], []));
        }

        return result;

        Treatment HalfOf(Treatment meal, Row half)
        {
            var treatment = LegacyTreatmentTables.AssembleWritten(
                [(IV4Record)half.Record, .. outgoing.SelectMany(o => o.Rows).Select(r => r.Record).OfType<Note>()])[0];
            treatment.SrvCreated = meal.SrvCreated;
            treatment.SrvModified = meal.SrvModified;
            if (half.Model == typeof(CarbIntake))
            {
                treatment.FoodType = meal.FoodType;
                treatment.Fat = meal.Fat;
                treatment.Protein = meal.Protein;
            }

            return treatment;
        }
    }

    /// <summary>
    /// Has what is left of a meal absorb the document of its deleted half, and leaves out carbs the action did not
    /// touch, whose own document says what they are.
    /// </summary>
    /// <returns>The deleted rows whose documents nothing takes the place of.</returns>
    private async Task<IReadOnlyList<Row>> AbsorbDeletedAsync(List<Outgoing> outgoing, V4TreatmentChanges changes, CancellationToken ct)
    {
        outgoing.RemoveAll(o =>
            o.Rows is [{ } only] && only.Model == typeof(CarbIntake) && DataSources.IsNightscoutConnector(only.DataSource)
            && !changes.Written.ContainsKey(only.Id) && changes.Deleted.Values.All(r => r.Key != o.Key));

        var gone = changes.Deleted.Values
            .Where(r => !DataSources.IsNightscoutConnector(r.DataSource) && outgoing.All(o => o.Key != r.Key))
            .ToList();
        var sent = await sentRecords.GetSentDeletedRowsAsync([.. gone.Select(r => r.Id)], ct);
        var absorbedByNone = new List<Row>();
        foreach (var row in gone.Where(r => sent.Contains(r.Id)))
        {
            if (row.CorrelationId is { } group && outgoing.FirstOrDefault(o => o.Rows.Any(r => r.CorrelationId == group)) is { } left)
                left.Absorbs.Add(row.Key);
            else
                absorbedByNone.Add(row);
        }

        return absorbedByNone;
    }

    /// <summary>
    /// The rows written, and the live rows that shared a treatment with one written or deleted: the bolus and carbs of
    /// its group, and what is stored under its legacy id.
    /// </summary>
    private async Task<IReadOnlyList<Row>> WithSiblingsAsync(V4TreatmentChanges changes, CancellationToken ct)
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

        List<string> legacyIds = [.. rows.Values.Concat(touched).Select(r => r.LegacyId).OfType<string>().Distinct(StringComparer.Ordinal)];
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
