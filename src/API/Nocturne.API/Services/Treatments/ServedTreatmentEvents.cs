using Nocturne.API.Services.Realtime;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Tells the clients of the legacy <c>treatments</c> collection what a write changed, and again what another write
/// changed meanwhile, so that the last event a client receives is what reads serve (<see cref="OverlappingWrites"/>).
/// </summary>
/// <param name="events">The sends.</param>
/// <param name="overlapping">The writes that overlap this scope's; none in tests of one write.</param>
/// <param name="read">What reads serve some rows as now.</param>
/// <param name="reshape">
/// What a write changed of the treatments beside those it stored; none for a caller that uses only <see cref="TellAsync"/>.
/// </param>
/// <param name="logger">Told of a failed read of <paramref name="reshape"/>.</param>
/// <param name="withheld">Those of some rows v3 clients are not told of; none in tests that mark no row.</param>
internal sealed class ServedTreatmentEvents(
    IDataEventSink<Treatment> events, OverlappingWrites? overlapping, Func<IReadOnlyCollection<Guid>, Task<ServedByRows>> read,
    Func<LinkedCopies, IReadOnlySet<Guid>, Task<ServedReshape>>? reshape = null, ILogger? logger = null,
    Func<IReadOnlyCollection<Guid>, Task<IReadOnlySet<Guid>>>? withheld = null)
{
    /// <summary>
    /// Tells clients what a write changed of the treatments reads serve, each once: <paramref name="written"/>, what
    /// it changed by storing records, and what the records it deleted, resized or moved to another group, and those of
    /// <paramref name="besideStored"/> it inserted for a treatment that keeps a stored record, changed of the others. A treatment of
    /// <paramref name="deleted"/> that is still served, because only a part of it went or a copy took its place, is
    /// not deleted for them.
    /// </summary>
    /// <param name="written">What the write changed by storing records.</param>
    /// <param name="deleted">The treatments it deleted.</param>
    /// <param name="copies">What it did to the stored records.</param>
    /// <param name="began"><see cref="OverlappingWrites.Begin"/> of the write; the start of the scope when it has none.</param>
    /// <param name="besideStored">The rows it inserted for a treatment that keeps a stored record.</param>
    /// <param name="rows">The rows it stored, beside those <paramref name="written"/> names.</param>
    /// <returns>What the write changed of the treatments beside those it wrote.</returns>
    public async Task<ServedReshape> TellWriteAsync(
        ToldChanges written, IReadOnlyList<Treatment> deleted, LinkedCopies? copies, long? began,
        IReadOnlySet<Guid>? besideStored = null, IEnumerable<Guid>? rows = null)
    {
        var reshaped = ServedReshape.None;
        var readFailed = false;
        if (reshape is not null && copies is not null && copies.Deleted.Count + copies.Resized.Count + copies.Regrouped.Count + (besideStored?.Count ?? 0) > 0)
        {
            try
            {
                reshaped = await reshape(copies, besideStored ?? new HashSet<Guid>());
            }
            catch (Exception ex) when (StoreFailure.Is(ex))
            {
                logger?.LogWarning(ex, "What reads serve of the records beside those a write changed could not be read");
                readFailed = true;
                // A client drops an update of a dose it does not hold, so one served under a new row is still created.
                var started = (besideStored ?? new HashSet<Guid>()).Except(copies.Joined.SelectMany(ids => ids)).ToHashSet();
                written = written with
                {
                    Changes = [.. written.Changes.Select(change =>
                        change with { Created = change.Created || (change.Served.RecordId is { } lead && started.Contains(lead)) })],
                };
            }
        }

        List<ServedChange> changes =
        [
            .. written.Changes.Concat(reshaped.Changes)
                .GroupBy(change => change.Served.Id)
                .Select(same => new ServedChange(same.First().Served, same.Any(change => change.Created)) { MayBeHeld = same.Any(change => change.MayBeHeld) }),
        ];
        var served = changes.Select(change => change.Served.Id).Concat(reshaped.Served).ToHashSet();
        List<Treatment> removed =
        [
            .. deleted.SelectMany(treatment => DocumentsOf(treatment, copies, readFailed))
                .Concat(written.Removed).Concat(reshaped.Removed)
                .Where(treatment => !served.Contains(treatment.Id))
                .DistinctBy(treatment => treatment.Id),
        ];
        await TellAsync(
            written with { Changes = changes, Removed = removed },
            [
                .. (rows ?? []).Concat(copies?.Deleted.SelectMany(ids => ids) ?? [])
                    .Concat(copies?.Resized.Select(record => record.Id) ?? []).Concat(copies?.Regrouped.Select(record => record.Id) ?? []),
            ], began);
        return reshaped;
    }

    /// <summary>
    /// <paramref name="deleted"/> under each id a client may hold it by: the one it was served under, then the own id of
    /// each of its copies the write deleted (<see cref="TreatmentCopies.Ids"/>). The first is left out when a copy is
    /// left and it is not known what reads serve now (<paramref name="readFailed"/>): its removal would take a delivered
    /// dose from clients.
    /// </summary>
    private static IEnumerable<Treatment> DocumentsOf(Treatment deleted, LinkedCopies? copies, bool readFailed)
    {
        if (deleted.Copies is not { } dose)
            return [deleted];

        var gone = (copies?.Deleted.SelectMany(ids => ids) ?? []).ToHashSet();
        if (deleted.RecordId is { } record)
            gone.Add(record);
        var ids = dose.Ids.Where(copy => gone.Contains(copy.Key)).Select(copy => copy.Value).Prepend(dose.ServedId).Distinct();
        return (readFailed && !dose.Ids.Keys.All(gone.Contains) ? ids.Where(id => id != dose.ServedId) : ids)
            .Select(id => Under(deleted, id));
    }

    internal static Treatment Under(Treatment treatment, string? id)
    {
        if (treatment.Id == id)
            return treatment;

        var document = treatment.ShallowCopy();
        document.Id = id;
        return document;
    }

    /// <param name="told">What to tell.</param>
    /// <param name="rows">The rows the write inserted, wrote over or deleted.</param>
    /// <param name="began"><see cref="OverlappingWrites.Begin"/> of the write; the start of the scope when it has none.</param>
    /// <remarks>
    /// A group clients hold under another id (<see cref="ServedCopies.Untold"/>) is not corrected here: reads serve it
    /// under an id no client holds, which this write would add as a second dose. The write that started the group began
    /// before this one linked to it, so it finds this one's note, or has sent its document already.
    /// </remarks>
    public async Task TellAsync(ToldChanges told, IReadOnlyCollection<Guid> rows, long? began = null)
    {
        if (overlapping is null)
        {
            await SendAsync(told.Changes, told.Removed);
            return;
        }

        Guid[] all =
        [
            .. rows
                .Concat(told.Groups.SelectMany(group => group))
                .Concat(told.Changes.Select(change => change.Served).Concat(told.Removed).SelectMany(RowsOf))
                .Distinct(),
        ];
        var documents = told.Changes.Select(change => change.Served).Concat(told.Removed)
            .Where(t => DocumentOf(t) is not null).ToLookup(t => DocumentOf(t)!.Value, RowsOf);
        var heldElsewhere = told.Groups.Where(group => group.Any(told.Untold.Contains)).SelectMany(group => group)
            .Concat(told.Untold).ToHashSet();
        overlapping.Note([.. all, .. documents.Select(document => document.Key)]);
        var changes = AsClientsHold(told, overlapping, began);
        var crossed = await SendAsync(changes, told.Removed);
        List<ServedChange> sent = [.. changes];
        var deleted = told.Removed.Select(t => t.Id).OfType<string>().ToHashSet();
        HashSet<Guid> watched = [.. all.Except(heldElsewhere), .. documents.Select(document => document.Key)];
        await overlapping.CorrectAsync(watched, async moved =>
        {
            var now = await read(
                [.. moved.SelectMany(row => documents.Contains(row) ? documents[row].SelectMany(rows => rows) : [row]).Distinct()]);
            // A treatment that took over carbs or a part of its dose sent apart, and that no write has told of, is left to its
            // own write: clients count the carbs where they hold them. A crossed one was told of, and is this write's.
            var crossedIds = crossed.Select(c => c.Document).ToHashSet();
            var leftAlone = now.Served.Where(t => !crossedIds.Contains(t.Id!) && TookPartsUntold(t)).ToHashSet();
            var partsLeftAlone = leftAlone.SelectMany(PartsOf).ToHashSet();
            // The carbs of a meal bring its bolus back with them.
            var served = now.Served
                .Where(t => (t.RecordId is not { } record || !heldElsewhere.Contains(record)) && !leftAlone.Contains(t))
                .ToList();
            var servedIds = served.Select(t => t.Id).ToHashSet();
            // A create of an id another write created again is a second document on a v1 client.
            var gone = sent
                .Where(change => change.Served.Id is { } id && (servedIds.Contains(id)
                    ? change.Created && now.Gone.Contains(id)
                    : now.Gone.Contains(id) || IsFolded(change.Served)))
                .Select(change => change.Served).DistinctBy(t => t.Id).ToList();
            // Clients can hold a document of a record that was one before this write put it in a treatment. The delete that
            // took it since read it in that treatment, and did not know. One restored since this read is found by its note.
            var since = began ?? overlapping.Start;
            var taken = overlapping.TakeMoved([.. now.GoneApart.Select(t => t.RecordId).OfType<Guid>()], ref since).ToHashSet();
            watched.UnionWith(taken);
            gone =
            [
                .. gone.Concat(now.GoneApart.Where(t => taken.Contains(t.RecordId ?? Guid.Empty) && now.Served.All(served => served.Id != t.Id)))
                    .DistinctBy(t => t.Id),
            ];
            var goneIds = gone.Select(t => t.Id!).ToHashSet();
            // Carbs this write sent in a meal and that lead a treatment now are in the document of the meal no more.
            var leftDocuments = gone.SelectMany(RowsOf)
                .Concat(sent.Select(change => change.Served.CarbsRecordId).OfType<Guid>())
                .SelectMany(CopiesOf).ToHashSet();
            gone.AddRange(served.Where(t => crossedIds.Contains(t.Id!) && !goneIds.Contains(t.Id!)));
            var corrected = AsClientsHold(
                new ToldChanges([.. served.Select(t => new ServedChange(t, Created: deleted.Contains(t.Id!) || TakesThePlaceOfOneSent(t)))])
                {
                    Groups = now.Groups,
                    Removed = gone,
                },
                overlapping, began);
            // Carbs that were left out of their meal keep the document they are held in.
            var carbs = corrected.Select(change => change.Served.CarbsRecordId).ToHashSet();
            gone.RemoveAll(t => t.RecordId is { } record
                && now.Served.Any(meal => meal.CarbsRecordId is { } half && CopiesOf(record).Contains(half) && !carbs.Contains(half)));
            gone.AddRange(corrected.Select(CarbsThatTookOver).OfType<Treatment>().Where(t => !servedIds.Contains(t.Id)));
            gone = [.. gone.DistinctBy(t => t.Id)];
            crossed = await SendAsync(corrected, [.. gone.Select(Deleted)]);
            goneIds = gone.Select(t => t.Id!).ToHashSet();
            deleted.UnionWith(goneIds);
            deleted.ExceptWith(corrected.Select(change => change.Served.Id!));
            sent = [.. sent.Where(change => !goneIds.Contains(change.Served.Id!)), .. corrected];

            bool IsFolded(Treatment t) => t.RecordId is { } record && CopiesOf(record).Any(now.Folded.Contains) && !CopiesOf(record).Any(partsLeftAlone.Contains);

            bool TakesThePlaceOfOneSent(Treatment t) =>
                t.RecordId is { } record
                && (leftDocuments.Contains(record) || (now.InPlaceOf.TryGetValue(record, out var ids) && IsNewInPlaceOf(ids, t)))
                && sent.All(change => change.Served.Id != t.Id);

            // Clients can hold an id the group already had, unless this write created the group.
            bool IsNewInPlaceOf(IReadOnlySet<string> ids, Treatment t) =>
                goneIds.Overlaps(ids)
                && (!ids.Contains(t.Id!) || sent.Any(change => change.Created && ids.Contains(change.Served.Id!)));

            bool TookPartsUntold(Treatment t) =>
                t is { Id: { } id, RecordId: { } record }
                && PartsOf(t).Any(part => CopiesOf(part).Any(row => sent.Any(change => change.Served.RecordId == row))
                    && overlapping.Tell(CopiesOf(part), id, new HashSet<string>(), creates: false, began) is not (Telling.Here or Telling.Coming))
                && overlapping.Tell(CopiesOf(record), id, new HashSet<string>(), creates: false, began) == Telling.Unknown;

            // Clients can hold the carbs that took the place of others in a meal this write sent as a document of their own.
            Treatment? CarbsThatTookOver(ServedChange change) =>
                change.Served is { RecordId: { } meal, CarbsRecordId: { } half }
                && sent.Any(s => s.Served.RecordId == meal && s.Served.CarbsRecordId is { } was && !CopiesOf(half).Contains(was))
                    ? now.CarbsApart.GetValueOrDefault(half)
                    : null;

            IEnumerable<Guid> PartsOf(Treatment t) =>
                now.DoseParts[t.RecordId ?? Guid.Empty].Concat(t.CarbsRecordId is { } half ? [half] : []);

            IReadOnlyCollection<Guid> CopiesOf(Guid row) => now.Groups.FirstOrDefault(group => group.Contains(row)) ?? [row];
        }, began, again: () => crossed.Select(c => c.Row));
    }

    /// <summary>
    /// The delete a v1 client gets before the create of the same id, since it appends every created document. A v3 client
    /// writes the create over what it holds, and AAPS would take the delete for one of its dose.
    /// </summary>
    private static Treatment ForAppendingClients(Treatment created)
    {
        var deleted = Deleted(created);
        deleted.WithheldFromLoops = true;
        return deleted;
    }

    private static Treatment Deleted(Treatment treatment)
    {
        var deleted = treatment.ShallowCopy();
        deleted.IsValid = false;
        return deleted;
    }

    private static IEnumerable<Guid> RowsOf(Treatment served) =>
        new[] { served.RecordId, served.CarbsRecordId }.OfType<Guid>();

    /// <summary>
    /// What the document of a treatment served under a client's ObjectId is noted as, beside its rows, or <c>null</c> for
    /// one served under the id of a row. A temp basal taken back and uploaded again is stored in a new row and served under
    /// the same id, so the writes of the two rows find each other by it.
    /// </summary>
    private static Guid? DocumentOf(Treatment served) =>
        MongoObjectId.TryGetGuidPrefixRange(served.Id, out var document, out _) ? document : null;

    /// <remarks>
    /// When the marks cannot be read, no v3 client is told: one that misses a dose finds it in its change list, and a loop
    /// that dropped its own could deliver it again. A treatment that shares a half with one that is withheld is withheld
    /// too: carbs that moved into or out of a meal a v3 client is not told of stay where it holds them.
    /// </remarks>
    private async Task WithholdAsync(IReadOnlyList<Treatment> treatments)
    {
        if (withheld is null)
            return;

        IReadOnlySet<Guid>? rows = null;
        try
        {
            rows = await withheld([.. treatments.SelectMany(RowsOf).Distinct()]);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger?.LogWarning(ex, "Which treatments a loop keeps could not be read, so v3 clients are not told of {Count}", treatments.Count);
        }

        var held = rows is null ? [] : treatments.Where(treatment => RowsOf(treatment).Any(rows.Contains)).SelectMany(RowsOf).ToHashSet();
        foreach (var treatment in treatments)
            treatment.WithheldFromLoops = rows is null || RowsOf(treatment).Any(held.Contains);
    }

    /// <summary>Uncancellable, since the write has committed.</summary>
    /// <returns>
    /// The documents one write deleted while another created them. Clients may hold each or not, so it is deleted again
    /// before it is created.
    /// </returns>
    private async Task<IReadOnlyList<CrossedRow>> SendAsync(IReadOnlyList<ServedChange> changes, IReadOnlyList<Treatment> removed)
    {
        if (changes.Count + removed.Count == 0)
            return [];

        if (overlapping is not null)
        {
            var creates = overlapping.Held.Send([.. changes.Select(change => (change.Served, change.Created))], removed);
            changes = [.. changes.Zip(creates, (change, created) => change with { Created = created })];
        }

        var began = overlapping?.Begin() ?? 0;
        var crossed = new List<CrossedRow>();
        try
        {
            await WithholdAsync([.. changes.Select(change => change.Served), .. removed]);
            await events.OnServedChangedAsync(
                [.. changes.Where(change => change.Created).Select(change => change.Served)],
                [.. changes.Where(change => !change.Created).Select(change => change.Served)],
                [.. removed, .. changes.Where(change => change is { Created: true, MayBeHeld: true }).Select(change => ForAppendingClients(change.Served))],
                CancellationToken.None);
        }
        finally
        {
            crossed.AddRange(overlapping?.Sent() ?? []);
        }

        if (removed.Count > 0 && overlapping is not null)
        {
            var created = changes.Where(change => change.Created).Select(change => change.Served.Id);
            crossed.AddRange(overlapping.Forget(removed.Select(t => t.Id).Except(created).OfType<string>().ToHashSet(), began));
        }

        return crossed;
    }

    /// <summary>
    /// The changes of <paramref name="told"/> without a dose an overlapping write already sent in another treatment,
    /// each a create only when no such write created it. A v1 client appends every created document, and drops an
    /// update of one it does not hold.
    /// </summary>
    private static List<ServedChange> AsClientsHold(ToldChanges told, OverlappingWrites overlapping, long? began)
    {
        var copies = told.Groups
            .SelectMany(group => group.Select(row => (Row: row, Group: group)))
            .DistinctBy(member => member.Row)
            .ToDictionary(member => member.Row, member => member.Group);
        var removed = told.Removed.Select(treatment => treatment.Id).OfType<string>().ToHashSet();
        var removedRows = told.Removed.SelectMany(RowsOf).ToHashSet();
        var sent = told.Changes.Select(change => change.Served.Id).OfType<string>().Concat(removed).ToHashSet();
        // A write that reads twice can have the carbs in a meal, and on their own since an overlapping delete of its bolus.
        var leads = told.Changes.Select(change => change.Served.RecordId).OfType<Guid>().ToHashSet();
        var changes = new List<ServedChange>();
        foreach (var change in told.Changes)
        {
            if (change.Served is not { Id: { } document, RecordId: { } record })
            {
                changes.Add(change);
                continue;
            }

            var creates = change.Created || removed.Contains(document);
            var telling = overlapping.Tell(
                DocumentOf(change.Served) is { } noted ? [.. CopiesOf(record), noted] : CopiesOf(record), document, sent, creates, began,
                recreates: removed.Contains(document));
            if (telling == Telling.Elsewhere)
                continue;

            var holdsDocument = creates || telling != Telling.Unknown;
            var carbsElsewhere = change.Served.CarbsRecordId is { } carbs
                && (leads.Contains(carbs)
                    || overlapping.Tell(
                        CopiesOf(carbs), document, sent, holdsDocument || LosesItsDocument(carbs), began) == Telling.Elsewhere);
            foreach (var part in change.Served.DosePartIds.Where(LosesItsDocument))
                overlapping.Tell(CopiesOf(part), document, sent, creates: true, began);
            changes.Add(new ServedChange(
                carbsElsewhere ? LegacyTreatmentTables.WithoutCarbs(change.Served) : change.Served,
                telling == Telling.Moved || (creates && telling == Telling.Unknown) || (removed.Contains(document) && telling != Telling.Coming))
            {
                MayBeHeld = change.MayBeHeld,
            });
        }

        return changes;

        bool LosesItsDocument(Guid part) => removedRows.Contains(part);

        IReadOnlyCollection<Guid> CopiesOf(Guid row) => copies.TryGetValue(row, out var group) ? group : [row];
    }
}
