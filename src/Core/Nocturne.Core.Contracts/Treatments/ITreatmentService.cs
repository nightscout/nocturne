using System.Text.Json;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Treatments;

/// <summary>
/// Domain service for treatment operations with WebSocket broadcasting
/// </summary>
public interface ITreatmentService
{
    /// <summary>
    /// Get a page of treatments, of those the MongoDB query <paramref name="find"/> selects when it is given
    /// </summary>
    Task<IEnumerable<Treatment>> GetTreatmentsAsync(
        string? find = null,
        int? count = null,
        int? skip = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>As <see cref="GetTreatmentsAsync(string, int?, int?, CancellationToken)"/> without a filter</summary>
    Task<IEnumerable<Treatment>> GetTreatmentsAsync(
        int count,
        int skip = 0,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The newest treatment of one legacy event type within the window, bounds inclusive, or
    /// <c>null</c>. Only the types Nightscout's dataloader looks up singly are served: a device event
    /// type, and a Profile Switch of zero duration.
    /// </summary>
    Task<Treatment?> GetLatestTreatmentOfTypeAsync(
        string eventType,
        long fromMills,
        long toMills,
        CancellationToken cancellationToken = default
    );

    /// <returns>Treatment if found, null otherwise</returns>
    Task<Treatment?> GetTreatmentByIdAsync(
        string id,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The treatment a write by <paramref name="id"/> changes, or null. It is what <see cref="GetTreatmentByIdAsync"/>
    /// serves, but for an id only the carbs of a meal have: their app knows them by it alone, so it names the carbs
    /// without the bolus that was given with them.
    /// </summary>
    Task<Treatment?> GetTreatmentToEditAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="GetTreatmentToEditAsync"/> for a write that changes only the fields it names and stores the rest as read:
    /// a dose sent as an exercise, a fingerstick or another event is stored as more than one record, and this has the
    /// fields of all of them, under the event type that was sent.
    /// </summary>
    Task<Treatment?> GetWholeTreatmentToEditAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// The upload <paramref name="dose"/> is a part of, as a treatment of <paramref name="eventType"/>, or null when it
    /// stored no record of that type. A treatment that holds a dose and is an exercise, an override or a fingerstick
    /// too is stored as more than one record under one legacy id, and that id reads the dose alone, under the dose's
    /// own type. The answer has the id the create was answered with, that of its own state span or else of the dose. A
    /// span's was modified when either last was. A treatment of <paramref name="eventType"/> itself, or with no dose, is
    /// no part of another.
    /// </summary>
    Task<Treatment?> GetUploadBesideDoseAsync(
        Treatment dose, string? eventType, CancellationToken cancellationToken = default);

    /// <summary>
    /// The upload <paramref name="id"/> names, or null: the values its app sent, under the id of its own record, also where
    /// <see cref="GetTreatmentByIdAsync"/> serves another source's copy of the dose under the id. A repeated upload is
    /// checked against it, replaces it (<see cref="ReplaceTreatmentAsync"/>) and is answered with its id.
    /// </summary>
    Task<Treatment?> GetUploadedTreatmentAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every upload stored at <paramref name="mills"/>, each as <see cref="GetUploadedTreatmentAsync"/> gives it, so one
    /// that reads show another source's copy for is among them.
    /// </summary>
    Task<IReadOnlyList<Treatment>> GetUploadsAtAsync(long mills, CancellationToken cancellationToken = default);

    /// <summary>
    /// The id to reach the treatment <paramref name="id"/> named before an edit of its event type, which writes another
    /// record and so serves it under another id; <paramref name="id"/> itself for every other one.
    /// </summary>
    /// <remarks>
    /// For the classic socket alone, whose clients edit by the id a write acked. A v3 client is told that the old id is
    /// deleted, and may repeat that delete, which must not reach the treatment.
    /// </remarks>
    Task<string> GetCurrentTreatmentIdAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether <paramref name="id"/>, as the client sent it, names a treatment the user deleted, so a save under it
    /// must not bring the treatment back
    /// </summary>
    Task<bool> IsTreatmentDeletedByUserAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// The deleted treatment records and state spans <paramref name="id"/> names, under any key a read
    /// by id resolves.
    /// </summary>
    /// <param name="id">Treatment ID as the client sent it</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    Task<IReadOnlyList<StoredTombstone>> GetTreatmentTombstonesAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Treatments matching <paramref name="query"/>, in the order it asks for.</summary>
    Task<IEnumerable<Treatment>> QueryTreatmentsAsync(TreatmentQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// The treatments of <see cref="GetTreatmentsByRangeAsync"/> that insulin or carbs were recorded for, as it gives
    /// them but for what a dose does not say: their notes, foods, id and stamps are not read. A temp basal is not one of
    /// them. In no order. A caller that asks as of many instants shares the answers, so it may not change one.
    /// </summary>
    Task<IReadOnlyList<Treatment>> GetDosesByRangeAsync(long fromMills, long toMills, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns treatments whose <see cref="Treatment.Mills"/> falls within
    /// <c>[fromMills, toMills]</c>, for the current tenant. Useful for replay or other
    /// point-in-time evaluation needing a stable window that is independent of how many
    /// newer treatments exist for the tenant.
    /// </summary>
    /// <returns>Treatments within the range, newest-first.</returns>
    Task<IReadOnlyList<Treatment>> GetTreatmentsByRangeAsync(
        long fromMills,
        long toMills,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// The id of the stored treatment <see cref="TreatmentFallbackKey"/> (with amounts) matches
    /// <paramref name="treatment"/> to, or <see langword="null"/> when none is stored: Nightscout's
    /// v1 upsert key for a document with neither <c>identifier</c> nor <c>_id</c>. A meal
    /// <see cref="PreBolusSplit"/> changes is read and matched as it is stored
    /// (<see cref="PreBolusSplit.AsStored"/>): a bolus without its carbs, as Nightscout drops a preBolus
    /// meal's carbs before it matches, or a meal with no insulin at its carbs' time. It is also matched
    /// as sent, at its own time, for a meal stored whole; carbs split off another meal are not matched
    /// as a meal stored whole.
    /// </summary>
    /// <param name="treatment">The document sent without an id.</param>
    /// <param name="upload">
    /// Whether it is an upload (a POST), which is of the record its own app stored
    /// (<see cref="TreatmentFallbackKey.OfTheApp"/>) before any other, or an edit (a PUT) of the one reads show.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<string?> FindSameEventIdAsync(Treatment treatment, bool upload, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="FindSameEventIdAsync"/> for each of <paramref name="treatments"/>, read together. A
    /// treatment that matches none has no entry.
    /// </summary>
    Task<IReadOnlyDictionary<Treatment, string>> FindSameEventIdsAsync(
        IReadOnlyCollection<Treatment> treatments, bool upload, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the stored treatment <see cref="FindSameEventIdAsync"/> would match <paramref name="treatment"/>
    /// to, when the caller's history clamp hides it, so a clamped writer re-sending a treatment without an id
    /// stores it once, as an unclamped one does. Answers what the replace served, or <see langword="null"/> when
    /// the caller is not clamped or no hidden treatment that it can replace matches.
    /// </summary>
    /// <param name="treatment">The treatment sent without an id.</param>
    /// <param name="upload">
    /// Whether the replace is an upload (a POST), which claims a stored treatment that names no source or an import
    /// label, as <see cref="ReplaceV1TreatmentAsync"/> does, or an edit (a PUT), which claims none, as
    /// <see cref="UpdateV1TreatmentAsync"/> does.
    /// </param>
    /// <param name="cancellationToken">Cancels the replace.</param>
    Task<Treatment?> ReplaceHiddenSameEventAsync(
        Treatment treatment, bool upload, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether <see cref="ReplaceHiddenSameEventAsync"/> looks for a stored treatment at all: the caller's history clamp
    /// can hide one at the time of <paramref name="treatment"/>. It reads nothing.
    /// </summary>
    bool MayRepeatHidden(Treatment treatment);

    /// <summary>
    /// The stored treatment that a v3 create without an <c>identifier</c> repeats
    /// (<see cref="TreatmentFallbackKey.IsSameV3Document"/>), or <see langword="null"/>.
    /// </summary>
    Task<Treatment?> FindRepeatedDocumentAsync(Treatment treatment, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the treatment <see cref="FindRepeatedDocumentAsync"/> would find for <paramref name="treatment"/> when the
    /// caller's history clamp hides it. Answers what the replace served, or <see langword="null"/> when the caller is not
    /// clamped, no hidden treatment that it can replace matches or <paramref name="mayReplace"/> says no.
    /// </summary>
    /// <param name="treatment">The treatment sent without an <c>identifier</c>.</param>
    /// <param name="mayReplace">
    /// Whether the hidden treatment it is given may be replaced. No value of that treatment may reach the caller.
    /// </param>
    /// <param name="cancellationToken">Cancels the replace.</param>
    /// <exception cref="TreatmentRefusedException">The store can never keep the treatment.</exception>
    Task<Treatment?> ReplaceHiddenDocumentAsync(
        Treatment treatment, Func<Treatment, bool> mayReplace, CancellationToken cancellationToken = default);

    /// <summary>
    /// The treatment <see cref="PatchTreatmentAsync"/> would write for <paramref name="patchData"/> over
    /// <paramref name="stored"/>, which stays as it is; or null when the patch cannot be merged, which the write refuses.
    /// </summary>
    Treatment? Patched(Treatment stored, JsonElement patchData);

    /// <summary>
    /// Whether writing <paramref name="written"/>, or a write or a delete under one of <paramref name="ids"/>,
    /// reaches a stored profile switch, one the caller's history clamp hides included.
    /// </summary>
    /// <param name="written">The treatments to write, as prepared for the write; none for a delete.</param>
    /// <param name="ids">The ids the client named beside those the treatments carry.</param>
    /// <param name="create">
    /// Whether they are the ids of a create, which reaches a stored treatment by its own id or the one reads serve
    /// it under. An edit or a delete also reaches it by the ObjectId its id hashes to, a scan no upload may cost.
    /// </param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<bool> ReachesAProfileSwitchAsync(
        IReadOnlyCollection<Treatment> written, IReadOnlyCollection<string> ids, bool create, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get treatments modified after <paramref name="lastModifiedMills"/>, including StateSpan-derived temp basals.
    /// Used by the v3 incremental sync endpoint.
    /// </summary>
    Task<IEnumerable<Treatment>> GetTreatmentsModifiedSinceAsync(
        long lastModifiedMills,
        int limit = 500,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Create new treatments with WebSocket broadcasting
    /// </summary>
    /// <remarks>
    /// Each treatment that created or changed a record is announced as reads serve it, under the id
    /// reads serve. One already stored as sent is returned as served but not announced, and one the
    /// user had deleted, which is not written again, is not announced. A <see cref="WriteOrigin.Backfill"/>
    /// <paramref name="origin"/> announces no create: no write-back, and no real-time broadcast but that of the
    /// treatments in force when a connector's sync writes them.
    /// </remarks>
    /// <returns>
    /// Created treatments with assigned IDs, carrying how many of their records were not written
    /// because the user had deleted them.
    /// </returns>
    /// <exception cref="TreatmentBatchFailedException">
    /// The batch could not be stored. <see cref="TreatmentBatchFailedException.Written"/> names the
    /// treatments that stored a record before the failure; those that created or changed one are announced.
    /// </exception>
    Task<BulkWrite<Treatment>> CreateTreatmentsAsync(
        IEnumerable<Treatment> treatments,
        WriteOrigin origin = WriteOrigin.Live,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// <see cref="CreateTreatmentsAsync"/> for treatments written through the v1 API, where a meal with a
    /// <c>preBolus</c> is stored as a bolus and its carbs at the preBolus offset, as Nightscout's
    /// POST stores it. Both halves are returned, the bolus first. A POST is an <paramref name="upload"/>, which
    /// claims a stored record that names no source or an import label; a PUT is an edit, which claims none.
    /// </summary>
    /// <exception cref="TreatmentBatchFailedException">
    /// The batch could not be stored. <see cref="TreatmentBatchFailedException.Written"/> names the
    /// treatments that stored a record before the failure; those that created or changed one are announced.
    /// </exception>
    Task<BulkWrite<Treatment>> CreateV1TreatmentsAsync(
        IEnumerable<Treatment> treatments,
        WriteOrigin origin = WriteOrigin.Live,
        bool upload = true,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Writes a page of treatments imported from another Nightscout, or generated as sample data, as a
    /// backfill with no real-time broadcast. Bolus and basal treatments are given the patient's insulin
    /// as a created treatment is.
    /// </summary>
    /// <returns>What the page stored, and what it passed over as deleted or unsupported.</returns>
    Task<DecompositionResult> ImportTreatmentsAsync(
        IReadOnlyList<Treatment> treatments,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Counts the treatments the Nightscout-compatible query <paramref name="find"/> selects, or all when it is
    /// null.
    /// </summary>
    Task<long> CountTreatmentsAsync(string? find = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The legacy ids of <paramref name="source"/>'s live records, including the state spans its
    /// Profile Switches, overrides and temporary targets were stored as, whose event time falls in
    /// [<paramref name="from"/>, <paramref name="to"/>], each with that event time. A record whose time a person
    /// changed goes by the time the source gave it.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime>> GetStoredIdsFromSourceAsync(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <summary>
    /// Those of <paramref name="treatments"/> for which <paramref name="source"/> has a live row that keeps its dose
    /// because the treatment's own cannot be read (<see cref="Treatment.UnreadDoses"/>), by reference, each with the
    /// legacy id the row is stored under and the row's time, the latest when it keeps more than one. A treatment
    /// published in this scope is found under the id it was stored under, whatever id the create gave it since.
    /// </summary>
    Task<IReadOnlyDictionary<Treatment, StoredTreatmentKey>> GetKeptDosesAsync(
        string source, IReadOnlyCollection<Treatment> treatments, CancellationToken cancellationToken = default);

    /// <summary>
    /// Page open or indefinite spans and active or recently ended Trio overrides from
    /// <paramref name="source"/> in start time and legacy id order, starting after <paramref name="after"/>.
    /// </summary>
    Task<IReadOnlyList<StoredTreatmentKey>> GetOpenSpansFromSourceAsync(
        string source, StoredTreatmentKey? after, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pages, as <see cref="GetOpenSpansFromSourceAsync"/> does, the overrides and temporary targets from
    /// <paramref name="source"/> that have an end, that method does not page, and start from
    /// <paramref name="from"/> on and before <paramref name="before"/>.
    /// </summary>
    Task<IReadOnlyList<StoredTreatmentKey>> GetClosedSpansFromSourceAsync(
        string source, DateTime from, DateTime before, StoredTreatmentKey? after, int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes <paramref name="source"/>'s records decomposed from <paramref name="legacyIds"/>,
    /// including the state spans those treatments served as and the profile rows of a Profile Switch,
    /// leaving every other source's rows under those ids alone. A deleted row that was a dedup
    /// group's primary hands the flag to a surviving member, so another source's copy of the
    /// event stays visible. Nightscout loses the documents of what is deleted, as <see cref="DeletingByConnectorAsync"/> says.
    /// </summary>
    /// <returns>Total number of v4 records deleted across all tables.</returns>
    Task<int> DeleteFromSourceAsync(
        string source, IReadOnlySet<string> legacyIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="change"/>, in which a connector changes stored records in place, and sends what it changed onto
    /// the documents Nightscout holds of them, each half of a meal onto its own. A record that was never sent is left
    /// alone, but for one whose app took its own report back: the record takes the place of the document that stayed for
    /// it. What <paramref name="change"/> committed before it failed is sent too (<see cref="CommittedWrite"/>): the next
    /// sync finds nothing changed. A failed send is logged and not thrown.
    /// </summary>
    /// <param name="rows">Reads the ids of the records it may change.</param>
    /// <param name="change">Changes them, and returns those it changed.</param>
    Task<BulkWrite<T>> ChangingByConnectorAsync<T>(
        Func<Task<IReadOnlyCollection<Guid>>> rows, Func<Task<BulkWrite<T>>> change) where T : class, IV4Record;

    /// <summary>
    /// Sends what a connector changed in place onto the documents Nightscout holds of it, as
    /// <see cref="ChangingByConnectorAsync"/> does. That one is for a change that takes the records out of their duplicate
    /// groups, before which it reads what had stayed for them.
    /// </summary>
    Task SendChangedByConnectorAsync<T>(IReadOnlyCollection<T> changed) where T : class, IV4Record;

    /// <summary>
    /// Runs <paramref name="delete"/>, in which a connector deletes stored records its source no longer has, and takes the
    /// documents write-back sent of them out of Nightscout, also when it fails part way: a retry does not find what it had
    /// deleted. The document of a treatment stays while another source reports its record. A failed send is logged and not thrown.
    /// A state span that a deleted one had ended is sent as <see cref="WritingByConnectorAsync"/> does.
    /// </summary>
    Task<T> DeletingByConnectorAsync<T>(Func<Task<T>> delete);

    /// <summary>
    /// Runs <paramref name="change"/>, in which a connector writes state spans or activities, and sends those it changed onto
    /// the documents Nightscout holds of them, as treatments or as activities. The spans another span ended or released are
    /// among them. One that was never sent is left alone. What was written before a failure is sent too. A failed send is
    /// logged and not thrown.
    /// </summary>
    Task<T> WritingByConnectorAsync<T>(Func<Task<T>> change);

    /// <summary>
    /// Takes the documents write-back sent of the activities <paramref name="deleted"/> out of Nightscout, rows that a
    /// connector deleted already. <see cref="DeletingByConnectorAsync"/> finds the time spans among what it deletes itself,
    /// and no heart rate, step count or night.
    /// </summary>
    Task SendActivitiesDeletedByConnectorAsync(IReadOnlyCollection<RowOfDelete> deleted);

    /// <summary>
    /// As <see cref="DeletingByConnectorAsync"/>, for <paramref name="deleted"/> that are deleted already. One that is not a
    /// treatment is left out.
    /// </summary>
    Task SendDeletedByConnectorAsync(IReadOnlyCollection<IV4Record> deleted);

    /// <summary>
    /// Moves <paramref name="source"/>'s records stored under a treatment's client id
    /// (<see cref="TreatmentClientId"/>) onto the treatment's own id, when nothing is stored under that
    /// id yet. Of treatments sharing a client id, the one at the records' time takes them (the first when
    /// none is). Records the user deleted stay under the client id and are copied onto every one of
    /// them, so they keep blocking equivalents delivered in a later call too.
    /// </summary>
    /// <returns>Total number of v4 records moved.</returns>
    Task<int> RekeyClientIdRecordsAsync(
        string source, IReadOnlyList<Treatment> treatments, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rewrites each treatment's id to the legacy id of the stored record it names, as decomposing
    /// it would, so what is keyed by that id before the decomposition (upstream fingerprints, the
    /// republish rule) is keyed as the decomposition will write it.
    /// </summary>
    /// <returns>
    /// The write-back echoes among <paramref name="treatments"/>: treatments the Nightscout
    /// connector pulled that name a record write-back may have sent upstream. Decomposing one stores
    /// nothing.
    /// </returns>
    Task<IReadOnlySet<Treatment>> ResolveStoredIdentitiesAsync(
        IReadOnlyList<Treatment> treatments, CancellationToken cancellationToken = default);

    /// <summary>Of treatments <paramref name="source"/> delivered again, the ones to write again.</summary>
    Task<TreatmentRepublish> SelectForRepublishAsync(
        string source, IReadOnlyList<Treatment> treatments, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes each of <paramref name="treatments"/>, overrides and temporary targets
    /// <see cref="SelectForRepublishAsync"/> chose as <see cref="TreatmentRepublish.Spans"/>, onto the
    /// state span <paramref name="source"/> stores under its id
    /// (<see cref="Repositories.IStateSpanRepository.RewriteFromUpstreamAsync"/>). A live
    /// <paramref name="origin"/> marks the spans written live and announces their treatments as updated,
    /// as <see cref="CreateTreatmentsAsync"/> does for the treatments it writes.
    /// </summary>
    /// <returns>The spans written.</returns>
    Task<int> RepublishSpansAsync(
        string source, IReadOnlyList<Treatment> treatments, WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Update an existing treatment with WebSocket broadcasting
    /// </summary>
    /// <returns>Updated treatment if successful, null otherwise</returns>
    Task<Treatment?> UpdateTreatmentAsync(
        string id,
        Treatment treatment,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// <see cref="UpdateTreatmentAsync"/> for a treatment saved through the v1 API, where a meal with
    /// a <c>preBolus</c> is stored as <see cref="CreateV1TreatmentsAsync"/> stores it, keyed by the
    /// stored record <paramref name="id"/> names, so a re-send replaces both halves. Returns the bolus.
    /// </summary>
    Task<Treatment?> UpdateV1TreatmentAsync(
        string id,
        Treatment treatment,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// <see cref="UpdateTreatmentAsync"/> for a v3 POST that replaces a stored treatment: an upload, so it claims as
    /// <see cref="ReplaceV1TreatmentAsync"/> does, and it writes the upload <see cref="GetUploadedTreatmentAsync"/> answers,
    /// not the copy of another source that reads show for it.
    /// </summary>
    Task<Treatment?> ReplaceTreatmentAsync(
        string id,
        Treatment treatment,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// <see cref="UpdateV1TreatmentAsync"/> for a POST that replaces the stored treatment its document matches
    /// by its time and event type. A POST is an upload, so the replace claims a stored treatment that names no
    /// source or an import label, as any upload does; a PUT is an edit and never claims. It writes the record
    /// <see cref="ReplaceTreatmentAsync"/> writes.
    /// </summary>
    Task<Treatment?> ReplaceV1TreatmentAsync(
        string id,
        Treatment treatment,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Partially update a treatment via JSON merge-patch with StateSpan awareness.
    /// If the treatment is a temp basal backed by a StateSpan, the StateSpan is also updated.
    /// Only a <c>created_at</c> the patch names moves the treatment, as a classic socket update moves
    /// it; a <c>mills</c> the patch sends gives no time.
    /// </summary>
    /// <returns>Patched treatment if successful, null otherwise</returns>
    /// <exception cref="System.Text.Json.JsonException">
    /// The patch is not an object, or a field it names cannot be read as that field.
    /// </exception>
    Task<Treatment?> PatchTreatmentAsync(
        string id,
        JsonElement patchData,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Writes the carbs of an edit by the id a food log was served under onto the intake held in its place, which no client is
    /// served; nothing when <paramref name="id"/> names no such log. To the client the treatment stays deleted.
    /// </summary>
    /// <param name="id">The id the client names.</param>
    /// <param name="treatment">The document that replaces it, or null for a patch.</param>
    /// <param name="patchData">The merge patch, read when <paramref name="treatment"/> is null.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task EditHeldFoodLogAsync(
        string id,
        Treatment? treatment,
        JsonElement patchData,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Keeps a <paramref name="change"/> to the treatment <paramref name="id"/> names, refused as it could not be read, in
    /// the rejected uploads when it holds a dose that is no number: the stored treatment, with that dose as it was sent. A
    /// patch keeps its own.
    /// </summary>
    /// <param name="id">The treatment.</param>
    /// <param name="change">The fields to set.</param>
    /// <param name="readWith">What refused the change.</param>
    Task RecordUnreadChangeAsync(string id, JsonElement change, JsonSerializerOptions readWith);

    /// <summary>
    /// Keeps each treatment in <paramref name="body"/>, one or a list of them refused as it could not be read, in the
    /// rejected uploads when it holds a dose that is no number.
    /// </summary>
    /// <param name="body">The upload.</param>
    /// <param name="readWith">What refused the body.</param>
    /// <param name="id">The id the request names the treatment by, if any.</param>
    Task RecordUnreadUploadAsync(JsonElement body, JsonSerializerOptions readWith, string? id = null);

    /// <summary>
    /// Delete a treatment with WebSocket broadcasting
    /// </summary>
    /// <returns>True if deleted successfully, false otherwise</returns>
    Task<bool> DeleteTreatmentAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="DeleteTreatmentAsync"/> for a person who deleted the treatment in the app that uploaded it, which the app
    /// sends as a change to <c>isValid: false</c>. When another source reported the same dose, only the app's own record
    /// goes, and the other is served, and Nightscout keeps the document of the dose.
    /// </summary>
    /// <returns>Whether anything was stored under the id.</returns>
    Task<bool> TakeBackTreatmentAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Delete a single Trio override at its exact start. Returns the number deleted (zero or one)
    /// and null when the matching exercise is ambiguous or belongs to another uploader.
    /// </summary>
    Task<long?> DeleteTrioOverrideAsync(long startMills, CancellationToken cancellationToken = default);

    /// <summary>
    /// The stored Pump Suspend and Pump Resume events dated from <paramref name="from"/> on, those dated
    /// ahead of now included, that the suspension fold of their treatments' decomposition read,
    /// deduplication's copies included, as
    /// <see cref="IPumpSnapshotRepository.GetArrivalsAsync"/> pages them.
    /// </summary>
    Task<IReadOnlyList<StoredArrival>> GetPumpSuspensionInputsAsync(
        DateTime from, DateTime? storedAfter, int count, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes back what the pump suspends and resumes among <paramref name="deviceEventIds"/>, device events already
    /// deleted, and their deleted copies did to the pump suspensions: a suspend's suspension goes, and a resume's ends
    /// at the next record that ends it.
    /// </summary>
    /// <remarks>The delete is committed, so this is not cancelled with its request, and a failure is logged.</remarks>
    Task SettleDeletedPumpEventsAsync(IReadOnlyCollection<Guid> deviceEventIds);

    /// <summary>
    /// As <see cref="SettleDeletedPumpEventsAsync"/>, for device events that their source deleted: a suspension a person
    /// edited stays, and so does another source's copy of one.
    /// </summary>
    /// <param name="deviceEventIds">The deleted events.</param>
    /// <param name="auditedSince">Since when the audit log is complete, or null when it is never purged.</param>
    Task SettleWithdrawnPumpEventsAsync(IReadOnlyCollection<Guid> deviceEventIds, DateTime? auditedSince);

    /// <summary>
    /// Takes back what <paramref name="statuses"/>, pump snapshots already deleted or that say something else since, did to
    /// the pump suspensions, and gives that time to the records left.
    /// </summary>
    /// <remarks>As <see cref="SettleDeletedPumpEventsAsync"/>, it is not cancelled, and a failure is logged.</remarks>
    /// <param name="statuses">The snapshots, as they were.</param>
    /// <param name="origin">Whether the write is live or a backfill import.</param>
    Task SettleGonePumpStatusesAsync(IReadOnlyCollection<PumpSnapshot> statuses, WriteOrigin origin);

    /// <summary>
    /// Deletes the pump suspensions stored under <paramref name="keys"/>, less those a person edited, and gives their time to
    /// the stored records.
    /// </summary>
    /// <returns>How many were deleted.</returns>
    Task<int> RemovePumpSuspensionsAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="write"/>, which writes a person's or an app's <paramref name="edits"/> of stored device events,
    /// and moves what a suspend or resume among them gave the pump suspensions to its new time, or takes it back when it
    /// has another type.
    /// </summary>
    /// <remarks>As <see cref="SettleDeletedPumpEventsAsync"/> once the write is done.</remarks>
    /// <returns>What <paramref name="write"/> returns.</returns>
    Task<T> EditPumpEventsAsync<T>(IReadOnlyCollection<(DeviceEvent Stored, DeviceEvent Sent)> edits, Func<Task<T>> write);

    /// <summary>
    /// Folds the pump suspends and resumes among <paramref name="deviceEventIds"/>, device events already restored, and
    /// their copies into the pump suspensions.
    /// </summary>
    /// <remarks>As <see cref="SettleDeletedPumpEventsAsync"/>, it is not cancelled, and a failure is logged.</remarks>
    Task FoldRestoredPumpEventsAsync(IReadOnlyCollection<Guid> deviceEventIds);

    /// <summary>
    /// Folds the stored events <paramref name="deviceEventIds"/> names, of those
    /// <see cref="GetPumpSuspensionInputsAsync"/> lists, into the <see cref="StateSpanCategory.PumpMode"/>
    /// suspension spans again as one upload, as their decomposition folded them, and writes what changed in one
    /// transaction, with what the rows a rebuild replaced held
    /// (<see cref="Nocturne.Core.Contracts.Repositories.IStateSpanRepository.WriteRefoldedPumpModeSpansAsync"/>).
    /// </summary>
    Task ReplayPumpSuspensionsAsync(
        IReadOnlyCollection<Guid> deviceEventIds, WriteOrigin origin,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Folds <paramref name="stored"/>, device events a connector just wrote, into the pump suspensions as one upload:
    /// those the fold reads (<see cref="PumpSuspensionEvents.Reads"/>), in the order given. Events folded before write
    /// nothing.
    /// </summary>
    Task FoldPumpSuspensionsAsync(IReadOnlyList<DeviceEvent> stored, WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves what <paramref name="redated"/>, device events of a connector about to be written at another time than they
    /// are stored at, gave the pump suspensions: the start of a span its suspend opened, and an end or a start a resume
    /// gave. A time a person set stays. Call it before the events are written, since it reads the times they are stored
    /// at; run again after them it moves nothing.
    /// </summary>
    Task MovePumpSuspensionsAsync(IReadOnlyCollection<DeviceEvent> redated, WriteOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>Delete the treatments the optional MongoDB query <paramref name="find"/> selects</summary>
    /// <returns>Number of treatments deleted</returns>
    Task<long> DeleteTreatmentsAsync(
        string? find = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Runs <paramref name="write"/>, which edits, deletes or restores the stored rows <paramref name="ids"/> of
    /// <paramref name="recordType"/> around this service, and tells v1 and v3 clients what it changed of the treatments
    /// they hold. A type no treatment is served from is only written. A delete of a whole data source goes through
    /// <see cref="AnnouncingPurgeAsync"/>.
    /// </summary>
    /// <param name="recordType">The records' type.</param>
    /// <param name="ids">The rows, looked up once the write has its turn.</param>
    /// <param name="write">The write.</param>
    /// <param name="joins">The correlation id an edit moves the rows to, whose other records they are then served with.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task<T> AnnouncingRowsAsync<T>(
        Type recordType, Func<Task<IReadOnlyCollection<Guid>>> ids, Func<Task<T>> write, Guid? joins = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="AnnouncingRowsAsync{T}"/> for a <paramref name="write"/> that changes the food of the stored carbs
    /// <paramref name="carbIntakeIds"/> and not the carbs. A treatment whose food changed is sent again to an upstream that
    /// accepted it before, and no other is. A write that also deletes some of the carbs has upstream told of that itself
    /// (<see cref="DeletingByConnectorAsync"/>).
    /// </summary>
    Task<T> AnnouncingFoodsAsync<T>(
        Func<Task<IReadOnlyCollection<Guid>>> carbIntakeIds, Func<Task<T>> write, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="purge"/>, a delete of every record of a source, which can cover years. v1 and v3 clients are
    /// told what it changed of the treatments in force, and once that the collection changed, so that one that keeps older
    /// treatments reads them again.
    /// </summary>
    /// <param name="now">When the purge runs, which says what is in force.</param>
    /// <param name="current">The rows the purge names that start from the first time on, or still run at the second.</param>
    /// <param name="purge">The delete.</param>
    /// <param name="deleted">How many treatment records it deleted.</param>
    /// <param name="cancellationToken">Cancels the delete.</param>
    Task<T> AnnouncingPurgeAsync<T>(
        DateTime now, Func<DateTime, DateTime, Task<ILookup<Type, Guid>>> current, Func<Task<T>> purge, Func<T, long> deleted,
        CancellationToken cancellationToken = default);
}

/// <summary>The treatments a source delivered again that are written again.</summary>
/// <param name="Decompose">Decomposed again as a new upload is.</param>
/// <param name="Spans">
/// Stored overrides and temporary targets, written onto their state spans in place
/// (<see cref="ITreatmentService.RepublishSpansAsync"/>).
/// </param>
public sealed record TreatmentRepublish(IReadOnlyList<Treatment> Decompose, IReadOnlyList<Treatment> Spans)
{
    /// <summary>The write-back echoes among the treatments delivered, which are not written.</summary>
    public IReadOnlyList<Treatment> Echoes { get; init; } = [];

    /// <summary>
    /// The treatments delivered that are left as they are stored, since the source has not changed them. The stored
    /// record may be of another type than the treatment: an edit made in Nocturne stands.
    /// </summary>
    public IReadOnlyList<Treatment> Unchanged { get; init; } = [];

    /// <summary>The other treatments delivered that are not decomposed again, <see cref="Spans"/> among them.</summary>
    public IReadOnlyList<Treatment> Unwritten { get; init; } = [];

    public int Count => Decompose.Count + Spans.Count;
}
