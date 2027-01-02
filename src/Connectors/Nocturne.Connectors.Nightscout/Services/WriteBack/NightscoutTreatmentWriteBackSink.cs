using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Nightscout.Services.WriteBack;

/// <summary>
/// Writes treatment data back to the upstream Nightscout instance.
/// </summary>
/// <remarks>
/// <para>
/// A treatment is created by a POST carrying <see cref="UpstreamIdentityJson.TreatmentWireKey"/>
/// as both <c>_id</c> and <c>identifier</c>.
/// </para>
/// <para>
/// An edit is written onto the copy the upstream already holds, looked for in this order.
/// <list type="number">
/// <item>Under an <c>identifier</c> any write-back may have used
/// (<see cref="UpstreamIdentityJson.TreatmentWireForms"/>). The edit carries the one found, which
/// every version stores as sent and 15.0.7 and later upsert by. Where the copy is held:
/// <list type="bullet">
/// <item>Under an ObjectId other than that identifier (every copy 15.0.7 and later minted): a PUT
/// under it. 15.0.7 and later match the identifier; up to 15.0.6 <c>save()</c> replaces the
/// document by its ObjectId, wherever the edit moved it.</item>
/// <item>Under that identifier as its <c>_id</c>: a string, as up to 15.0.6 a POST stores it, or
/// an ObjectId, as up to 15.0.6 a PUT saves it. The read serves both alike, so
/// <c>find[_id]</c>, which matches only an ObjectId, tells them apart. An ObjectId takes the PUT
/// above. A string takes a POST under it: up to 15.0.6 a POST upserts by <c>created_at</c> and
/// <c>eventType</c>, and refuses one that moved either as a duplicate key, so such a copy, which only
/// write-back creates, is removed first (<see cref="RewriteAsync"/>). A PUT, saving under
/// <c>new ObjectID(_id)</c>, would store a second copy.</item>
/// <item>Under any other string <c>_id</c>: a POST under that <c>_id</c>, upserted as above. An
/// edit that moved the time or event type is refused up to 15.0.6 rather than inserted beside it;
/// 15.0.7 and later drop the <c>_id</c> and match the identifier.</item>
/// </list></item>
/// <item>Failing that, under <c>_id</c> = the wire key, as the original of a record a Nightscout
/// migration imported is when its id is an ObjectId. <c>find[_id]</c> names <c>_id</c>, so it skips
/// the four-day window. The edit is PUT under that <c>_id</c>, which every version saves by it, with
/// the identifier the copy holds if it has one: a PUT replaces the whole document, and a v3 client
/// such as AAPS matches its records by it.</item>
/// <item>Failing that, under <c>_id</c> = the legacy id as a string, as a document an uploader sent with
/// its own id is. It is asked as <c>find[_id][$in]</c>, which up to 15.0.6 is not cast to an ObjectId and
/// no version casts when the value is not 24-hex (15.0.6 casts only a plain <c>find[_id]</c>, and refuses a
/// non-hex one), and which skips the four-day window as well. One of 24-hex is then rewritten as the
/// string of item 1 is. For any other the edit is POSTed under that <c>_id</c>, with the
/// identifier the original holds, else the legacy id: up to 15.0.6 the POST matches it by
/// <c>created_at</c> and <c>eventType</c> and keeps its <c>_id</c>, and 15.0.7 and later match its
/// string <c>_id</c> through the identifier's <c>$or</c>. The create's <c>_id</c> would be an
/// immutable-field error on every edit up to 15.0.6, and a second copy from 15.0.7.</item>
/// <item>Held nowhere: the create's POST. An edit PUT under its <c>_id</c> alone would be stored by
/// 15.0.7 and later under an ObjectId with no identifier, which a later create's identifier upsert
/// never matches: a second copy.</item>
/// </list>
/// A lookup that cannot say sends nothing and counts against the circuit breaker: either write
/// could store a second copy. The edit is not retried, so upstream keeps the previous version until
/// the treatment is edited again.
/// </para>
/// <para>
/// A delete (<see cref="DeleteUpstreamAsync"/>) is sent for the documents its caller names
/// (<see cref="IWriteBackSentRecords.GetDeletedDocumentsAsync"/>). It removes the copies held under an
/// <c>identifier</c> no client but write-back sends (<see cref="WrittenForms"/>), with the carbs
/// write-back split off a meal and the copy Nightscout split off an earlier one
/// (<see cref="PreBolusSplitCopy"/>). Only for an original that an edit wrote onto (<see cref="SentDocument.IsNocturnes"/>
/// is false) does it look where an edit does, under <c>_id</c> and any <c>identifier</c>: for any other record what is
/// held there is a document an app sent there itself. A delete that fails upstream is not retried, so the copy stays there.
/// </para>
/// </remarks>
public class NightscoutTreatmentWriteBackSink(
    HttpClient httpClient,
    IConnectorConfigurationLoader<NightscoutConnectorConfiguration> configLoader,
    NightscoutCircuitBreaker circuitBreaker,
    ITenantAccessor tenant,
    IWriteBackSentRecords sentRecords,
    ILogger<NightscoutTreatmentWriteBackSink> logger)
    : NightscoutRecordedWriteBackSink<Treatment>(httpClient, configLoader, circuitBreaker, tenant, sentRecords, logger), ITreatmentUpstream
{
    protected override string Endpoint => "/api/v1/treatments";

    protected override JsonSerializerOptions SerializerOptions => UpstreamIdentityJson.Options;

    /// <param name="Whole">The treatment as it goes upstream.</param>
    /// <param name="Carbs">Its carbs, when they go to another document than the rest.</param>
    /// <param name="Left">The key of Nocturne's own document of the treatment, when it goes onto another app's instead.</param>
    private sealed record AsHeld(Treatment Whole, Treatment? Carbs = null, string? Left = null);

    /// <summary>
    /// An edit of a record that upstream holds under another copy's id (<see cref="IWriteBackSentRecords.GetHeldCopyKeyAsync"/>)
    /// goes under that id, so it lands on that document rather than sending the treatment upstream a second time. Carbs
    /// that a third document holds stay out of it, where they would count twice, and go to theirs when their amount
    /// changed. Carbs that no other document holds go to one of their own: that of the app can hold other carbs, and a later
    /// change of them alone finds it.
    /// </summary>
    private async Task<AsHeld> AsHeldUpstreamAsync(Treatment item, CancellationToken ct)
    {
        // A copy, since the send gives it what its record lacks (UploadedRest.TakeLost) and the caller goes on with the treatment.
        var held = item.ShallowCopy();
        if (item.StaysUnderItsId)
            return new AsHeld(held);

        // Carbs left of a dose sent as another event stay in the document of that event, which would keep the deleted
        // insulin if they were written elsewhere.
        var isCarbsOfEvent = item is { HasDoseBeside: true, Insulin: null };
        IReadOnlyDictionary<Guid, Type>? ofDocument = null;
        HeldCopy? ofRecord = null;
        if (!item.GoesUnderItsId && item.RecordId is { } recordId && await FindHeldCopyAsync(recordId, ct) is { } copy
            && !(isCarbsOfEvent && item.LegacyId is { } own && await sentRecords.IsWrittenOntoAsync(own, ct)))
        {
            (held.LegacyId, ofRecord) = (copy.Key, copy);
            ofDocument = await sentRecords.GetLiveRowsUnderAsync(copy.Key, ct);
        }

        Treatment? carbsApart = null;
        var carbsAreUnread = false;
        if ((item.CarbsRecordId ?? (isCarbsOfEvent ? item.RecordId : null)) is { } carbs && item.Carbs is { } grams)
        {
            var other = await FindHeldCopyAsync(carbs, ct);
            if (other is not null && other.Key != held.LegacyId && !IsSplitOff(item, other) && !await HasStayedAsync(carbs, other.Key, ct))
            {
                carbsAreUnread = other.Documents is null;
                if (other.Documents?.Any(document => document.Read<Treatment>() is var there && (there.Carbs != grams
                        || (item.Fat is > 0 && there.Fat is null) || (item.Protein is > 0 && there.Protein is null))) == true)
                {
                    carbsApart = CarbsOf(item, carbs, other.Key, other.Documents[0].Read<Treatment>().EventType);
                    carbsApart.LeavesThere = LeftThere(carbsApart, await sentRecords.GetLiveRowsUnderAsync(other.Key, ct));
                }

                (held.Carbs, held.Fat, held.Protein) = (null, null, null);
            }
            else if (other is null && !item.HasDoseBeside && ofDocument is { Count: > 0 } && !ofDocument.ContainsKey(carbs))
            {
                carbsApart = await OwnCarbsOfAsync(item, carbs, ct);
                (held.Carbs, held.Fat, held.Protein) = (null, null, null);
            }
        }

        // Their upload called them a meal, and up to 15.0.6 Nightscout refuses a second one at the time of its bolus.
        if (item is { IsHalfOfItsId: true, Insulin: null, Carbs: not null, HasDoseBeside: false })
            held.EventType = ofRecord?.Documents is [var first, ..] ? first.Read<Treatment>().EventType : TreatmentTypes.CarbCorrection;
        if (ofDocument is not null)
            held.LeavesThere = LeftThere(held, ofDocument);
        // The legacy id a v1 edit gave a bolus entered over v4 is that of its row, and its carbs can be there.
        held.IsNotUnderItsRow = ofDocument is { Count: > 0 } && item.LegacyId is not null;
        return new AsHeld(
            held, carbsApart,
            ofDocument is { Count: > 0 } && !item.HasDoseBeside && !carbsAreUnread ? await OwnDocumentAsync(item, carbsApart, ct) : null);

        // The copy Nightscout split off the meal, which this write removes.
        static bool IsSplitOff(Treatment meal, HeldCopy copy) =>
            PreBolusSplitCopy.CreatedAt(meal) is { } at && copy.Documents?.Any(document => PreBolusSplitCopy.IsCopy(document, meal, at)) != false;

        static LeftInDocument LeftThere(Treatment treatment, IReadOnlyDictionary<Guid, Type> rows) => new(
            Insulin: treatment.Insulin is null && rows.Values.Contains(typeof(Bolus)),
            Carbs: treatment.Carbs is null && rows.Values.Contains(typeof(CarbIntake)),
            Notes: string.IsNullOrEmpty(treatment.Notes) && rows.Values.Contains(typeof(Note)));
    }

    /// <summary>
    /// The key of the document Nocturne sent <paramref name="item"/> in before it knew of the other app's, which would hold
    /// its dose a second time. None when it can hold a bolus, or carbs without a document of their own, that the edit does
    /// not carry.
    /// </summary>
    private async Task<string?> OwnDocumentAsync(Treatment item, Treatment? carbsApart, CancellationToken ct)
    {
        if (item.RecordId is not { } row || item is { Insulin: null, Carbs: null }
            || !(await sentRecords.GetRowsInTheirDocumentAsync([row], ct)).Contains(row))
            return null;

        var key = item.LegacyId ?? row.ToString();
        if (item.Insulin is null)
            return (await sentRecords.GetLiveRowsUnderAsync(key, ct)).Values.Contains(typeof(Bolus)) ? null : key;

        Guid[] others =
        [
            .. (await sentRecords.GetCarbsOfMealAsync(row, ct))
                .Except(RowsOf(item).Concat(carbsApart is null ? [] : RowsOf(carbsApart))),
        ];
        var inTheirOwn = others.Length == 0 ? new HashSet<Guid>() : await sentRecords.GetRowsInTheirDocumentAsync(others, ct);
        foreach (var carbs in others)
        {
            if (!inTheirOwn.Contains(carbs)
                || (await sentRecords.GetLegacyIdAsync(carbs, ct) is { } shared && LegacyIdCase.Stored(shared) == LegacyIdCase.Stored(key)))
                return null;
        }

        return key;
    }

    /// <summary>The carbs <paramref name="row"/> of <paramref name="meal"/> as a treatment of their own, under <paramref name="key"/>.</summary>
    private static Treatment CarbsOf(Treatment meal, Guid row, string? key, string? eventType) => new()
    {
        Id = row.ToString(),
        LegacyId = key,
        RecordId = row,
        IsNotUnderItsRow = key is not null,
        CarriedRows = [row],
        EventType = eventType,
        EnteredBy = meal.EnteredBy,
        DataSource = meal.DataSource,
        Mills = PreBolusSplit.CarbsAt(meal.EventType, meal.PreBolus, meal.Mills) ?? meal.Mills,
        Carbs = meal.Carbs,
        Fat = meal.Fat,
        Protein = meal.Protein,
        FoodType = meal.FoodType,
        AbsorptionTime = meal.AbsorptionTime,
        CarbTime = meal.CarbTime,
        KeepsUploadedRest = meal.KeepsUploadedRest,
    };

    /// <summary>
    /// <see cref="CarbsOf"/> for the document of their own row. When the row shares the legacy id of the meal, its bolus is
    /// not in that document.
    /// </summary>
    private async Task<Treatment> OwnCarbsOfAsync(Treatment meal, Guid row, CancellationToken ct)
    {
        var key = await sentRecords.GetLegacyIdAsync(row, ct);
        var carbs = CarbsOf(meal, row, key, TreatmentTypes.CarbCorrection);
        carbs.IsHalfOfItsId = key is not null && LegacyIdCase.Stored(key) == LegacyIdCase.Stored(meal.LegacyId);
        return carbs;
    }

    /// <param name="Key">The key of a document upstream holds a dose in, other than that of the dose's own record.</param>
    /// <param name="Documents">What upstream holds under it, or null when it could not say.</param>
    private sealed record HeldCopy(string Key, IReadOnlyList<UpstreamCopy>? Documents);

    /// <summary>
    /// The document of another copy that upstream holds the dose of the row in
    /// (<see cref="IWriteBackSentRecords.GetHeldCopyKeyAsync"/>), which a create and an edit of it both look for. None when
    /// upstream says that it is gone, which the next pull would tell.
    /// </summary>
    /// <param name="row">The row.</param>
    /// <param name="ct">Cancels the operation.</param>
    /// <param name="read">What was read before, by key, when nothing is written between the lookups.</param>
    private async Task<HeldCopy?> FindHeldCopyAsync(
        Guid row, CancellationToken ct, Dictionary<string, IReadOnlyList<UpstreamCopy>?>? read = null)
    {
        if (await sentRecords.GetHeldCopyKeyAsync(row, ct) is not { } key)
            return null;

        if (read?.TryGetValue(key, out var documents) is not true)
        {
            documents = Valid(await ResolveIfReadyAsync(ct) is { } config ? await FindOwnAsync(config, key, ct) : null);
            read?.Add(key, documents);
        }

        return documents is { Count: 0 } ? null : new HeldCopy(key, documents);
    }

    /// <summary>
    /// Whether the document under <paramref name="key"/> stayed for the row after its app took it back, so a write of the
    /// row takes its place.
    /// </summary>
    private async Task<bool> HasStayedAsync(Guid row, string key, CancellationToken ct) =>
        (await sentRecords.GetStayedDocumentsAsync([row], ct)).Values.Any(stayed => stayed.Any(document => document.Id == key));

    public async Task<bool> IsReadyAsync(CancellationToken ct = default) =>
        !NightscoutPull.IsUnderWay && await ResolveIfReadyAsync(ct) is not null;

    public async Task<bool?> HoldsAnothersAsync(string key, CancellationToken ct = default) =>
        await ResolveIfReadyAsync(ct) is { } config && await FindOwnAsync(config, key, ct) is { } held
            ? held.Any(copy => !IsWritten(copy, key))
            : null;

    public async Task<bool?> HoldsAsync(string key, CancellationToken ct = default) =>
        await ResolveIfReadyAsync(ct) is { } config && Valid(await FindOwnAsync(config, key, ct)) is { } held ? held.Count > 0 : null;

    /// <summary><paramref name="documents"/> without those an app deleted over v3, which upstream keeps with <c>isValid: false</c>.</summary>
    private static IReadOnlyList<UpstreamCopy>? Valid(IReadOnlyList<UpstreamCopy>? documents) =>
        documents is null ? null : [.. documents.Where(document => document.Read<Treatment>().IsValid != false)];

    /// <remarks>
    /// A record that upstream already has a document of is sent as an edit: a new one can join the dose an app took back
    /// while its document stayed. So is a dose sent as another event that upstream holds in the document of another app,
    /// since an app can send one upload to both sites. Any other dose that upstream holds so is not sent, but for what
    /// that document lacks of it (<see cref="AddNotHeldAsync"/>).
    /// </remarks>
    public override async Task OnCreatedAsync(IReadOnlyList<Treatment> items, CancellationToken ct = default)
    {
        if (NightscoutPull.IsUnderWay || items.Count == 0 || await ResolveIfReadyAsync(ct) is null)
            return;

        var sent = await sentRecords.GetSentRowsAsync([.. items.SelectMany(RowsOf).Distinct()], ct);
        var copied = await sentRecords.GetRowsWithLiveCopiesAsync([.. items.Where(IsDose).SelectMany(RowsOf).Distinct()], ct);
        var copies = items.Where(item => IsDose(item) && !RowsOf(item).Any(sent.Contains) && RowsOf(item).Any(copied.Contains)).ToList();
        // First, since lookups that fail open the circuit breaker.
        await OnCreatedAsync([.. items.Except(copies)], item => RowsOf(item).Any(sent.Contains), ct);

        var creates = new List<Treatment>();
        var edits = new HashSet<Treatment>(ReferenceEqualityComparer.Instance);
        var read = new Dictionary<string, IReadOnlyList<UpstreamCopy>?>();
        foreach (var item in copies)
            await AddNotHeldAsync(item, creates, edits, read, ct);
        await OnCreatedAsync([.. creates, .. edits], edits.Contains, ct);
    }

    private static bool IsDose(Treatment item) => item.HasDoseBeside || item.Insulin is > 0 || item.Carbs is > 0;

    private static readonly MatchCriteria Tolerances = new();

    /// <summary>
    /// Adds what upstream lacks of <paramref name="item"/>, a new dose that Nocturne counts as one with another copy of it:
    /// to <paramref name="creates"/> what goes in a document of its own, and to <paramref name="edits"/> what goes onto the
    /// document that holds the doses without the rest. One whose document could not be read, or holds another amount, is sent whole, since
    /// nothing says that upstream has it.
    /// </summary>
    private async Task AddNotHeldAsync(
        Treatment item, List<Treatment> creates, HashSet<Treatment> edits,
        Dictionary<string, IReadOnlyList<UpstreamCopy>?> read, CancellationToken ct)
    {
        if (item.HasDoseBeside)
        {
            var held = await AsHeldUpstreamAsync(item, ct);
            if (held.Whole.LegacyId != item.LegacyId)
                edits.Add(item);
            else
                creates.Add(held.Whole);
            return;
        }

        var ofRecord = item.RecordId is { } row ? await FindHeldCopyAsync(row, ct, read) : null;
        var ofCarbs = item.CarbsRecordId is { } carbs ? await FindHeldCopyAsync(carbs, ct, read) : null;
        var hasInsulin = item.Insulin is > 0;
        var hasCarbs = item.Carbs is > 0;
        var insulinIsHeld = hasInsulin && Holds(ofRecord, t => t.Insulin, item.Insulin, Tolerances.InsulinTolerance);
        // Equal carbs in the document of the bolus can be others.
        var withCarbs = item.CarbsRecordId is not { } half
            || (ofRecord is not null && (await sentRecords.GetLiveRowsUnderAsync(ofRecord.Key, ct)).ContainsKey(half)) ? ofRecord : ofCarbs;
        var carbsAreHeld = hasCarbs && Holds(withCarbs, t => t.Carbs, item.Carbs, Tolerances.CarbsTolerance);
        if (!insulinIsHeld && !carbsAreHeld)
        {
            creates.Add(item);
        }
        else if (insulinIsHeld == hasInsulin && carbsAreHeld == hasCarbs)
        {
            if (BringsMore() || Brings(t => t.Notes) || Brings(t => t.Fat) || Brings(t => t.Protein))
                edits.Add(item);
        }
        else if (!insulinIsHeld)
        {
            var bolus = item.ShallowCopy();
            (bolus.Carbs, bolus.Fat, bolus.Protein) = (null, null, null);
            creates.Add(bolus);
        }
        else if (item.CarbsRecordId is { } missing && !BringsMore())
        {
            var alone = await OwnCarbsOfAsync(item, missing, ct);
            alone.Notes = item.Notes;
            creates.Add(alone);
        }
        else
        {
            edits.Add(item);
        }

        // What a document that holds the dose can still lack.
        bool BringsMore() => Brings(t => ExtendedBolusPart.Of(t)) || Brings(t => t.Glucose) || Brings(t => t.BolusCalc);

        bool Brings(Func<Treatment, object?> part) =>
            part(item) is not (null or "")
            && new[] { ofRecord, ofCarbs }.SelectMany(copy => copy?.Documents ?? []).All(document => part(document.Read<Treatment>()) is null or "");

        static bool Holds(HeldCopy? copy, Func<Treatment, double?> amountOf, double? amount, double tolerance) =>
            copy?.Documents?.Any(document => amountOf(document.Read<Treatment>()) is { } held && PumpStep.Within(held, amount!.Value, tolerance)) == true;
    }

    public override Task OnCreatedAsync(Treatment item, CancellationToken ct = default) => OnCreatedAsync([item], ct);

    private static IEnumerable<Guid> RowsOf(Treatment treatment) =>
        (treatment.CarriedRows ?? []).Concat(new[] { treatment.RecordId, treatment.CarbsRecordId }.OfType<Guid>());

    public override async Task OnUpdatedAsync(Treatment item, CancellationToken ct = default)
    {
        if (!NightscoutPull.IsUnderWay && await ResolveIfReadyAsync(ct) is { } config)
            await WriteHeldAsync(config, await AsHeldUpstreamAsync(item, ct), [], ct);
    }

    private async Task<bool> WriteHeldAsync(
        NightscoutConnectorConfiguration config, AsHeld held, IReadOnlyCollection<SentDocument> absorbed, CancellationToken ct)
    {
        if (held.Left is { } left)
            absorbed = [.. absorbed, new SentDocument(left, IsNocturnes: true)];
        if (held.Carbs is not { } carbs)
            return await WriteAbsorbingAsync(config, held.Whole, absorbed, ct, held.Left);

        var key = LegacyIdCase.Stored(carbs.LegacyId ?? carbs.Id);
        // A v1 edit gives carbs entered over v4 the legacy id of their meal, where a delete of them looks for their document.
        IReadOnlyCollection<SentDocument> before = carbs.LegacyId is null ? [] : [new SentDocument(carbs.Id!, IsNocturnes: true)];
        return await WriteAbsorbingAsync(config, carbs, before, ct)
            && await WriteAbsorbingAsync(config, held.Whole, [.. absorbed.Where(document => LegacyIdCase.Stored(document.Id) != key)], ct, held.Left);
    }

    /// <remarks>
    /// In that order, so a failure between the two leaves both documents, and the next edit that absorbs the one left
    /// behind removes it. The exception is a document of the same time and event type under a string <c>_id</c>, as up to 15.0.6
    /// a POST stores it, which is removed first: there a POST upserts onto it and is refused for the <c>_id</c> it
    /// would change. The identifier of a document cannot be changed
    /// instead, since from 15.0.7 a PUT finds the document to replace by the identifier it carries.
    /// </remarks>
    public async Task<bool> AbsorbAsync(Treatment treatment, IReadOnlyCollection<SentDocument> absorbed, CancellationToken ct = default)
    {
        if (NightscoutPull.IsUnderWay || await ResolveIfReadyAsync(ct) is not { } config)
            return false;

        var held = await AsHeldUpstreamAsync(treatment, ct);
        treatment = held.Whole;
        if (treatment is { StaysUnderItsId: true, LegacyId: { } ownKey })
        {
            if (await FindOwnAsync(config, ownKey, ct) is not { } own)
                return false;
            if (own.Count == 0)
                return true;
        }

        return await WriteHeldAsync(config, held, absorbed, ct);
    }

    /// <summary>
    /// Writes <paramref name="treatment"/> in place of the documents <paramref name="absorbed"/> names and of those that
    /// stayed for the records it carries alone (<see cref="IWriteBackSentRecords.GetStayedDocumentsAsync"/>). So whatever
    /// writes such a record next removes one that an earlier send, lost or refused, had left. The document of the treatment
    /// itself, under the key <paramref name="left"/>, comes back when the write is refused.
    /// </summary>
    private async Task<bool> WriteAbsorbingAsync(
        NightscoutConnectorConfiguration config, Treatment treatment, IReadOnlyCollection<SentDocument> absorbed, CancellationToken ct,
        string? left = null)
    {
        Guid[] rows = [.. RowsOf(treatment).Distinct()];
        if (rows.Length > 0 && !treatment.StaysUnderItsId)
            absorbed = [.. absorbed.Union((await sentRecords.GetStayedDocumentsAsync(rows, ct)).Values.SelectMany(stayed => stayed))];

        var copies = new List<(string Key, List<UpstreamCopy> Held, IReadOnlyList<string>? SplitCarbs)>();
        // The treatment may be written onto one of them, held under the id of another copy of it.
        var own = UpstreamIdentityJson.TreatmentWireKey(treatment);
        foreach (var document in absorbed.Where(document => LegacyIdCase.Stored(document.Id) != LegacyIdCase.Stored(treatment.LegacyId)
                     && MongoObjectId.Coerce(document.Id) != own))
        {
            if (await FindOwnAsync(config, document.Id, ct) is not { } held)
                return false;

            var carbsForms = WriteBackCarbsForms(document.Id);
            if (await FindAsync(config, IdentifierQuery($"{Endpoint}.json", carbsForms), ct) is not { } split)
                return false;
            foreach (var copy in held)
            {
                if (await HoldsAnothersPartAsync(config, copy.Read<Treatment>(), [treatment], document.Id, rows, ct))
                    return false;
            }

            copies.Add((
                document.Id, [.. held.Where(copy => !document.IsNocturnes || IsWritten(copy, document.Id))],
                split.Count > 0 ? carbsForms : null));
        }

        var whole = new List<UpstreamCopy>();
        foreach (var (key, held, _) in copies)
        {
            foreach (var copy in held.Where(IsInItsWay).ToList())
            {
                if (!await RemoveAsync(config, copy, ct))
                    return false;
                held.Remove(copy);
                if (key == left)
                    whole.Add(copy);
            }
        }

        if (!await SendUpdatedAsync(config, treatment, ct))
        {
            // The document of the treatment itself, where the others can hold what was taken out.
            foreach (var copy in whole)
                await PutBackAsync(config, copy, ct);
            return false;
        }

        await AfterWrittenAsync(config, [treatment], ct);
        foreach (var (key, held, splitCarbs) in copies)
        {
            await sentRecords.RecordRemovalAsync(
                key,
                async () =>
                {
                    var removed = true;
                    foreach (var copy in held)
                        removed &= await RemoveAsync(config, copy, ct);
                    return removed & (splitCarbs is null || await RemoveAsync(config, splitCarbs, ct));
                },
                ct);
        }

        return true;

        bool IsInItsWay(UpstreamCopy copy) =>
            copy.IsStringId && Mills(copy.CreatedAt) == treatment.Mills && copy.Read<Treatment>().EventType == treatment.EventType;
    }

    /// <summary>Whether write-back created <paramref name="copy"/>, held of the record <paramref name="key"/> names.</summary>
    private static bool IsWritten(UpstreamCopy copy, string key) =>
        copy.Identifier is { } identifier && WrittenForms(new Treatment { LegacyId = key }).Contains(identifier);

    /// <summary>Every document upstream holds of the record <paramref name="key"/> names, under any form it may have gone as.</summary>
    /// <returns>Null when upstream could not say.</returns>
    private async Task<IReadOnlyList<UpstreamCopy>?> FindOwnAsync(NightscoutConnectorConfiguration config, string key, CancellationToken ct)
    {
        var held = new List<UpstreamCopy>();
        foreach (var form in new[] { MongoObjectId.Coerce(key), key }.OfType<string>().Distinct(StringComparer.Ordinal))
        {
            if (await FindHeldAsync(config, form, _ => false, ct) is not { } found)
                return null;

            foreach (var copy in found)
            {
                if (held.All(h => h.Id != copy.Id))
                    held.Add(copy);
            }
        }

        return held;
    }

    /// <remarks>
    /// The copies of a legacy id other than <paramref name="deleted"/>'s, such as the other half of a
    /// meal whose halves hold different ones, are found by that id alone.
    /// </remarks>
    public async Task DeleteUpstreamAsync(Treatment deleted, IReadOnlyCollection<SentDocument> documents, CancellationToken ct = default)
    {
        try
        {
            if (NightscoutPull.IsUnderWay || documents.Count == 0 || await ResolveIfReadyAsync(ct) is not { } config)
                return;

            foreach (var document in documents.Distinct())
                await sentRecords.RecordRemovalAsync(document.Id, () => RemoveDocumentAsync(config, deleted, document, ct), ct);
        }
        catch (UnusableConnectorAddressException ex)
        {
            LogNotSent(ex, HttpMethod.Delete);
        }
        catch (Exception ex) when (ConnectorFaults.IsStoreFailure(ex, ct))
        {
            LogNotSent(ex, HttpMethod.Delete);
        }
    }

    private async Task<bool> RemoveDocumentAsync(
        NightscoutConnectorConfiguration config, Treatment deleted, SentDocument document, CancellationToken ct)
    {
        var written = document.Id == deleted.LegacyId ? deleted : new Treatment { LegacyId = document.Id };
        var removed = true;
        // An identifier query with no forms would match every treatment upstream.
        if (WrittenForms(written) is { Count: > 0 } forms)
        {
            if (LeavesPartsOut(config))
            {
                if (await FindAsync(config, IdentifierQuery($"{Endpoint}.json", forms), ct) is not { } own)
                    return false;
                foreach (var copy in own)
                {
                    if (await HoldsAnothersPartAsync(config, copy.Read<Treatment>(), [], document.Id, [], ct))
                        return false;
                }
            }

            await RemoveSplitCopiesAsync(config, written, carriesCarbs: false, ct);
            removed = await RemoveAsync(config, forms, ct);
        }

        if (document.IsNocturnes)
            return removed;
        if (await FindOwnAsync(config, document.Id, ct) is not { } held)
            return false;

        foreach (var copy in held)
            removed &= !await HoldsAnothersPartAsync(config, copy.Read<Treatment>(), [], document.Id, [], ct) && await RemoveAsync(config, copy, ct);
        return removed;
    }

    /// <summary>Whether the connector stores only some kinds of the records of a treatment, so a document can hold others.</summary>
    private static bool LeavesPartsOut(NightscoutConnectorConfiguration config) =>
        !NightscoutTreatmentSwitches.All.All(config.IsDataTypeEnabled);

    /// <summary>
    /// The forms of <see cref="UpstreamIdentityJson.TreatmentWireForms"/> only write-back puts in an
    /// <c>identifier</c>, with those of the carbs it splits off a meal
    /// (<see cref="WriteBackCarbsForms"/>). The legacy id in any spelling, unless it is
    /// already the wire key, is left out: it is the uploader's own id, which from 15.0.7 Nightscout keeps
    /// as the <c>identifier</c> of the copy that uploader sent it.
    /// </summary>
    private static IReadOnlyList<string> WrittenForms(Treatment treatment)
    {
        var key = UpstreamIdentityJson.TreatmentWireKey(treatment);
        var forms = UpstreamIdentityJson.TreatmentWireForms(treatment)
            .Where(form => form == key || treatment.LegacyId is null || !LegacyIdCase.NamesUpstream(form, treatment.LegacyId));
        if (treatment.LegacyId is { Length: > 0 } legacyId)
            forms = forms.Concat(WriteBackCarbsForms(legacyId));
        return [.. forms.Distinct(StringComparer.Ordinal)];
    }

    protected override async Task<IReadOnlyList<Treatment>> PrepareAsync(
        NightscoutConnectorConfiguration config, IReadOnlyList<Treatment> batch, CancellationToken ct)
    {
        var sent = new List<Treatment>(batch.Count);
        foreach (var item in await base.PrepareAsync(config, batch, ct))
            sent.AddRange(await SplitAsync(config, item, ct));
        return sent;
    }

    protected override async Task AfterWrittenAsync(
        NightscoutConnectorConfiguration config, IReadOnlyList<Treatment> items, CancellationToken ct)
    {
        foreach (var item in items.Where(i => PreBolusSplit.ForWriteBack(i).Count == 1))
            await RemoveSplitCopiesAsync(config, item, carriesCarbs: item.Carbs is not null, ct);

        await base.AfterWrittenAsync(config, items, ct);
    }

    protected override IEnumerable<WriteBackSentRecord> SentRecords(Treatment item) =>
        [
            item.IsHalfOfItsId
                ? new(null, item.RecordId, [Sent(item, IsEdit(item)), WriteBackFingerprint.UnsentHalf]) { Rows = item.CarriedRows ?? [] }
                : new(item.LegacyId, item.RecordId, [.. PreBolusSplit.ForWriteBack(item).Select(document => Sent(document, IsEdit(item)))])
                {
                    Rows = item.CarriedRows,
                },
        ];

    /// <summary>
    /// The fingerprint a row keeps of <paramref name="document"/>. An edit of a record that keeps no fields takes those
    /// of the document it replaces (<see cref="Replacement"/>), which are not known when it is kept.
    /// </summary>
    private static string Sent(Treatment document, bool edit) =>
        edit && (!document.KeepsUploadedRest || document.LeavesThere is not null) ? KeptFieldsFingerprint.Without(AsPulled(document)) : AsPulled(document);

    /// <summary>
    /// The <see cref="WriteBackFingerprint"/> of <paramref name="document"/> as it is sent and read back:
    /// written with <see cref="UpstreamIdentityJson.Options"/>, which every send uses, and read with
    /// <see cref="UpstreamIdentityJson.ReadOptions"/>, which the connector's pull reads with.
    /// </summary>
    internal static string AsPulled(Treatment document) =>
        WriteBackFingerprint.Of(JsonSerializer.Deserialize<Treatment>(
            JsonSerializer.Serialize(document, UpstreamIdentityJson.Options), UpstreamIdentityJson.ReadOptions)!);

    /// <summary>
    /// Up to 15.0.6 the POST of the carbs record a v1 POST split off a meal upserts by time onto the
    /// carbs write-back split off the meal when it was one record, and is refused for the <c>_id</c>
    /// it would change. That document is removed, as the update of the meal's bolus that follows would
    /// remove it. From 15.0.7 the POST is matched by its identifier and is not refused. Any other
    /// refusal clears nothing.
    /// </summary>
    protected override async Task<bool> ClearRefusalAsync(
        NightscoutConnectorConfiguration config, IReadOnlyList<Treatment> batch, string refusal, CancellationToken ct)
    {
        if (!IsImmutableIdRefusal(refusal))
            return false;

        var cleared = false;
        foreach (var mealId in batch.Select(t => t.PreBolusMealId).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            var carbsForms = WriteBackCarbsForms(mealId);
            if (await FindAsync(config, IdentifierQuery($"{Endpoint}.json", carbsForms), ct) is { Count: > 0 })
                cleared |= await RemoveAsync(config, carbsForms, ct);
        }

        return cleared;
    }

    /// <summary>MongoDB's ImmutableField error: an update that would change a stored document's <c>_id</c>.</summary>
    private const int ImmutableFieldCode = 66;

    /// <summary>
    /// Whether a refused POST carries <see cref="ImmutableFieldCode"/>. 15.0.6 answers
    /// <c>{status: 500, message: 'Mongo Error', description: err}</c>, <c>err</c> being the driver's
    /// error, or an array of one per refused document for an array POST. Serialized, a driver error
    /// keeps only <c>driver</c>, <c>name</c>, <c>index</c> and <c>code</c>, so the code is all there is
    /// to match.
    /// </summary>
    private static bool IsImmutableIdRefusal(string refusal)
    {
        try
        {
            using var document = JsonDocument.Parse(refusal);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("description", out var description))
                return false;

            return description.ValueKind == JsonValueKind.Array
                ? description.EnumerateArray().Any(HasImmutableFieldCode)
                : HasImmutableFieldCode(description);
        }
        catch (JsonException)
        {
            return false;
        }

        static bool HasImmutableFieldCode(JsonElement error) =>
            error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("code", out var code)
            && code.ValueKind == JsonValueKind.Number
            && code.TryGetInt32(out var value)
            && value == ImmutableFieldCode;
    }

    /// <summary>
    /// The <see cref="UpstreamIdentityJson.TreatmentWireForms"/> of each id the carbs write-back splits off the
    /// meal <paramref name="legacyId"/> may have gone upstream under (<see cref="PreBolusSplit.WriteBackCarbsIdLookupForms"/>),
    /// the current one first.
    /// </summary>
    private static IReadOnlyList<string> WriteBackCarbsForms(string legacyId) =>
        [.. PreBolusSplit.WriteBackCarbsIdLookupForms(legacyId)
            .SelectMany(carbsId => UpstreamIdentityJson.TreatmentWireForms(new Treatment { Id = carbsId }))
            .Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// <see cref="PreBolusSplit.ForWriteBack"/> of <paramref name="item"/>. The split-off carbs go to
    /// the slot an earlier write-back's split copy (<see cref="PreBolusSplitCopy"/>) holds, and up to
    /// 15.0.6 a POST there upserts onto that copy, refused for the <c>_id</c> it would change, so the
    /// copy is removed first. If the carbs then fail to go, upstream lacks them until the next edit.
    /// </summary>
    private async Task<IReadOnlyList<Treatment>> SplitAsync(
        NightscoutConnectorConfiguration config, Treatment item, CancellationToken ct)
    {
        var halves = PreBolusSplit.ForWriteBack(item);
        if (halves.Count == 2)
            await RemoveSplitCopiesAsync(config, item, carriesCarbs: true, ct);
        return halves;
    }

    /// <param name="config">The upstream.</param>
    /// <param name="item">The meal.</param>
    /// <param name="carriesCarbs">
    /// Whether the write carries the carbs of the meal. When it does not, a copy Nocturne stores carbs of stays: nothing else
    /// holds them.
    /// </param>
    /// <param name="ct">Cancels the operation.</param>
    private async Task RemoveSplitCopiesAsync(
        NightscoutConnectorConfiguration config, Treatment item, bool carriesCarbs, CancellationToken ct)
    {
        if (PreBolusSplitCopy.CreatedAt(item) is not { } createdAt)
            return;

        var found = await ExchangeAsync(config, HttpMethod.Get, PreBolusSplitCopy.Query(Endpoint, item, createdAt), ct);
        if (found is null)
            return;

        foreach (var id in PreBolusSplitCopy.Ids(found, item, createdAt))
        {
            if (!carriesCarbs && (await sentRecords.GetLiveRowsUnderAsync(id, ct)).Count > 0)
                continue;
            await ExchangeAsync(config, HttpMethod.Delete, $"{Endpoint}/{Uri.EscapeDataString(id)}", ct);
        }
    }

    /// <remarks>
    /// The identifier lookup also asks for the carbs an earlier write-back split off the meal
    /// (<see cref="WriteBackCarbsForms"/> of its legacy id), which only write-back sends.
    /// Once the bolus is accepted, an edit that stops the split removes them, and one that keeps it
    /// writes them in place as any edit is, onto the copy held under any of those forms. Up to 15.0.6 a copy held under its identifier as its
    /// <c>_id</c> is written by a POST that upserts by time, which a moved time turns into a refused
    /// insert, so such a copy is removed and its carbs created again.
    /// </remarks>
    protected override async Task<bool> SendEditAsync(
        NightscoutConnectorConfiguration config, Treatment item, CancellationToken ct)
    {
        var halves = PreBolusSplit.ForWriteBack(item);
        if (item.LegacyId is not { Length: > 0 } legacyId)
            return await SendHalfAsync(config, item, halves[0], null, null, ct);

        var carbsForms = WriteBackCarbsForms(legacyId);
        var forms = UpstreamIdentityJson.TreatmentWireForms(halves[0]);
        if (await FindAsync(config, IdentifierQuery($"{Endpoint}.json", [.. forms, .. carbsForms]), ct) is not { } found
            || !await SendHalfAsync(config, item, halves[0], found, forms, ct))
            return false;

        var carbsCopy = Preferred(found, carbsForms);
        if (halves.Count == 1)
            return carbsCopy is null || await RemoveAsync(config, carbsForms, ct);

        // Only now, since the first half is not sent when its document holds a part that is not Nocturne's to change.
        await RemoveSplitCopiesAsync(config, item, carriesCarbs: true, ct);
        if (carbsCopy is { } held && held.Id == held.Identifier && Mills(held.CreatedAt) != halves[1].Mills)
        {
            if (!await RemoveAsync(config, carbsForms, ct))
                return false;
            found = [];
        }

        return await SendHalfAsync(config, item, halves[1], found, carbsForms, ct);
    }

    /// <summary>
    /// Removes the copies held under any of <paramref name="identifiers"/>, by a query: up to 15.0.6
    /// one may be held under a string <c>_id</c>, which <c>DELETE /treatments/:id</c> casts to an ObjectId.
    /// </summary>
    private async Task<bool> RemoveAsync(NightscoutConnectorConfiguration config, IReadOnlyList<string> identifiers, CancellationToken ct)
        => await ExchangeAsync(config, HttpMethod.Delete, IdentifierQuery(Endpoint, identifiers), ct) is not null;

    private static long? Mills(string? createdAt) =>
        DateTimeOffset.TryParse(createdAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at.ToUnixTimeMilliseconds()
            : null;

    /// <summary>
    /// Writes <paramref name="item"/>, the whole of <paramref name="edited"/> or one half of it, onto the
    /// copy held under the earliest of <paramref name="forms"/>
    /// (null for <see cref="UpstreamIdentityJson.TreatmentWireForms"/> of it) that
    /// <paramref name="byIdentifier"/> holds, looked up under them when it is null.
    /// </summary>
    private async Task<bool> SendHalfAsync(
        NightscoutConnectorConfiguration config,
        Treatment edited,
        Treatment item,
        IReadOnlyList<UpstreamCopy>? byIdentifier,
        IReadOnlyList<string>? forms,
        CancellationToken ct)
    {
        if (UpstreamIdentityJson.TreatmentWireKey(item) is not { } key)
            return await SendAsync(config, HttpMethod.Post, new[] { item }, SerializerOptions, ct);

        forms ??= UpstreamIdentityJson.TreatmentWireForms(item);
        if ((byIdentifier ?? await FindAsync(config, IdentifierQuery($"{Endpoint}.json", forms), ct)) is not { } copies)
            return false;

        if (Preferred(copies, forms) is { } copy)
        {
            var identifier = copy.Identifier!;
            if (!await ReplacesAsync(config, edited, item, copy, ct))
                return false;
            // A read serves an ObjectId as lowercase hex, so any other _id is a string.
            if (!MongoObjectId.IsObjectId(copy.Id))
                return await PostAsync(config, item, copy, copy.Id, identifier, ct);

            if (copy.Id == identifier)
            {
                if (await FindAsync(config, IdQuery(copy.Id), ct) is not { } underObjectId)
                    return false;
                if (underObjectId.Count == 0)
                    return await RewriteAsync(config, item, copy, ct);
            }

            return await PutAsync(config, item, copy, copy.Id, identifier, ct);
        }

        if (await FindAsync(config, IdQuery(key), ct) is not { } byId)
            return false;
        if (byId.FirstOrDefault() is { } original)
        {
            if (!await ReplacesAsync(config, edited, item, original, ct))
                return false;
            return await PutAsync(config, item, original, key, original.Identifier, ct);
        }

        if (item.LegacyId is { Length: > 0 } legacyId)
        {
            if (await FindAsync(config, StringIdQuery(legacyId), ct) is not { } byStringId)
                return false;
            if (byStringId.FirstOrDefault(c => LegacyIdCase.NamesUpstream(c.Id, legacyId)) is { } imported)
            {
                if (!await ReplacesAsync(config, edited, item, imported, ct))
                    return false;
                // Up to 15.0.6 a POST by an app that gave the document this id stored it as a string.
                if (MongoObjectId.IsObjectId(legacyId))
                    return await RewriteAsync(config, item, imported, ct, isAnothers: true);
                return await PostAsync(config, item, imported, imported.Id, imported.Identifier ?? imported.Id, ct);
            }
        }

        return await SendCreateAsync(config, new[] { UpstreamIdentityJson.Payload(item, key, key) }, [item], null, ct);
    }

    /// <summary>
    /// Notes that <paramref name="edited"/>, or its half <paramref name="item"/>, takes the place of
    /// <paramref name="copy"/>, and gives both the values of it they would lose (<see cref="UploadedRest.TakeLost"/>), so
    /// the fingerprint the rows keep is of the document as it goes.
    /// </summary>
    /// <returns>False, and nothing is to be sent, when the copy holds a part Nocturne never stored (<see cref="HoldsAnothersPartAsync"/>).</returns>
    private async Task<bool> ReplacesAsync(
        NightscoutConnectorConfiguration config, Treatment edited, Treatment item, UpstreamCopy copy, CancellationToken ct)
    {
        var replaced = copy.Read<Treatment>();
        UploadedRest.TakeLost(item, replaced);
        if (!ReferenceEquals(edited, item))
            UploadedRest.TakeLost(edited, replaced);
        if (await HoldsAnothersPartAsync(config, replaced, [item, edited], edited.LegacyId, [.. RowsOf(edited)], ct))
            return false;

        await ReplacesAsync(edited, WriteBackFingerprint.Of(replaced), ct);
        return true;
    }

    /// <param name="Switch">The switch the connector stores the part by.</param>
    /// <param name="In">What a document holds of the part, or null for one without it.</param>
    /// <param name="Kinds">The kinds of record that hold the part here, that of the switch first.</param>
    private sealed record DocumentPart(SyncDataType Switch, Func<Treatment, object?> In, params Type[] Kinds);

    /// <summary>
    /// The parts a write can change in a document or take out of it. One told by its event type is lost to a write of
    /// another type.
    /// </summary>
    private static readonly DocumentPart[] DocumentParts =
    [
        new(SyncDataType.Boluses,
            t => t.Insulin is > 0 || ExtendedBolusPart.Of(t) is not null ? (t.Insulin, ExtendedBolusPart.Of(t)) : null, typeof(Bolus), typeof(TempBasal)),
        new(SyncDataType.Boluses,
            t => TreatmentTypes.IsTempBasal(t.EventType) ? (t.Absolute, t.Percent, t.Duration) : null, typeof(TempBasal)),
        new(SyncDataType.CarbIntake,
            t => t.Carbs is > 0 || t.Fat is > 0 || t.Protein is > 0 ? (t.Carbs ?? 0, t.Fat ?? 0, t.Protein ?? 0) : null, typeof(CarbIntake)),
        new(SyncDataType.Notes,
            t => string.IsNullOrWhiteSpace(t.Notes) ? null : t.Notes.Trim(), typeof(Note), typeof(DeviceEvent), typeof(ProfileActivation), typeof(StateSpan)),
        new(SyncDataType.ManualBG, t => TreatmentTypes.Is(t.EventType, TreatmentTypes.BgCheck) ? t.Glucose ?? 0 : null, typeof(BGCheck)),
        new(SyncDataType.BolusCalculations, t => TreatmentTypes.Is(t.EventType, TreatmentTypes.BolusWizard) ? true : null, typeof(BolusCalculation)),
        new(SyncDataType.DeviceEvents,
            t => t.EventType is { } type && TreatmentTypeMaps.DeviceEventTypeMap.TryGetValue(type.Trim(), out var deviceEvent) ? deviceEvent : null,
            typeof(DeviceEvent)),
        new(SyncDataType.Profiles,
            t => TreatmentTypes.Is(t.EventType, TreatmentTypes.ProfileSwitch) ? (t.Profile, t.Percentage, t.Timeshift, t.Duration) : null,
            typeof(ProfileActivation)),
    ];

    /// <summary>
    /// Whether to write <paramref name="written"/> in the place of <paramref name="document"/>, or to delete it when nothing
    /// is, would change a part of it that is not Nocturne's to change:
    /// <list type="bullet">
    /// <item>One whose switch is off. Nocturne does not read it, so what it stores can be older than what the source has,
    /// or nothing. The write may carry it only as the document has it, at the time it is at.</item>
    /// <item>One that would be lost and that Nocturne never stored, so nobody took it out here: its switch was off, or the
    /// source added it since the last pull.</item>
    /// </list>
    /// The change then stays here alone, as one that upstream refused does. A document that Nocturne sent and the source has
    /// not changed since holds only what Nocturne put there, also of a record that is stored under another id.
    /// </summary>
    private async Task<bool> HoldsAnothersPartAsync(
        NightscoutConnectorConfiguration config, Treatment document, IReadOnlyCollection<Treatment> written, string? key,
        IReadOnlyCollection<Guid> rows, CancellationToken ct)
    {
        var moves = written.Count > 0 && Mills(document.CreatedAt) is { } at && !written.Any(w => w.Mills == at);
        var off = DocumentParts.Where(part => !config.IsDataTypeEnabled(part.Switch)
            && (!IsAsIn(part) || (moves && part.In(document) is not null))).ToList();
        var lost = DocumentParts.Where(part => part.In(document) is not null && !written.Any(w => part.In(w) is not null)).ToList();
        if (off.Count == 0 && lost.Count == 0)
            return false;

        var stored = await sentRecords.GetEverStoredAsync(key, rows, ct);
        // The text of a span or an event is its own, whose switch is another.
        off.RemoveAll(part => part.Kinds.Skip(1).Any(kind => part.Switch == SyncDataType.Notes && stored.Kinds.Contains(kind)));
        // The carbs of a calculation without insulin are stored with it alone.
        lost.RemoveAll(part => part.Kinds.Any(stored.Kinds.Contains)
            || (part.Switch == SyncDataType.CarbIntake && document.Insulin is not > 0 && stored.Kinds.Contains(typeof(BolusCalculation))));
        if ((off.Count == 0 && lost.Count == 0) || stored.IsSent(document))
            return false;

        logger.LogInformation("Left a treatment as it is at Nightscout: the change would reach a part of it that Nocturne does not store");
        return true;

        bool IsAsIn(DocumentPart part) =>
            written.Count == 0 ? part.In(document) is null : written.Any(w => Equals(part.In(w), part.In(document)));
    }

    /// <summary>
    /// Writes <paramref name="item"/> onto <paramref name="copy"/>, held under its identifier as a string <c>_id</c>.
    /// If the POST that follows a removal then fails, the document is put back, if upstream takes it. One of Nocturne's is not
    /// when the edit has no carbs: it can hold those that were taken out, and upstream lacks the treatment until its next edit.
    /// </summary>
    private async Task<bool> RewriteAsync(
        NightscoutConnectorConfiguration config, Treatment item, UpstreamCopy copy, CancellationToken ct, bool isAnothers = false)
    {
        var moved = Mills(copy.CreatedAt) != item.Mills || copy.Read<Treatment>().EventType != item.EventType;
        if (moved && !await RemoveAsync(config, copy.AsStringId(), ct))
            return false;
        if (await PostAsync(config, item, copy, copy.Id, copy.Identifier ?? copy.Id, ct))
            return true;

        if (moved && (isAnothers || item.Carbs is > 0))
            await PutBackAsync(config, copy, ct);
        return false;
    }

    /// <summary>Stores <paramref name="copy"/>, which was removed for a write that upstream then refused, as it was.</summary>
    private async Task PutBackAsync(NightscoutConnectorConfiguration config, UpstreamCopy copy, CancellationToken ct)
    {
        var original = JsonObject.Create(copy.Json)!;
        // Nightscout would split it again, and write over the carbs of the first time.
        original.Remove("preBolus");
        await SendAsync(config, HttpMethod.Post, new[] { original }, null, ct);
    }

    private Task<bool> PostAsync(
        NightscoutConnectorConfiguration config, Treatment item, UpstreamCopy replaced, string id, string identifier, CancellationToken ct)
        => SendAsync(config, HttpMethod.Post, new[] { Replacement(item, replaced, id, identifier) }, null, ct);

    private Task<bool> PutAsync(
        NightscoutConnectorConfiguration config, Treatment item, UpstreamCopy replaced, string id, string? identifier, CancellationToken ct)
        => SendAsync(config, HttpMethod.Put, Replacement(item, replaced, id, identifier), null, ct);

    /// <summary>
    /// <paramref name="item"/> as the document that takes the place of <paramref name="replaced"/>, with the fields it
    /// would lose (<see cref="UploadedRest.LostBy"/>).
    /// </summary>
    private static JsonObject Replacement(Treatment item, UpstreamCopy replaced, string id, string? identifier)
    {
        var payload = UpstreamIdentityJson.Payload(item, id, identifier);
        KeepUploaderFields(payload, UploadedRest.LostBy(item, replaced.Read<Treatment>()));
        return payload;
    }

    /// <summary>The copy held under the earliest of <paramref name="forms"/> any copy is held under.</summary>
    private static UpstreamCopy? Preferred(IReadOnlyList<UpstreamCopy> copies, IReadOnlyList<string> forms) =>
        forms.Select(form => copies.FirstOrDefault(c => c.Identifier == form)).FirstOrDefault(c => c is not null);
}
