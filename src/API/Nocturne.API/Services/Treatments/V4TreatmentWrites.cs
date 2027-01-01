using System.Collections.Concurrent;
using Nocturne.API.Attributes;
using Nocturne.API.Services.Realtime;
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
/// person or an app. Nothing is kept outside an action, so no connector's publish is sent, but for a change of a record
/// that upstream holds already (<see cref="V4TreatmentChanges.OnlySent"/>). A device event Nocturne inferred stays here,
/// as does a profile switch recorded through V4, which v1 and v3 do not serve either.
/// <para>
/// A meal is one document, under its bolus's key. Carbs sent before their bolus was hold a document of their own,
/// which the meal's absorbs, as what is left of a meal absorbs the document of a half that was deleted. Carbs whose
/// document another client created keep it, and the bolus goes without them. A calculation or an extended bolus sent while it was served
/// apart held one too, which its dose's absorbs. Records under one legacy id share the
/// document of that id, so it carries the dose of each, also when they are served as treatments of their own or one
/// of them joined another meal.
/// </para>
/// <para>
/// The half of a meal that is a connector's own (<see cref="IWriteBackSentRecords.GetConnectorsOwnRowsAsync"/>) stays
/// here, whoever gave the other: the meal goes as the half a person or an app added. Once a connector's half went
/// upstream, because someone changed it, it stays in its document.
/// </para>
/// <para>
/// A write of <see cref="TreatmentService"/> does not wait for the gate. What another write changes during the send
/// (<see cref="OverlappingWrites"/>) is sent again, and a record a person deleted then goes as one the action deleted.
/// </para>
/// </remarks>
internal sealed class V4TreatmentWrites(
    ITreatmentStore store,
    LegacyTreatmentRepositories repositories,
    IWriteBackSentRecords sentRecords,
    ITenantAccessor tenant,
    ITreatmentUpstream? upstream = null,
    OverlappingWrites? overlapping = null)
{
    /// <summary>
    /// Held from the read of what was written until it is sent, one action at a time per tenant: the last send is then
    /// of a read made after every write before it. In-process, so two API processes can still cross.
    /// </summary>
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();

    /// <summary>
    /// The V4 actions that are to send what they wrote, from their first write until they have the gate, each with its
    /// tenant. Each reads and sends it then, so a send under way that finds such a row changed leaves it to them. One
    /// that sends only what upstream holds (<see cref="V4TreatmentChanges.OnlySent"/>) may leave a row out, so it is not here.
    /// </summary>
    private static readonly ConcurrentDictionary<V4TreatmentChanges, Guid> Waiting = new(ReferenceEqualityComparer.Instance);

    /// <summary>A treatment to send, with the rows it carries the content of and the keys of the documents it takes the place of.</summary>
    private sealed record Part(Treatment Treatment, IReadOnlyList<Row> Rows, params SentDocument[] Absorbs)
    {
        public string? Key => Treatment.LegacyId ?? Treatment.RecordId?.ToString();
    }

    /// <summary>
    /// A document to write, which upstream finds by <paramref name="Key"/>. It carries the content of
    /// <paramref name="Rows"/> and takes the place of the documents <paramref name="Absorbs"/> names.
    /// </summary>
    private sealed record Outgoing(string Key, Treatment Treatment, IReadOnlyList<Row> Rows, HashSet<SentDocument> Absorbs);

    /// <summary>The document write-back itself created under <paramref name="key"/>.</summary>
    private static SentDocument OwnDocument(string key) => new(key, IsNocturnes: true);

    /// <summary>
    /// Says that <paramref name="action"/> sends what it writes. It is told before any other write can find a row the action
    /// changed (<see cref="RecordChangeStage.HandOff"/>), and <see cref="NoLonger"/> once it has sent it or cannot: until
    /// then nothing else sends such a row again.
    /// </summary>
    public static void Expect(V4TreatmentChanges action, Guid tenantId) => Waiting[action] = tenantId;

    /// <summary>Ends <see cref="Expect"/>, however the send went.</summary>
    public static void NoLonger(V4TreatmentChanges action) => Waiting.TryRemove(action, out _);

    /// <summary>Sends what was kept.</summary>
    public async Task SendAsync(V4TreatmentChanges changes)
    {
        if (upstream is null)
            return;

        // Upstream accepted none of these, so a connector that links many foods does not wait for the gate, which a slow
        // upstream holds. A first send of one that is still on its way can leave the old food there.
        if (changes.OnlySent && !changes.CarbsWithFoods.IsEmpty)
        {
            foreach (var own in await sentRecords.GetConnectorsOwnRowsAsync([.. changes.CarbsWithFoods.Keys], CancellationToken.None))
                changes.CarbsWithFoods.TryRemove(own, out _);
            if (changes.IsEmpty)
                return;
        }

        // A connector changes many records upstream has none of, such as the temp basal that runs. A send of one under way
        // is told first: it either finds the change, or has been accepted by the time this looks.
        if (changes is { OnlySent: true, Written.IsEmpty: false, Deleted.IsEmpty: true })
        {
            if (!await upstream.IsReadyAsync(CancellationToken.None))
                return;
            overlapping?.Note([.. changes.Written.Keys]);
            await TakeSentCopiesAsync(changes, CancellationToken.None);
            var sent = await sentRecords.GetSentRowsAsync([.. changes.Written.Keys], CancellationToken.None);
            foreach (var id in changes.Written.Keys.Where(id => !sent.Contains(id) && !changes.Stayed.ContainsKey(id)))
                changes.Written.TryRemove(id, out _);
            if (changes.IsEmpty)
                return;
        }

        // Nearly every upload finds none, so it does not wait for the gate.
        if (changes.SentAgain.Count > 0)
        {
            if (!await upstream.IsReadyAsync(CancellationToken.None))
                return;
            await TakeLeftOutAsync(changes, CancellationToken.None);
            if (changes.IsEmpty)
                return;
        }

        var gate = Gates.GetOrAdd(tenant.TenantId, _ => new SemaphoreSlim(1, 1));
        if (changes is { Touched: null, OnlySent: false })
            Waiting[changes] = tenant.TenantId;
        await gate.WaitAsync();
        Waiting.TryRemove(changes, out _);
        try
        {
            if (await upstream.IsReadyAsync(CancellationToken.None))
                await SendSettledAsync(upstream, changes, CancellationToken.None);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task SendSettledAsync(ITreatmentUpstream to, V4TreatmentChanges changes, CancellationToken ct)
    {
        // A repository notes no record that only moved to another meal. A v1 or v3 write has noted its rows itself.
        if (changes.Touched is null)
            overlapping?.Note([.. changes.Written.Keys]);
        overlapping?.NoteUpstreamDelete([.. changes.Deleted.Keys]);
        if (changes.AreTakenBack)
            await TakeStillReportedAsync(changes, ct);
        var since = overlapping?.Begin() ?? 0;
        var began = since;
        var stay = new Dictionary<SentDocument, IReadOnlyList<Row>>();
        var sent = new Dictionary<Guid, Outgoing>();
        IReadOnlyCollection<Guid> moved = [];
        int storedAgain;
        do
        {
            storedAgain = changes.StoredAgain.Count;
            List<DeletedDocument> gone = [];
            foreach (var id in moved)
            {
                // What is left of a document goes again, whoever took the rest out of it.
                foreach (var row in sent[id].Rows)
                    changes.Written.TryAdd(row.Id, row);
                var documents = await sentRecords.GetDeletedDocumentsAsync([id], ct: ct);
                if (documents.Count > 0)
                    changes.Deleted[id] = sent[id].Rows.First(row => row.Id == id);
                gone.AddRange(documents);
            }

            foreach (var document in gone)
                stay.Remove(document.Document);
            foreach (var original in overlapping?.OriginalsThatStay(gone, began) ?? [])
                stay[original] = [.. gone.Where(document => document.Document == original).SelectMany(document => sent[document.Row].Rows)];

            foreach (var document in await SendKeptAsync(to, changes, stay, ct))
            {
                foreach (var row in document.Rows)
                    sent[row.Id] = document;
            }

            // What was created is there now.
            changes.Created.Clear();
            moved = await NotLeftToAWaitingActionAsync(overlapping?.TakeMoved(sent.Keys, ref since) ?? [], sent, ct);
        } while (moved.Count > 0 || changes.StoredAgain.Count > storedAgain);
    }

    /// <summary>
    /// <paramref name="moved"/> without the rows a waiting action sends itself: those it deleted, and those it wrote that
    /// are still served. It drops one that a third write deleted since, so that one is not left to it.
    /// </summary>
    private async Task<IReadOnlyCollection<Guid>> NotLeftToAWaitingActionAsync(
        IReadOnlyCollection<Guid> moved, IReadOnlyDictionary<Guid, Outgoing> sent, CancellationToken ct)
    {
        var waiting = Waiting.Where(action => action.Value == tenant.TenantId).Select(action => action.Key).ToList();
        var own = moved.Where(id => !waiting.Any(action => action.Deleted.ContainsKey(id))).ToList();
        List<Row> written = [.. own.Where(id => waiting.Any(action => action.Written.ContainsKey(id))).Select(id => sent[id].Rows.First(row => row.Id == id))];
        var served = await ServedAsync(written, ct);
        var left = written.Zip(served).Where(row => row.Second is not null).Select(row => row.First.Id).ToHashSet();
        return [.. own.Where(id => !left.Contains(id))];
    }

    /// <param name="to">Where it is sent.</param>
    /// <param name="changes">What was kept.</param>
    /// <param name="stay">
    /// The originals a delete by another write leaves upstream, each with the rows it was sent with. A document of one of
    /// those that is live still takes its place, since the row would count twice.
    /// </param>
    /// <param name="ct">Cancels the operation.</param>
    /// <returns>The documents sent.</returns>
    private async Task<List<Outgoing>> SendKeptAsync(
        ITreatmentUpstream to, V4TreatmentChanges changes, IReadOnlyDictionary<SentDocument, IReadOnlyList<Row>> stay, CancellationToken ct)
    {
        await ReadAgainAsync(changes, ct);
        await TakeSentCopiesAsync(changes, ct);
        // An app can have sent again since what it had taken back, and the document is that record's then.
        var sentAgain = (await StoredUnderAsync([.. changes.Stayed.Values.SelectMany(stayed => stayed).Select(d => d.Id).Distinct()], ct))
            .Select(row => row.Key).ToHashSet();
        if (changes.OnlySent)
        {
            var sent = await sentRecords.GetSentRowsAsync([.. changes.Written.Keys], ct);
            foreach (var id in changes.Written.Keys.Where(id => !sent.Contains(id) && !changes.StoredAgain.ContainsKey(id) && StayedFor(id).All(stayed => sentAgain.Contains(stayed.Id))))
                changes.Written.TryRemove(id, out _);
            Guid[] deleted = [.. changes.Deleted.Keys];
            var sentDeleted = (await sentRecords.GetSentDeletedRowsAsync(deleted, ct))
                .Union((await sentRecords.GetDeletedDocumentsAsync(deleted, ct: ct)).Select(d => d.Row)).ToHashSet();
            foreach (var id in changes.Deleted.Keys.Where(id => !sentDeleted.Contains(id)))
                changes.Deleted.TryRemove(id, out _);
            if (changes.Written.IsEmpty && changes.Deleted.IsEmpty)
                return [];
        }

        var rows = await WithSiblingsAsync(changes, ct);
        KeepTouched(rows, changes);
        (rows, var behind) = await AsShownAsync(rows, changes, ct);
        var connectors = (await sentRecords.GetConnectorsOwnRowsAsync([.. rows.Select(r => r.Id)], ct))
            .Where(id => !changes.Written.ContainsKey(id)).Union(changes.HeldElsewhere.Keys).ToHashSet();
        var served = await WithHiddenMealsAsync(to, rows, await ServedAsync(rows, ct), behind.Keys.ToHashSet(), changes, ct);
        var hidden = rows.Where((row, at) => served[at] is null && IsMainDose(row)).Select(row => row.Id).ToHashSet();
        var whole = Parts(rows, served);
        var (parts, unsure) = await ApartAsync(to, WithoutConnectorsHalves(whole, changes, connectors), changes, ct);
        var outgoing = await WithBesideAsync(await OnePerDocumentAsync(await ToWriteAsync(OnePerKey(parts), rows, changes, ct), changes, ct), ct);
        var notSent = await HeldByAnotherAloneAsync(outgoing, changes, ct);
        var partsTakenAway = changes.Deleted.Values.Where(IsExtended).ToList();
        List<Row> takenBack = changes.AreTakenBack ? [.. changes.Deleted.Values] : [];
        var kept = changes.AreTakenBack ? await KeepReportedAsync(rows, changes, ct) : [];
        var stillReported = takenBack
            .Where(r => !changes.Deleted.ContainsKey(r.Id) && !DataSources.IsNightscoutConnector(r.DataSource)).ToDictionary(r => r.Id);
        foreach (var document in outgoing)
        {
            document.Absorbs.UnionWith(document.Rows.SelectMany(r => StayedFor(r.Id))
                .Where(stayed => !sentAgain.Contains(stayed.Id) || document.Rows.Any(r => r.Key == stayed.Id)));
            // A calculation with a key of its own may have another app's document there. Kept as sent, it would have a
            // later send of its dose take the place of that document.
            document.Treatment.CarriedRows =
                [.. document.Rows.Where(r => r.Model != typeof(BolusCalculation) || r.Key == document.Key).Select(r => r.Id)];
            foreach (var row in document.Rows)
            {
                if (behind.GetValueOrDefault(row.Id) is not { Served: { } shown, IsEdited: var isEdited })
                    continue;
                var treatment = document.Treatment;
                treatment.Notes = First(shown.Notes, treatment.Notes);
                if (row.Model == typeof(CarbIntake))
                {
                    treatment.FoodType = First(shown.FoodType, treatment.FoodType);
                    treatment.Fat = First(shown.Fat, treatment.Fat);
                    treatment.Protein = First(shown.Protein, treatment.Protein);
                }

                // What the connector itself says of the dose gives way to what came with the copy.
                T? First<T>(T? ofShown, T? own) => isEdited ? ofShown ?? own : own ?? ofShown;
            }

            document.Treatment.GoesUnderItsId = document.Rows.Any(r => changes.OnItsOwnDocument.ContainsKey(r.Id));
            document.Treatment.IsHalfOfItsId =
                rows.Any(r => (connectors.Contains(r.Id) || hidden.Contains(r.Id)) && r.Key == document.Key && document.Rows.All(carried => carried.Id != r.Id));
        }
        foreach (var document in outgoing.Concat(kept).Where(o => !o.Rows.Any(IsExtended)))
            document.Treatment.ExtendedPartIsTakenAway = partsTakenAway.Any(part => document.Rows.Any(r => IsLeftOf(part, r)));
        // First, since the carbs still in one that upstream refused would count twice beside a document of their own.
        foreach (var document in kept)
        {
            if (await to.AbsorbAsync(document.Treatment, [], ct))
                continue;
            outgoing.RemoveAll(o => o.Rows.Any(r => IsLeftOf(document.Rows[0], r)));
            break;
        }

        // Of a record another source still reports, only what it had left behind goes. Its own document stays, also when what
        // was stored beside it under the same key is reported by none.
        List<(Row Row, SentDocument Document)> absorbedByNone =
        [
            .. await AbsorbDeletedAsync(outgoing, rows, connectors, unsure, changes, stay, ct),
            .. (await sentRecords.GetDeletedDocumentsAsync(stillReported.Keys, ct: ct))
                .Where(gone => !gone.HeldLive && takenBack.All(r => r.Key != gone.Document.Id)).Select(gone => (stillReported[gone.Row], gone.Document)),
        ];

        // First, since up to 15.0.6 the POST of what is left of a dose upserts onto a document of the same time and event
        // type, which would then be deleted with it.
        foreach (var (row, document) in absorbedByNone.DistinctBy(gone => gone.Document))
        {
            await to.DeleteUpstreamAsync(
                new Treatment { LegacyId = document.Id, RecordId = row.Id, Mills = row.Mills, DataSource = row.DataSource }, [document], ct);
        }

        // A v1 or v3 write can store new rows for a treatment upstream holds as another kind, so it looks for the document.
        var created = changes.Touched is not null
            ? []
            : outgoing.Where(o => o.Absorbs.Count == 0 && o.Rows.All(r => changes.Created.ContainsKey(r.Id) || notSent.Contains(r.Id))
                && o.Rows.Any(r => changes.Created.ContainsKey(r.Id))).ToList();
        if (created.Count > 0)
            await to.OnCreatedAsync([.. created.Select(o => o.Treatment)], ct);
        // The records sent again first, for which their documents move away from what they had held. A hidden meal last: it
        // takes the place of a document that stayed, which a copy of its dose without one would make again.
        foreach (var update in outgoing.Except(created)
                     .OrderBy(o => changes.SentAgain.Contains(o.Key, StringComparer.OrdinalIgnoreCase) ? 0 : o.Treatment.GoesUnderItsId ? 2 : 1))
            await to.AbsorbAsync(update.Treatment, update.Absorbs, ct);

        await KeepStoredAgainAsync(
            changes, rows, [.. outgoing.SelectMany(o => o.Absorbs).Concat(absorbedByNone.Select(gone => gone.Document)).Select(d => d.Id).Distinct()], ct);
        return outgoing;

        IReadOnlyList<SentDocument> StayedFor(Guid id) => changes.Stayed.GetValueOrDefault(id) ?? [];
    }

    /// <summary>
    /// The boluses beside new carbs that were not sent, since another app's document holds them: the meal is as new to
    /// upstream as its carbs are.
    /// </summary>
    private async Task<HashSet<Guid>> HeldByAnotherAloneAsync(List<Outgoing> outgoing, V4TreatmentChanges changes, CancellationToken ct)
    {
        Guid[] boluses = [.. outgoing.Where(o => o.Rows.Any(r => changes.Created.ContainsKey(r.Id)))
            .SelectMany(o => o.Rows).Where(r => r.Model == typeof(Bolus) && !changes.Created.ContainsKey(r.Id)).Select(r => r.Id)];
        var notSent = boluses.Except(await sentRecords.GetSentRowsAsync(boluses, ct)).ToHashSet();
        foreach (var bolus in notSent.ToList())
        {
            if (await sentRecords.GetHeldCopyKeyAsync(bolus, ct) is null)
                notSent.Remove(bolus);
        }

        return notSent;
    }

    /// <summary>
    /// Notes the rows that hold one of <paramref name="removed"/>, the keys of the documents taken out of upstream, and that
    /// were not among <paramref name="read"/>: an app sent the record again meanwhile, and the removal may have taken its new
    /// document.
    /// </summary>
    private async Task KeepStoredAgainAsync(
        V4TreatmentChanges changes, IReadOnlyList<Row> read, IReadOnlyCollection<string> removed, CancellationToken ct)
    {
        var known = read.Select(row => row.Id).ToHashSet();
        foreach (var row in (await StoredUnderAsync(removed, ct)).Where(row => !known.Contains(row.Id) && changes.StoredAgain.TryAdd(row.Id, 0)))
            changes.Written[row.Id] = row;
    }

    /// <summary>The live rows that hold one of <paramref name="keys"/> as their legacy id.</summary>
    private async Task<IReadOnlyList<Row>> StoredUnderAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var stored = new List<Row>();
        if (keys.Count == 0)
            return stored;

        foreach (var table in LegacyTreatmentTables.ByServedPrecedence)
            stored.AddRange((await table.Records.GetByLegacyIdsAsync(repositories, keys, ct)).Select(V4TreatmentChanges.RowOf).OfType<Row>());
        stored.AddRange(await SpansUnderAsync([.. keys.Where(key => stored.All(row => row.Key != key))], ct));
        return stored;
    }

    /// <summary>The live records among <paramref name="ids"/>.</summary>
    private async Task<IReadOnlyList<Row>> StoredAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var stored = new List<Row>();
        if (ids.Count == 0)
            return stored;

        foreach (var table in LegacyTreatmentTables.ByServedPrecedence)
            stored.AddRange((await table.Records.GetByIdsAsync(repositories, ids, ct)).Select(V4TreatmentChanges.RowOf).OfType<Row>());
        return stored;
    }

    /// <summary>
    /// Takes as written what a record sent again (<see cref="V4TreatmentChanges.SentAgain"/>) leaves out of its document:
    /// each copy whose dose no other document holds, and of one whose dose that of the record or of another copy holds the
    /// rest of its meal.
    /// </summary>
    private async Task TakeLeftOutAsync(V4TreatmentChanges changes, CancellationToken ct)
    {
        var copies = (await sentRecords.GetCopiesOfTakenBackAsync(changes.SentAgain, ct)).ToList();
        // What upstream never held stays out of it, as a connector's own record does.
        copies.RemoveAll(copy => copy.HeldIn == CopyHeldIn.ItsOwn || (!copy.IsSentAgain && !copy.HadDocument));
        if (copies.TrueForAll(copy => copy.IsSentAgain))
            return;

        // The record itself goes again as an edit: up to 15.0.6 its document is found as one, and refuses a create, where
        // it was moved for what it had held.
        foreach (var row in await StoredUnderAsync([.. copies.Select(copy => copy.Key).Distinct()], ct))
            changes.Written[row.Id] = row;

        var held = copies.Where(copy => copy.IsSentAgain || copy.HeldIn == CopyHeldIn.AnotherCopys).Select(copy => copy.Row).ToHashSet();
        var rows = await StoredAsync([.. copies.Where(copy => !copy.IsSentAgain).Select(copy => copy.Row).Distinct()], ct);
        foreach (var row in rows.Where(row => !held.Contains(row.Id)))
            changes.Written[row.Id] = row;
        foreach (var row in rows.Where(row => held.Contains(row.Id)))
            changes.HeldElsewhere[row.Id] = 0;

        List<Guid> meals = [.. rows.Where(row => held.Contains(row.Id)).Select(row => row.CorrelationId).OfType<Guid>().Distinct()];
        if (meals.Count == 0)
            return;

        IEnumerable<IV4Record> halves =
        [
            .. await repositories.Boluses.GetByCorrelationIdsAsync(meals, ct),
            .. await repositories.CarbIntakes.GetByCorrelationIdsAsync(meals, ct),
            .. await repositories.TempBasals.GetExtendedBolusesByCorrelationIdsAsync(meals, ct),
        ];
        var rest = halves.Select(V4TreatmentChanges.RowOf).OfType<Row>().Where(half => !held.Contains(half.Id)).ToList();
        var own = await sentRecords.GetConnectorsOwnRowsAsync([.. rest.Select(half => half.Id)], ct);
        foreach (var half in rest.Where(half => !own.Contains(half.Id)))
            changes.Written[half.Id] = half;
    }

    /// <summary>
    /// Takes as written each row that still reports a dose of a meal taken back, when the meal had gone onto the document
    /// that had stayed for that row: nothing else takes the rest of the meal out of it. A row that has a document of its own
    /// takes the place of that one (<see cref="IWriteBackSentRecords.GetStayedDocumentsAsync"/>).
    /// </summary>
    private async Task TakeStillReportedAsync(V4TreatmentChanges changes, CancellationToken ct)
    {
        var halves = changes.Deleted.Values.Where(IsHalf).ToList();
        if (halves.DistinctBy(half => half.Model).Count() < 2)
            return;

        var copies = (await sentRecords.GetCopiesOfTakenBackAsync([.. halves.Select(half => half.Key).Distinct()], ct))
            .ToLookup(copy => copy.Of);
        List<Guid> reports =
        [
            .. halves.Where(half => halves.Any(other => other.Model != half.Model && IsLeftOf(half, other) && !HasToStayThere(other)))
                .SelectMany(half => copies[half.Id]).Select(copy => copy.Row).Distinct(),
        ];
        var stayed = await sentRecords.GetStayedDocumentsAsync(reports, ct);
        foreach (var row in await StoredAsync(reports, ct))
        {
            if (!stayed.ContainsKey(row.Id) && await sentRecords.GetHeldCopyKeyAsync(row.Id, ct) is null)
                continue;

            changes.Written[row.Id] = row;
            changes.StillReported[row.Id] = 0;
        }

        // Still reported too, by a copy that no document of its own holds.
        bool HasToStayThere(Row half) => copies[half.Id].Any(copy => copy.HeldIn != CopyHeldIn.ItsOwn);
    }

    private static bool IsHalf(Row row) => row.Model == typeof(Bolus) || row.Model == typeof(CarbIntake) || IsExtended(row);

    /// <summary>The live state spans that hold one of <paramref name="keys"/>, which no record holds, as their legacy id.</summary>
    private async Task<IReadOnlyList<Row>> SpansUnderAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var spans = new List<Row>();
        foreach (var key in keys)
        {
            if (await store.GetByIdAsync(key, ct) is { RecordId: { } id, LegacyId: { } legacyId } span && legacyId == key)
                spans.Add(new Row(typeof(StateSpan), id, span.Mills, key, key, null, span.DataSource, span));
        }

        return spans;
    }

    /// <summary>
    /// Takes the meal halves the action wrote as they are stored now: another action may have written them since, and
    /// its send may have come first.
    /// </summary>
    private async Task ReadAgainAsync(V4TreatmentChanges changes, CancellationToken ct)
    {
        foreach (var id in changes.Deleted.Keys)
            changes.Written.TryRemove(id, out _);

        await AgainAsync(typeof(Bolus), [], repositories.Boluses.GetByIdsAsync);
        await AgainAsync(typeof(CarbIntake), changes.CarbsWithFoods.Keys, repositories.CarbIntakes.GetByIdsAsync);
        if (!changes.EventsWithSites.IsEmpty)
        {
            foreach (var row in (await repositories.DeviceEvents.GetByIdsAsync([.. changes.EventsWithSites.Keys], ct)).Select(V4TreatmentChanges.RowOf).OfType<Row>())
                changes.Written[row.Id] = row;
        }

        async Task AgainAsync<T>(Type model, IEnumerable<Guid> more, Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlyList<T>>> read)
            where T : class, IV4Record
        {
            List<Guid> ids = [.. changes.Written.Values.Where(r => r.Model == model).Select(r => r.Id).Union(more)];
            if (ids.Count == 0)
                return;

            var stored = (await read(ids, ct)).ToDictionary(record => record.Id);
            foreach (var id in ids)
            {
                if (stored.TryGetValue(id, out var record) && V4TreatmentChanges.RowOf(record) is { } row)
                    changes.Written[id] = row;
                else
                    changes.Written.TryRemove(id, out _);
            }
        }
    }

    /// <summary>
    /// Takes as written the sent copies of each connector's record that was written, or that a connector took back: their
    /// documents hold the dose as that record gave it.
    /// </summary>
    private async Task TakeSentCopiesAsync(V4TreatmentChanges changes, CancellationToken ct)
    {
        var written = changes.Written.Values.Where(row => IsMainDose(row) && V4TreatmentChanges.IsOfAConnector(row.DataSource)).Select(row => row.Id).ToHashSet();
        var copies = (await sentRecords.GetCopiesBehindConnectorsAsync(written, ct: ct))
            .Where(copy => copy.IsSent && written.Contains(copy.Shown)).Select(copy => copy.Copy).ToHashSet();
        if (changes is { OnlySent: true, AreTakenBack: true })
        {
            var takenBack = (await sentRecords.GetCopiesOfTakenBackAsync([.. changes.Deleted.Values.Where(IsMainDose).Select(row => row.Key).Distinct()], ct))
                .Where(copy => copy.HeldIn != CopyHeldIn.AnotherCopys && changes.Deleted.ContainsKey(copy.Of)).ToList();
            var sent = await sentRecords.GetRowsWithASentCopyAsync([.. takenBack.Select(copy => copy.Row).Distinct()], ct);
            var stored = (await StoredAsync(sent, ct)).ToDictionary(row => row.Id);
            copies.UnionWith(takenBack
                .Where(copy => stored.TryGetValue(copy.Row, out var row) && GaveAnother(changes.Deleted[copy.Of].Record, row.Record))
                .Select(copy => copy.Row));
        }

        foreach (var row in await StoredAsync(copies, ct))
            changes.Written[row.Id] = row;

        // The document of a copy that says the same is right as it is, and can have been changed upstream.
        static bool GaveAnother(object gone, object left) =>
            gone is IPersonEditable { EditedFields.Length: > 0 } || (gone, left) switch
            {
                (Bolus was, Bolus now) => was.Insulin != now.Insulin,
                (CarbIntake was, CarbIntake now) => was.Carbs != now.Carbs,
                _ => false,
            };
    }

    private static bool IsMainDose(Row row) => row.Model == typeof(Bolus) || row.Model == typeof(CarbIntake);

    /// <param name="Served">The treatment reads show in place of a hidden dose.</param>
    /// <param name="IsEdited">Whether a person changed the connector's record it is served from.</param>
    private sealed record ShownDose(Treatment? Served, bool IsEdited);

    /// <summary>
    /// <paramref name="rows"/> with each dose that reads hide behind a connector's as they show it, since that is the dose
    /// its document is to hold. The connector's, which then goes in no other, and what is stored under its id are noted as
    /// <see cref="V4TreatmentChanges.HeldElsewhere"/> once the copy was sent.
    /// </summary>
    /// <returns>The rows, and by the id of each hidden one the treatment reads show in its place.</returns>
    private async Task<(IReadOnlyList<Row> Rows, IReadOnlyDictionary<Guid, ShownDose> Behind)> AsShownAsync(
        IReadOnlyList<Row> rows, V4TreatmentChanges changes, CancellationToken ct)
    {
        var copies = await sentRecords.GetCopiesBehindConnectorsAsync(
            [.. rows.Where(IsMainDose).Select(row => row.Id)], ct: ct);
        if (copies.Count == 0)
            return (rows, new Dictionary<Guid, ShownDose>());

        var sent = copies.Where(copy => copy.IsSent).Select(copy => copy.Shown).ToHashSet();
        var keys = rows.Where(row => sent.Contains(row.Id)).Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var held in rows.Where(row => sent.Contains(row.Id) || (!IsHalf(row) && keys.Contains(row.Key))))
        {
            changes.HeldElsewhere[held.Id] = 0;
            changes.Written.TryRemove(held.Id, out _);
        }

        var shown = await StoredAsync([.. copies.Select(copy => copy.Shown).Distinct()], ct);
        var untouched = await sentRecords.GetConnectorsOwnRowsAsync([.. shown.Select(row => row.Id)], ct);
        var behind = shown.Zip(await ServedAsync(shown, ct))
            .Join(copies, dose => dose.First.Id, copy => copy.Shown, (dose, copy) => (copy.Copy, Dose: dose.First, Served: dose.Second))
            .ToDictionary(copy => copy.Copy);
        return (
            [.. rows.Select(row => behind.TryGetValue(row.Id, out var other) ? As(row, other.Dose) : row)],
            behind.ToDictionary(copy => copy.Key, copy => new ShownDose(copy.Value.Served, !untouched.Contains(copy.Value.Dose.Id))));

        static Row As(Row row, Row shown)
        {
            var record = ((V4RecordBase)row.Record).InGroup(row.CorrelationId);
            switch (record, shown.Record)
            {
                case (Bolus bolus, Bolus other):
                    (bolus.Insulin, bolus.Programmed, bolus.Unabsorbed) = (other.Insulin, other.Programmed, other.Unabsorbed);
                    (bolus.Duration, bolus.InsulinType) = (other.Duration ?? bolus.Duration, other.InsulinType ?? bolus.InsulinType);
                    break;
                case (CarbIntake carbs, CarbIntake other):
                    carbs.Carbs = other.Carbs;
                    (carbs.AbsorptionTime, carbs.CarbTime) = (other.AbsorptionTime ?? carbs.AbsorptionTime, other.CarbTime ?? carbs.CarbTime);
                    (carbs.FatGrams, carbs.ProteinGrams) = (other.FatGrams ?? carbs.FatGrams, other.ProteinGrams ?? carbs.ProteinGrams);
                    break;
                default:
                    return row;
            }

            // Two reports of one dose are some seconds apart, and those would take the halves of its meal apart.
            if ((shown.Record as V4RecordBase)!.Timestamp is var at && (at - record.Timestamp).Duration() > DuplicateMatchingWindow.Width)
                record.Timestamp = at;
            return V4TreatmentChanges.RowOf(record) ?? row;
        }
    }

    /// <summary>
    /// Takes the rows of its meals whose dose or time a v1 or v3 write gave as written. The row that names a meal is
    /// written too, since the edit may be of its note or its other fields, but not a connector's, nor one another app's
    /// document holds when the edit was of the other half.
    /// </summary>
    private static void KeepTouched(IReadOnlyList<Row> rows, V4TreatmentChanges changes)
    {
        if (changes.Touched is not { } touched)
            return;

        var groups = rows.Where(row => touched.Contains(row.Id)).Concat(changes.Deleted.Values)
            .Select(row => row.CorrelationId).OfType<Guid>().ToHashSet();
        foreach (var row in rows)
        {
            if (touched.Contains(row.Id) || changes.StillReported.ContainsKey(row.Id))
                changes.Written[row.Id] = row;
            else if (V4TreatmentChanges.IsOfAConnector(row.DataSource)
                || (DataSources.IsNightscoutConnector(row.DataSource) && row.CorrelationId is { } group && groups.Contains(group)))
                changes.Written.TryRemove(row.Id, out _);
        }
    }

    /// <summary>
    /// <paramref name="parts"/> with each meal of which a half or the extended part is among <paramref name="connectors"/> as
    /// the rest alone, and without those of which nothing else is left and nothing was written.
    /// </summary>
    private static List<Part> WithoutConnectorsHalves(List<Part> parts, V4TreatmentChanges changes, IReadOnlySet<Guid> connectors)
    {
        return
        [
            .. parts.Where(part => part.Rows.Any(row => changes.Written.ContainsKey(row.Id) || !connectors.Contains(row.Id)))
                .Select(WithoutConnectorsHalf),
        ];

        Part WithoutConnectorsHalf(Part part)
        {
            var doses = part.Rows.Where(row => row.Model == typeof(Bolus) || row.Model == typeof(CarbIntake) || IsExtended(row)).ToList();
            var added = doses.Where(row => !connectors.Contains(row.Id)).ToList();
            if (added.Count == 0 || added.DistinctBy(row => row.Model).Count() < added.Count
                || doses.GroupBy(row => row.Model).All(kind => kind.Any(added.Contains)))
                return part;

            var alone = ServedOf(part, added, parts.SelectMany(p => p.Rows).Where(row => !connectors.Contains(row.Id)));
            return new Part(alone, [.. part.Rows.Where(row => !connectors.Contains(row.Id))]);
        }
    }

    private static bool IsExtended(Row row) => row.Record is TempBasal { ExtendedBolusRate: not null };

    /// <summary>
    /// The <paramref name="rows"/> of the meal <paramref name="whole"/> as they are served without its others, with what
    /// is served as part of them among <paramref name="beside"/>: their note, and the calculation of a bolus.
    /// </summary>
    /// <remarks>
    /// An edit through v1 or v3 gives both halves the event type of the whole, which need not fit one alone. Up to
    /// Nightscout 15.0.6 an event type other than its document's gets an edit of another app's carbs refused.
    /// </remarks>
    private static Treatment ServedOf(Part whole, IReadOnlyList<Row> rows, IEnumerable<Row> beside)
    {
        static Treatment Alone(IEnumerable<Row> rows) => LegacyTreatmentTables.AssembleWritten(
            [.. rows.Select(r => r.Record).OfType<IV4Record>().DistinctBy(r => r.Id)])[0];

        var halves = rows.Where(r => r.Model == typeof(Bolus) || r.Model == typeof(CarbIntake)).ToList();
        var ofBolus = halves.Any(r => r.Model == typeof(Bolus));
        var treatment = Alone(rows.Concat(beside.Where(r => r.Record is Note || (r.Record is BolusCalculation && ofBolus))));
        treatment.SrvCreated = whole.Treatment.SrvCreated;
        treatment.SrvModified = whole.Treatment.SrvModified;
        if (halves is [var half] && !rows.Any(IsExtended)
            && whole.Rows.FirstOrDefault(r => r.Model == (ofBolus ? typeof(CarbIntake) : typeof(Bolus))) is { } other
            && Alone([other]).EventType == Alone([half]).EventType)
        {
            treatment.EventType = !ofBolus ? TreatmentTypes.CarbCorrection
                : treatment.EventType == TreatmentTypes.CarbCorrection ? TreatmentTypes.CorrectionBolus
                : treatment.EventType;
        }

        if (halves.Any(r => r.Model == typeof(CarbIntake)))
        {
            treatment.FoodType = whole.Treatment.FoodType;
            treatment.Fat = whole.Treatment.Fat;
            treatment.Protein = whole.Treatment.Protein;
        }

        return treatment;
    }

    private static List<Part> Parts(IReadOnlyList<Row> rows, IReadOnlyList<Treatment?> served) =>
    [
        .. rows.Zip(served)
            .Where(part => part.Second is not null)
            .GroupBy(part => part.Second!.Id, part => (Row: part.First, Treatment: part.Second!))
            .Select(parts => new Part(parts.First().Treatment, [.. parts.Select(p => p.Row).OrderBy(Precedence)]))
            .Where(part => part.Key is { Length: > 0 }),
    ];

    /// <summary>What each key's document carries.</summary>
    private static List<Outgoing> OnePerKey(IEnumerable<Part> parts) =>
    [
        .. parts.GroupBy(part => part.Key!, StringComparer.Ordinal).Select(same => new Outgoing(
            same.Key,
            Together([.. same.OrderBy(part => HoldsADose(part.Rows) ? 0 : 1).ThenBy(part => Precedence(part.Rows[0]))]),
            [.. same.SelectMany(part => part.Rows)],
            [.. same.SelectMany(part => part.Absorbs)])),
    ];

    /// <summary>
    /// <paramref name="outgoing"/> with each dose that goes onto another app's document of it
    /// (<see cref="IWriteBackSentRecords.GetHeldCopyKeyAsync"/>) in place of what else would be written there: that
    /// document is of the same dose, and the second write would take out what only the first holds.
    /// </summary>
    private async Task<List<Outgoing>> OnePerDocumentAsync(List<Outgoing> outgoing, V4TreatmentChanges changes, CancellationToken ct)
    {
        if (outgoing.Count < 2)
            return outgoing;

        var one = new List<Outgoing>(outgoing);
        foreach (var dose in outgoing)
        {
            if (dose.Rows.FirstOrDefault(row => row.Model == typeof(Bolus) && row.LegacyId == dose.Key) is not { } bolus
                || await sentRecords.GetHeldCopyKeyAsync(bolus.Id, ct) is not { } held
                || one.Find(other => other != dose && other.Key == held) is not { } same || !one.Contains(dose)
                || changes.OnItsOwnDocument.ContainsKey(bolus.Id))
                continue;

            one.Remove(same);
            one[one.IndexOf(dose)] = new Outgoing(
                dose.Key, Together([new Part(dose.Treatment, dose.Rows), new Part(same.Treatment, same.Rows)]),
                [.. dose.Rows.UnionBy(same.Rows, row => row.Id)], [.. dose.Absorbs, .. same.Absorbs]);
        }

        return one;
    }

    /// <summary>
    /// <paramref name="outgoing"/> with each document of a dose that was sent as a temp basal, an exercise or another event
    /// as that event (<see cref="ITreatmentStore.WithBesideAsync"/>).
    /// </summary>
    private async Task<List<Outgoing>> WithBesideAsync(List<Outgoing> outgoing, CancellationToken ct)
    {
        var whole = new List<Outgoing>(outgoing.Count);
        foreach (var document in outgoing)
        {
            whole.Add(document.Rows.Any(row => row.LegacyId == document.Key) && HoldsADose(document.Rows)
                ? document with { Treatment = await store.WithBesideAsync(document.Treatment, document.Key, ct) }
                : document);
        }

        return whole;
    }

    private static bool HoldsADose(IReadOnlyList<Row> rows) =>
        rows.Any(row => row.Model == typeof(Bolus) || row.Model == typeof(CarbIntake));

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
    /// two documents write-back splits a meal with a <see cref="Treatment.PreBolus"/> into, which it does up to a day.
    /// </summary>
    private static Treatment Together(IReadOnlyList<Part> same)
    {
        if (same.Count == 1)
            return same[0].Treatment;

        var whole = same[0].Treatment.ShallowCopy();
        foreach (var other in same.Skip(1).Where(part => part.Rows.Any(r => r.Model == typeof(CarbIntake)) && whole.Carbs is null).Select(part => part.Treatment))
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
    /// <paramref name="parts"/> with each treatment whose carbs or extended part keep a document of their own without
    /// them: one another client created, or one under a legacy id a record outside the treatment holds too. They are a part
    /// of their own when that document has to be written. Any other meal absorbs the document its carbs had, and one that
    /// upstream cannot say it of is not sent: its rows are the second answer.
    /// </summary>
    private static async Task<(List<Part> Parts, List<Row> Unsure)> ApartAsync(ITreatmentUpstream to, List<Part> parts, V4TreatmentChanges changes, CancellationToken ct)
    {
        var result = new List<Part>();
        var unsure = new List<Row>();
        foreach (var part in parts)
        {
            bool IsJoined(Row r) =>
                r.Key != part.Key && !changes.Created.ContainsKey(r.Id) && (r.Model == typeof(CarbIntake) || IsExtended(r));

            // Without a dose that stays, the rows are hidden copies of the one served, and there is nothing to part them from.
            if (!part.Rows.Any(r => (r.Model == typeof(Bolus) || r.Model == typeof(CarbIntake)) && !IsJoined(r)))
            {
                result.Add(part);
                continue;
            }

            var kept = part;
            var apart = new List<Part>();
            foreach (var joined in part.Rows.Where(IsJoined).GroupBy(r => r.Key, StringComparer.Ordinal))
            {
                Row[] rows = [.. joined];
                var shared = parts.Any(other => other != part && other.Key == joined.Key)
                    || changes.Deleted.Values.Any(r => r.Key == joined.Key && DataSources.IsNightscoutConnector(r.DataSource));
                var ofAnother = shared || rows.Any(r => DataSources.IsNightscoutConnector(r.DataSource)) ? true : await to.HoldsAnothersAsync(joined.Key, ct);
                if (ofAnother is null)
                {
                    unsure.AddRange(part.Rows);
                    kept = null;
                    break;
                }

                if (ofAnother is false)
                {
                    if (rows.Any(r => r.Model == typeof(CarbIntake)))
                        kept = kept with { Absorbs = [.. kept.Absorbs, OwnDocument(joined.Key)] };
                    continue;
                }

                kept = kept with { Rows = [.. kept.Rows.Except(rows)] };
                if (shared || rows.Any(r => changes.Written.ContainsKey(r.Id)))
                    apart.Add(new Part(ServedOf(part, rows, parts.SelectMany(p => p.Rows)), rows));
            }

            if (kept is null)
                continue;
            if (kept.Rows.Count < part.Rows.Count)
                kept = kept with { Treatment = ServedOf(part, kept.Rows, parts.SelectMany(p => p.Rows)) };

            result.Add(kept);
            result.AddRange(apart);
        }

        return (result, unsure);
    }

    /// <summary>
    /// <paramref name="outgoing"/> without the documents the action has no reason to write: those of rows that were only
    /// read with the ones it wrote. A connector's meal a person added a bolus to is such a one, also once that bolus is
    /// deleted or moved: only a half left with no other to join is written for it.
    /// </summary>
    private async Task<List<Outgoing>> ToWriteAsync(
        List<Outgoing> outgoing, IReadOnlyList<Row> rows, V4TreatmentChanges changes, CancellationToken ct)
    {
        var sent = await sentRecords.GetSentRowsAsync([.. outgoing.SelectMany(o => o.Rows).Select(r => r.Id).Distinct()], ct);
        var sentDeleted = await sentRecords.GetSentDeletedRowsAsync([.. changes.Deleted.Keys], ct);

        var heldByOthers = outgoing.Select(o => o.Key)
            .Concat(outgoing.SelectMany(o => o.Rows).Where(r => !LegacyTreatmentTables.IsPartOfDose(r.Record)).Select(r => r.Key))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var dose in outgoing.Where(o => HoldsADose(o.Rows)))
        {
            dose.Absorbs.UnionWith(dose.Rows
                .Where(r => LegacyTreatmentTables.IsPartOfDose(r.Record) && sent.Contains(r.Id) && !heldByOthers.Contains(r.Key))
                .Select(r => OwnDocument(r.Key)));
        }

        // The groups a row left whose document carried the other half of their meal.
        var stored = rows.ToDictionary(r => r.Id);
        var left = changes.Deleted.Values.Where(r => sentDeleted.Contains(r.Id) && r.CorrelationId is not null)
            .Select(r => (Group: r.CorrelationId!.Value, Row: r))
            .Concat(changes.LeftGroups.Keys.Where(l => sent.Contains(l.Record)).Select(l => (l.Group, Row: stored[l.Record])))
            .Where(l => WasServedWithTheOtherHalf(l.Row, l.Group))
            .Select(l => (l.Group, l.Row.Model))
            .ToHashSet();
        return
        [
            .. outgoing.Where(o => o.Rows.Any(r =>
                changes.Written.ContainsKey(r.Id) || sent.Contains(r.Id)
                || left.Any(l => HoldsADose(o.Rows) && r.CorrelationId == l.Group && o.Rows.All(half => half.Model != l.Model))
                || (DataSources.IsNightscoutConnector(r.DataSource) && changes.Deleted.Values.Any(d => d.Key == r.Key)))),
        ];

        bool WasServedWithTheOtherHalf(Row row, Guid group) =>
            row.Record is IV4Record half
            && LegacyTreatmentTables.MealHalf(
                stored.Values.Where(r => r.Id != row.Id && r.Model == row.Model && r.CorrelationId == group)
                    .Select(r => r.Record).OfType<IV4Record>().Append(half)) == half;
    }

    /// <summary>
    /// Takes out of the deleted rows of <paramref name="changes"/> each record an app or a connector took back that stays
    /// upstream: one a copy of another source still reports, and one of a document another client created. The halves of a
    /// meal decide for what is stored under their id, such as a note, and for any other treatment the row reads name it by.
    /// </summary>
    /// <returns>Each such half alone, for the documents write-back had put the other half of its meal into.</returns>
    private async Task<List<Outgoing>> KeepReportedAsync(IReadOnlyList<Row> rows, V4TreatmentChanges changes, CancellationToken ct)
    {
        List<Row> deleted = [.. changes.Deleted.Values];
        var takenBack = deleted.GroupBy(r => r.Key, StringComparer.Ordinal)
            .SelectMany(same => same.Any(IsHalf) ? same.Where(IsHalf) : same.OrderByDescending(r => r.Model == typeof(StateSpan)).ThenBy(Precedence).Take(1)).ToList();
        Guid[] ids = [.. takenBack.Select(r => r.Id)];
        var reported = await sentRecords.GetRowsWithLiveCopiesAsync(ids, ct);
        var kept = takenBack.Where(r => reported.Contains(r.Id) || DataSources.IsNightscoutConnector(r.DataSource)).ToList();
        var documents = new List<Outgoing>();
        if (kept.Count == 0)
            return documents;

        // The document of a half that went without the one still reported holds nothing of that, also when another
        // record's had carried both.
        var withDocument = await sentRecords.GetDeletedRowsWithADocumentAsync(ids, ct);
        var sentDeleted = (await sentRecords.GetSentDeletedRowsAsync(ids, ct)).Where(id => withDocument.Contains(id)
            || !takenBack.Any(half => half.Id == id && takenBack.Any(other => other.Key == half.Key && withDocument.Contains(other.Id)))).ToHashSet();
        foreach (var row in deleted.Where(r => kept.Any(half => half.Key == r.Key && (sentDeleted.Contains(half.Id) || !sentDeleted.Contains(r.Id)))))
            changes.Deleted.TryRemove(row.Id, out _);

        var sent = sentDeleted
            .Union(await sentRecords.GetSentRowsAsync([.. rows.Where(IsHalf).Select(r => r.Id)], ct)).ToHashSet();
        var others = rows.Concat(takenBack.Except(kept)).Where(r => IsHalf(r) && sent.Contains(r.Id)).ToList();
        foreach (var ofOneDocument in kept.Where(r => IsHalf(r) && sent.Contains(r.Id) && rows.All(live => live.Key != r.Key)).GroupBy(r => r.Key))
        {
            Row[] halves = [.. ofOneDocument.OrderBy(Precedence)];
            var lead = halves[0];
            if (others.FirstOrDefault(r => halves.All(half => half.Model != r.Model) && IsLeftOf(lead, r)) is not { } other)
                continue;

            Row[] both = [.. halves, other];
            var whole = new Part(LegacyTreatmentTables.AssembleWritten([.. both.Select(r => (IV4Record)r.Record)])[0], both);
            var alone = ServedOf(whole, halves, deleted.Where(r => IsLeftOf(lead, r)));
            documents.Add(new Outgoing(lead.Key, alone, halves, []));
            if (await PulledCopySentToAsync(lead, ct) is { } copy)
                documents.Add(new Outgoing(lead.Key, copy, halves, []));
        }

        foreach (var document in documents)
            document.Treatment.StaysUnderItsId = true;
        return documents;
    }

    /// <summary>
    /// Another app's document of the same dose, when edits of <paramref name="half"/> went to it: it then holds the
    /// other half of that meal too. It is built from the rows of its own, since reads show another copy of the dose when
    /// a pump reports it as well.
    /// </summary>
    private async Task<Treatment?> PulledCopySentToAsync(Row half, CancellationToken ct)
    {
        if (await sentRecords.GetHeldCopyKeyAsync(half.Id, ct) is not { } pulled)
            return null;

        var rows = new List<Row>();
        foreach (var table in LegacyTreatmentTables.ByServedPrecedence)
            rows.AddRange((await table.Records.GetByLegacyIdsAsync(repositories, [pulled], ct)).Select(V4TreatmentChanges.RowOf).OfType<Row>());
        var sent = await sentRecords.GetSentRowsAsync([.. rows.Select(r => r.Id)], ct);
        if (rows.FirstOrDefault(r => r.Model == half.Model && sent.Contains(r.Id)) is not { } copy)
            return null;

        // Carbs a person gave that bolus are in its document too, under no legacy id of theirs.
        if (copy.CorrelationId is { } group && rows.All(r => r.Model != typeof(CarbIntake)))
        {
            var added = (await repositories.CarbIntakes.GetByCorrelationIdsAsync([group], ct))
                .Where(carbs => !DataSources.IsNightscoutConnector(carbs.DataSource)).ToList();
            var addedSent = await sentRecords.GetSentRowsAsync([.. added.Select(carbs => carbs.Id)], ct);
            rows.AddRange(added.Where(carbs => addedSent.Contains(carbs.Id)).Select(V4TreatmentChanges.RowOf).OfType<Row>());
        }

        return LegacyTreatmentTables.AssembleWritten([.. rows.Select(r => r.Record).OfType<IV4Record>()])
            .FirstOrDefault(document => document.LegacyId == pulled);
    }

    /// <summary>
    /// Has what is left of a deleted half's meal, or holds its legacy id, absorb its document. The document of one
    /// <paramref name="unsure"/> rows are left of stays: it may hold their dose. So does one of <paramref name="stay"/> that
    /// holds nothing of what is left.
    /// </summary>
    /// <returns>The documents nothing takes the place of, each with the deleted row it goes with.</returns>
    private async Task<IReadOnlyList<(Row Row, SentDocument Document)>> AbsorbDeletedAsync(
        List<Outgoing> outgoing, IReadOnlyList<Row> rows, HashSet<Guid> connectors, List<Row> unsure, V4TreatmentChanges changes,
        IReadOnlyDictionary<SentDocument, IReadOnlyList<Row>> stay, CancellationToken ct)
    {
        var gone = changes.Deleted.Values
            .Where(r => !unsure.Any(other => IsLeftOf(r, other)))
            // What an app took back went with all of its id, so a live row of that id was sent again since. A connector
            // can delete the bolus of an id and keep the carbs.
            .Where(r => !changes.AreTakenBack || changes.OnlySent || rows.All(live => live.Key != r.Key))
            .ToDictionary(r => r.Id);
        var absorbedByNone = new List<(Row Row, SentDocument Document)>();
        foreach (var (id, document, heldLive, isBesideALiveHalf, _) in await sentRecords.GetDeletedDocumentsAsync(gone.Keys, ct: ct))
        {
            var row = gone[id];
            // Carbs in a document of their own, when the bolus under their id is written onto another app's.
            if (isBesideALiveHalf && outgoing.FirstOrDefault(o => o.Key == document.Id) is { } bolus)
                bolus.Absorbs.Add(document);
            if (IsWrittenUnder(row.Key) || IsWrittenUnder(document.Id))
                continue;
            if (stay.TryGetValue(document, out var sentWith))
                outgoing.FirstOrDefault(o => o.Rows.Any(r => sentWith.Any(with => with.Id == r.Id)))?.Absorbs.Add(document);
            else if ((outgoing.FirstOrDefault(o => o.Rows.Any(r => r.Key == document.Id))
                ?? outgoing.FirstOrDefault(o => o.Rows.Any(r => IsLeftOf(row, r)))) is { } left)
                left.Absorbs.Add(document);
            else if (!heldLive || IsOfConnectorsAlone(document.Id))
                absorbedByNone.Add((row, document));
        }

        return absorbedByNone;

        bool IsWrittenUnder(string key) =>
            outgoing.Any(o => o.Key == key && !o.Rows.Any(row => changes.OnStayedDocument.ContainsKey(row.Id)));

        // A connector's own record is never sent, so the document under its id was the deleted half's.
        bool IsOfConnectorsAlone(string key) =>
            rows.Where(r => r.Key == key).Select(r => connectors.Contains(r.Id)).DefaultIfEmpty(false).All(own => own);
    }

    /// <summary>Whether <paramref name="other"/> shares a meal or a legacy id with <paramref name="deleted"/>.</summary>
    private static bool IsLeftOf(Row deleted, Row other) =>
        other.Key == deleted.Key || (deleted.CorrelationId is { } group && other.CorrelationId == group);

    /// <summary>
    /// The rows written, and the live rows that share a treatment or a document with one written or deleted: the bolus,
    /// carbs and parts of doses of its group, what is stored under its legacy id, and in turn those of each row found.
    /// </summary>
    private async Task<IReadOnlyList<Row>> WithSiblingsAsync(V4TreatmentChanges changes, CancellationToken ct)
    {
        var rows = new Dictionary<Guid, Row>(changes.Written);
        var groupsRead = new HashSet<Guid>();
        var legacyIdsRead = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            List<Row> touched = [.. rows.Values, .. changes.Deleted.Values];
            List<Guid> groups =
            [
                .. touched.Where(r => r.Model == typeof(Bolus) || r.Model == typeof(CarbIntake) || LegacyTreatmentTables.IsPartOfDose(r.Record)).Select(r => r.CorrelationId).OfType<Guid>()
                    .Concat(changes.LeftGroups.Keys.Select(left => left.Group)).Where(groupsRead.Add),
            ];
            List<string> legacyIds = [.. touched.Select(r => r.LegacyId).OfType<string>().Where(id => id.Length > 0).Where(legacyIdsRead.Add)];
            if (groups.Count == 0 && legacyIds.Count == 0)
            {
                // The exercise or other span a dose was sent as goes with the dose, and alone once the last dose is deleted.
                var left = changes.Deleted.Values.Where(r => r.Model == typeof(Bolus) || r.Model == typeof(CarbIntake)).Select(r => r.LegacyId)
                    .OfType<string>().Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).Where(id => rows.Values.All(r => r.LegacyId != id));
                return [.. rows.Values, .. await SpansUnderAsync([.. left], ct)];
            }

            if (groups.Count > 0)
            {
                Add(await repositories.Boluses.GetByCorrelationIdsAsync(groups, ct));
                Add(await repositories.CarbIntakes.GetByCorrelationIdsAsync(groups, ct));
                Add(await repositories.BolusCalculations.GetByCorrelationIdsAsync(groups, ct));
                Add(await repositories.TempBasals.GetExtendedBolusesByCorrelationIdsAsync(groups, ct));
            }

            if (legacyIds.Count > 0)
            {
                foreach (var table in LegacyTreatmentTables.ByServedPrecedence)
                    Add(await table.Records.GetByLegacyIdsAsync(repositories, legacyIds, ct));
            }
        }

        void Add(IEnumerable<IV4Record> found)
        {
            foreach (var row in found.Select(V4TreatmentChanges.RowOf).OfType<Row>())
                rows.TryAdd(row.Id, row);
        }
    }

    /// <summary>
    /// <paramref name="served"/> with the meal of each bolus that reads hide behind another copy of it, or serve with
    /// carbs that were added, where the meal is one document: that of a record sent again, one written onto a document
    /// that had stayed, and one that has a document, which holds what a delete took out until the rest is written there.
    /// Without its bolus the rest of it would go to a document of its own, and count twice. So is a bolus a person or an app
    /// gave that no document holds, since the copy reads show is a connector's, which is not sent. Carbs follow the same
    /// rules, and go with the bolus of their meal unless that has other carbs or another time.
    /// </summary>
    private async Task<IReadOnlyList<Treatment?>> WithHiddenMealsAsync(
        ITreatmentUpstream to, IReadOnlyList<Row> rows, IReadOnlyList<Treatment?> served, IReadOnlySet<Guid> behind,
        V4TreatmentChanges changes, CancellationToken ct)
    {
        var whole = served.ToArray();
        for (var i = 0; i < rows.Count; i++)
        {
            var bolus = rows[i];
            changes.OnItsOwnDocument.TryRemove(bolus.Id, out _);
            // One the group is known by reads back as the connector's.
            if (behind.Contains(bolus.Id) && whole[i] is { } other && !Carries(other, bolus))
                whole[i] = null;
            // A hidden bolus reads back by its id with carbs of another time, which read back alone as well.
            if (whole[i] is { CarbsRecordId: { } apart } && rows[i].Id != apart
                && Enumerable.Range(0, rows.Count).Any(at => rows[at].Id == apart && whole[at]?.RecordId == apart))
                whole[i] = null;
            if (bolus.Model != typeof(Bolus) || changes.HeldElsewhere.ContainsKey(bolus.Id)
                || (whole[i] is { } read && !(rows.Any(IsCarbsOfItsId) && rows.Any(row => row.Id == read.CarbsRecordId && !IsCarbsOfItsId(row)))))
                continue;

            // Another bolus of the group that reads serve has the carbs then. Carbs added to the meal have a document of their
            // own, also when they are more than those that came with it.
            List<int> beside = [.. Enumerable.Range(0, rows.Count).Where(at => IsLeftOf(bolus, rows[at]) && (whole[at]?.Insulin is null || whole[at]!.RecordId == bolus.Id))];
            if (beside.Exists(at => IsCarbsOfItsId(rows[at])))
                beside.RemoveAll(at => rows[at].Model == typeof(CarbIntake) && !IsCarbsOfItsId(rows[at]));
            var hasCarbsOfAnotherTime = beside.RemoveAll(at => rows[at].Model == typeof(CarbIntake) && behind.Contains(rows[at].Id) && rows[at].Mills != bolus.Mills) > 0;
            if (LegacyTreatmentTables.AssembleWritten([.. beside.Select(at => rows[at].Record).OfType<IV4Record>()])
                    .Find(treatment => Carries(treatment, bolus)) is not { } document)
                continue;

            List<int> meal = [.. beside.Where(at => Carries(document, rows[at]))];
            if (!changes.SentAgain.Contains(bolus.Key, StringComparer.OrdinalIgnoreCase) && !await IsInNoDocumentAsync(bolus))
            {
                var hasLostAHalf = changes.Deleted.Values.Any(gone => IsHalf(gone) && IsLeftOf(bolus, gone));
                if (meal.Count < 2 && !hasLostAHalf && !hasCarbsOfAnotherTime && !IsWrittenAsShown(bolus) && !rows.Any(row => row.Id != bolus.Id && row.Key == bolus.Key))
                    continue;

                if (!await sentRecords.IsWrittenOntoAsync(bolus.Key, ct)
                    && (await sentRecords.GetSentRowsAsync([bolus.Id], ct)).Contains(bolus.Id)
                    && await sentRecords.GetHeldCopyKeyAsync(bolus.Id, ct) is not null)
                {
                    changes.OnStayedDocument[bolus.Id] = 0;
                }
                else if (!await IsInTheDocumentOfItsMealAsync(bolus, document.CarbsRecordId))
                {
                    // A copy the Nightscout connector pulled, or another app's document, holds the dose, but nothing of the
                    // meal: that is in a document of its own, if it was sent.
                    continue;
                }
            }

            if (beside.Where(at => rows[at].Id == document.CarbsRecordId).Select(at => whole[at]).FirstOrDefault() is { } carbs)
                (document.FoodType, document.Fat, document.Protein) = (carbs.FoodType, carbs.Fat, carbs.Protein);
            // What it had read back with instead goes alone.
            for (var at = 0; at < rows.Count; at++)
            {
                if (meal.Contains(at))
                    whole[at] = document;
                else if (whole[at]?.RecordId == bolus.Id && rows[at].Record is CarbIntake added)
                {
                    var alone = LegacyTreatmentTables.AssembleWritten([added])[0];
                    (alone.FoodType, alone.Fat, alone.Protein) = (whole[at]!.FoodType, whole[at]!.Fat, whole[at]!.Protein);
                    whole[at] = alone;
                }
            }

            bool IsCarbsOfItsId(Row row) => row.Model == typeof(CarbIntake) && row.Key == bolus.Key;
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var carbs = rows[i];
            if (carbs.Model != typeof(CarbIntake) || changes.HeldElsewhere.ContainsKey(carbs.Id))
                continue;
            // Hidden carbs read back as the bolus of their meal, which is served without them.
            if (whole[i] is { } read && !Carries(read, carbs)
                && (behind.Contains(carbs.Id) || rows.Any(row => row.Model == typeof(Bolus) && row.Id == read.RecordId && IsLeftOf(carbs, row))))
                whole[i] = null;
            if (whole[i] is not null)
                continue;

            // Beside another app's document of them, those in this one stay out of the next write, so they count once.
            var isSent = (await sentRecords.GetSentRowsAsync([carbs.Id], ct)).Contains(carbs.Id)
                && (behind.Contains(carbs.Id) || (await sentRecords.GetRowsOnlyTheirDocumentHoldsAsync([carbs.Id], ct)).Contains(carbs.Id));
            if (!isSent && !await IsInNoDocumentAsync(carbs))
                continue;

            // A bolus that has other carbs, or another time, leaves these to a document of their own.
            var bolus = Enumerable.Range(0, rows.Count).FirstOrDefault(
                at => rows[at].Model == typeof(Bolus) && IsLeftOf(carbs, rows[at]) && rows[at].Mills == carbs.Mills && whole[at] is { Insulin: not null, CarbsRecordId: null }, -1);
            if (bolus < 0 && isSent && !IsWrittenAsShown(carbs)
                && !rows.Where((row, at) => row.Model == typeof(Bolus) && IsLeftOf(carbs, row) && whole[at] is not null).Any()
                && !changes.Deleted.Values.Any(gone => IsHalf(gone) && IsLeftOf(carbs, gone)))
                continue;

            List<int> meal = [.. Enumerable.Range(0, rows.Count).Where(at => at == i || (bolus < 0
                ? whole[at] is null && rows[at].Key == carbs.Key && !IsHalf(rows[at])
                : whole[at]?.Id == whole[bolus]!.Id))];
            if (LegacyTreatmentTables.AssembleWritten([.. meal.Select(at => rows[at].Record).OfType<IV4Record>()])
                    .Find(treatment => Carries(treatment, carbs)) is not { } document)
                continue;
            foreach (var at in meal)
                whole[at] = document;
        }

        return whole;

        // Its document is to hold what reads show, also when only the copy they show changed.
        bool IsWrittenAsShown(Row row) => behind.Contains(row.Id) && changes.Written.ContainsKey(row.Id);

        async Task<bool> IsInNoDocumentAsync(Row row) =>
            changes is { AreTakenBack: false, OnlySent: false, SentAgain.Count: 0 }
            && !DataSources.IsNightscoutConnector(row.DataSource)
            && !(await sentRecords.GetConnectorsOwnRowsAsync([row.Id], ct)).Contains(row.Id)
            && !(await sentRecords.GetRowsWithASentCopyAsync([row.Id], ct)).Contains(row.Id)
            && (await sentRecords.GetHeldCopyKeyAsync(row.Id, ct) is not { } held || await to.HoldsAsync(held, ct) == false);

        async Task<bool> IsInTheDocumentOfItsMealAsync(Row bolus, Guid? carbs)
        {
            var held = await sentRecords.GetHeldCopyKeyAsync(bolus.Id, ct);
            var isNowhereElse = (await sentRecords.GetRowsOnlyTheirDocumentHoldsAsync([bolus.Id], ct)).Contains(bolus.Id);
            var ofCarbs = carbs is { } half ? await sentRecords.GetHeldCopyKeyAsync(half, ct) : null;
            if (!DataSources.IsNightscoutConnector(bolus.DataSource))
            {
                // An app sent the meal to both sites, and the edit goes onto the document it sent to the other.
                if (held is not null && ofCarbs == held)
                    return true;
                if (!isNowhereElse && !(await sentRecords.GetRowsInTheirDocumentAsync([bolus.Id], ct)).Contains(bolus.Id))
                    return false;
            }

            // Somebody can have deleted it there, to leave the dose once.
            if (!isNowhereElse && await to.HoldsAsync(bolus.Key, ct) == false)
                return false;
            changes.OnItsOwnDocument[bolus.Id] = 0;
            return true;
        }

        static bool Carries(Treatment treatment, Row row) =>
            treatment.RecordId == row.Id || treatment.CarbsRecordId == row.Id || treatment.DosePartIds.Contains(row.Id);
    }

    private async Task<IReadOnlyList<Treatment?>> ServedAsync(IReadOnlyList<Row> rows, CancellationToken ct) =>
        rows.Count == 0
            ? []
            : (await store.ReadBackAsync(
                [
                    .. rows.Select(StoredTreatment (row) =>
                    {
                        var named = new Treatment { Id = row.Id.ToString() };
                        return row.Record is TempBasal { ExtendedBolusRate: null } ? new StoredTreatment.Served(named, row.Id)
                            : row.Model == typeof(StateSpan) ? new StoredTreatment.Unnamed(named)
                            : new StoredTreatment.Named(named, row.Mills);
                    }),
                ], ct)).Served;
}
