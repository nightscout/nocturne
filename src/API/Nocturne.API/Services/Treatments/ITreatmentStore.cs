using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Driven port for treatment persistence backed by V4 granular tables.
/// Reads are projected from V4 repositories into the legacy Treatment shape.
/// Writes go through <see cref="ITreatmentDecomposer"/>.
/// </summary>
/// <seealso cref="ITreatmentCache"/>
/// <seealso cref="TreatmentQuery"/>
internal interface ITreatmentStore
{
    /// <summary>
    /// Queries treatments using the specified <see cref="TreatmentQuery"/> parameters,
    /// projecting V4 records into the legacy Treatment shape.
    /// </summary>
    /// <param name="query">The <see cref="TreatmentQuery"/> filter and pagination parameters.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A read-only list of <see cref="Treatment"/> records matching the query.</returns>
    Task<IReadOnlyList<Treatment>> QueryAsync(TreatmentQuery query, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.GetLatestTreatmentOfTypeAsync"/>
    Task<Treatment?> GetLatestOfTypeAsync(string eventType, long fromMills, long toMills, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.GetTreatmentToEditAsync"/>
    Task<Treatment?> GetToEditAsync(string id, CancellationToken ct = default);

    /// <summary>The intake held in place of the food log <paramref name="id"/> was served as, as a treatment, for <see cref="ITreatmentService.EditHeldFoodLogAsync"/> alone.</summary>
    Task<Treatment?> GetHeldFoodLogAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// The upload stored under <paramref name="legacyId"/> as a dose and an exercise, a temp basal, a fingerstick or another
    /// event beside it, or null when it is stored as one of the two.
    /// </summary>
    Task<SplitUpload?> GetSplitUploadAsync(string legacyId, CancellationToken ct = default);

    /// <summary>
    /// <paramref name="dose"/> with the event stored beside it under <paramref name="legacyId"/>, as
    /// <see cref="SplitUpload.Whole"/> has it, or itself when there is none.
    /// </summary>
    Task<Treatment> WithBesideAsync(Treatment dose, string legacyId, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.GetWholeTreatmentToEditAsync"/>
    Task<Treatment?> GetWholeToEditAsync(string id, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.GetUploadBesideDoseAsync"/>
    Task<Treatment?> GetUploadBesideDoseAsync(Treatment dose, string eventType, CancellationToken ct = default);

    /// <summary>
    /// The upload stored under <paramref name="id"/>, as its own records hold it, or none. Reads may serve the id with
    /// the values of another source's copy of the dose.
    /// </summary>
    Task<StoredUpload?> GetUploadAsync(string id, CancellationToken ct = default);

    /// <inheritdoc cref="IV4ToLegacyProjectionService.GetUploadsAtAsync"/>
    Task<IReadOnlyList<Treatment>> GetUploadsAtAsync(IReadOnlyCollection<long> instants, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.GetCurrentTreatmentIdAsync"/>
    Task<string> GetCurrentIdAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// The deleted treatment records <paramref name="id"/> names, under any key
    /// <see cref="GetByIdAsync"/> resolves.
    /// </summary>
    /// <param name="id">The identifier as received from the client.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<IReadOnlyList<StoredTombstone>> GetTombstonesAsync(string id, CancellationToken ct = default);

    /// <param name="id">The treatment identifier (GUID or legacy MongoDB ObjectId).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The <see cref="Treatment"/> if found, or <c>null</c>.</returns>
    Task<Treatment?> GetByIdAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Whether one of <paramref name="ids"/> names a stored profile switch the caller may read. For
    /// <paramref name="create"/> see <see cref="ITreatmentService.ReachesAProfileSwitchAsync"/>.
    /// </summary>
    Task<bool> NamesAProfileSwitchAsync(IReadOnlyCollection<string> ids, bool create, CancellationToken ct = default);

    /// <summary>
    /// Runs <paramref name="write"/> on the treatment stored under <paramref name="id"/>, re-keyed to the
    /// <c>LegacyId</c> the decomposer upserts it on, so decomposing it again updates the stored record
    /// in place. A record stored without a legacy id is first given the id the wire shows for it, and
    /// has none again when the write throws or is not applied, so a refused edit leaves what reads
    /// serve of it as it was. A state span decomposed from a treatment is keyed to the treatment id it
    /// was written under.
    /// </summary>
    /// <param name="id">The identifier as received from the client.</param>
    /// <param name="write">Writes the edit to the re-keyed treatment.</param>
    /// <param name="mode">Which treatment the id reaches.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>What <paramref name="write"/> served, or <c>null</c> when nothing is stored under the id.</returns>
    Task<Treatment?> EditAsync(
        string id, Func<Treatment, CancellationToken, Task<TreatmentEdit>> write,
        TreatmentWriteMode mode = TreatmentWriteMode.Edit, CancellationToken ct = default);

    /// <summary>
    /// Returns treatments whose <see cref="Treatment.Mills"/> falls within
    /// <c>[fromMills, toMills]</c>, for the current tenant. Stable window read used by
    /// replay/point-in-time evaluation; not bounded by an arbitrary "newest N" page size.
    /// </summary>
    /// <param name="fromMills">Inclusive lower bound of the time window (Unix ms).</param>
    /// <param name="toMills">Inclusive upper bound of the time window (Unix ms).</param>
    /// <param name="ct">The cancellation token.</param>
    Task<IReadOnlyList<Treatment>> GetByRangeAsync(long fromMills, long toMills, CancellationToken ct = default);

    /// <inheritdoc cref="IV4ToLegacyProjectionService.GetProjectedTreatmentsAtAsync"/>
    Task<IReadOnlyList<Treatment>> GetAtAsync(IReadOnlyCollection<long> instants, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.GetDosesByRangeAsync"/>
    Task<IReadOnlyList<Treatment>> GetDosesByRangeAsync(long fromMills, long toMills, CancellationToken ct = default);

    /// <summary>
    /// Returns treatments modified after the given timestamp, for incremental sync (v3 API).
    /// </summary>
    /// <param name="lastModifiedMills">The Unix-millisecond cutoff; only treatments modified after this are returned.</param>
    /// <param name="limit">Maximum number of records to return.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A read-only list of recently modified <see cref="Treatment"/> records.</returns>
    Task<IReadOnlyList<Treatment>> GetModifiedSinceAsync(long lastModifiedMills, int limit, CancellationToken ct = default);

    /// <summary>
    /// Creates one or more treatments in the V4 granular tables through <see cref="ITreatmentDecomposer"/>.
    /// </summary>
    /// <returns>
    /// The created <see cref="Treatment"/> records, each under the id reads serve for it, carrying
    /// how many of their records were not written because the user had deleted them.
    /// </returns>
    /// <exception cref="TreatmentBatchFailedException">
    /// The batch could not be stored, or a stored treatment could not be read back.
    /// </exception>
    /// <param name="treatments">The treatments to write, in order.</param>
    /// <param name="origin">Write classification of the decomposed records.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="stored">
    /// Receives each treatment that wrote a record, as it is stored, so a caller still knows what
    /// landed when the batch ends in an exception it does not expect. A treatment that wrote nothing,
    /// such as one the user had deleted, is not received. One that reads serve as two is received as two
    /// (<see cref="StoredTreatment.HasBeside"/>).
    /// </param>
    /// <param name="mode">
    /// <see cref="TreatmentWriteMode.Edit"/> for the halves of a meal an edit by id writes, which claim no
    /// stored part; an upload claims as <see cref="ITreatmentDecomposer.DecomposeBatchAsync"/> does.
    /// </param>
    Task<BulkWrite<Treatment>> CreateAsync(
        IReadOnlyList<Treatment> treatments,
        WriteOrigin origin,
        CancellationToken ct = default,
        ICollection<StoredTreatment>? stored = null,
        TreatmentWriteMode mode = TreatmentWriteMode.Upload);

    /// <summary>
    /// What <see cref="GetByIdAsync"/> serves for each of <paramref name="stored"/> once the batch is
    /// written, in order. Every <see cref="StoredTreatment.Served"/> is found in one read of their
    /// records, and every <see cref="StoredTreatment.Named"/> in one read of the instants they start
    /// at, however many there are. The meals among them that may have carbs of another time are found in
    /// one more. A <see cref="StoredTreatment.Unnamed"/>, and a named one these reads do not serve
    /// under its id, is resolved by its id alone, as <see cref="GetByIdAsync"/> resolves it.
    /// </summary>
    Task<TreatmentReadBack> ReadBackAsync(
        IReadOnlyList<StoredTreatment> stored, CancellationToken ct = default);

    /// <summary>
    /// What upstream is sent of the edited treatment <paramref name="written"/>: itself, unless it is carbs served apart
    /// from a bolus that holds their legacy id. Upstream holds the two as one document, which the carbs alone would
    /// replace, so it is sent as the bolus is served, or with those carbs when that has none. Nothing is sent when the
    /// caller's history clamp hides that bolus.
    /// </summary>
    Task<UpstreamDocument> GetUpstreamDocumentAsync(Treatment written, CancellationToken ct = default);

    /// <summary>
    /// Whether the dose of one of <paramref name="rows"/>, or the other half of its meal, went upstream as a copy that reads
    /// hide behind a connector's (<see cref="IWriteBackSentRecords.GetCopiesBehindConnectorsAsync"/>).
    /// </summary>
    Task<bool> AreInTheDocumentOfAHiddenCopyAsync(IReadOnlyCollection<Guid> rows, CancellationToken ct = default);

    /// <inheritdoc cref="IV4ToLegacyProjectionService.GetServedCopiesAsync"/>
    Task<ServedCopies> ReadServedCopiesAsync(CopyWrite write, CancellationToken ct = default);

    /// <inheritdoc cref="IV4ToLegacyProjectionService.GetServedRowsAsync"/>
    Task<ServedByRows> ReadServedRowsAsync(IReadOnlyCollection<Guid> rows, CancellationToken ct = default);

    /// <inheritdoc cref="IV4ToLegacyProjectionService.GetWithheldFromLoopsAsync"/>
    Task<IReadOnlySet<Guid>> ReadWithheldFromLoopsAsync(IReadOnlyCollection<Guid> rows, CancellationToken ct = default);

    /// <inheritdoc cref="IV4ToLegacyProjectionService.GetReshapedAsync"/>
    Task<ServedReshape> ReadReshapedAsync(
        LinkedCopies write, IReadOnlySet<Guid> besideStored, CancellationToken ct = default);

    /// <summary>
    /// Updates an existing treatment by ID, propagating changes to V4 tables.
    /// </summary>
    /// <param name="id">The identifier as received from the client.</param>
    /// <param name="treatment">The updated <see cref="Treatment"/> data.</param>
    /// <param name="mode">
    /// <see cref="TreatmentWriteMode.Edit"/> for an edit by id, which claims no stored part;
    /// <see cref="TreatmentWriteMode.Upload"/> for the replace of a same-event upload, which claims as any upload.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="kept">
    /// Receives the category of the span stored under the id when the write left it as it is
    /// (<see cref="Core.Contracts.Repositories.StateSpanUpsert.Kept"/>).
    /// </param>
    /// <returns>
    /// The updated <see cref="Treatment"/>, or <c>null</c> if not found or nothing but the span <paramref name="kept"/>
    /// names is stored for it.
    /// </returns>
    Task<Treatment?> UpdateAsync(
        string id, Treatment treatment, TreatmentWriteMode mode, CancellationToken ct = default,
        ICollection<StateSpanCategory>? kept = null);

    /// <summary>
    /// Deletes a treatment by ID, removing corresponding V4 decomposed records.
    /// </summary>
    /// <param name="id">The identifier as received from the client.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>What was deleted, or <c>null</c> when nothing is stored under the id.</returns>
    Task<TreatmentDeletion?> DeleteAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// The documents of <see cref="IWriteBackSentRecords.GetDeletedDocumentsAsync"/> to remove upstream, without those that
    /// are a live row's now (<see cref="DeletedDocument.HeldLive"/>).
    /// </summary>
    Task<IReadOnlyCollection<DeletedDocument>> GetDeletedDocumentsAsync(
        IReadOnlyCollection<Guid> rows, bool asOneDocument, CancellationToken ct = default);

    /// <inheritdoc cref="IWriteBackSentRecords.GetStayedDocumentsAsync"/>
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<SentDocument>>> GetStayedDocumentsAsync(
        IReadOnlyCollection<Guid> rows, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.TakeBackTreatmentAsync"/>
    /// <returns>What was deleted, or <c>null</c> when nothing is stored under the id.</returns>
    Task<TreatmentDeletion?> TakeBackAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Counts treatments matching the optional find filter, summing across all V4 treatment repositories.
    /// </summary>
    /// <param name="find">Optional Nightscout-compatible find query for time range filtering.</param>
    /// <param name="ct">The cancellation token.</param>
    Task<long> CountAsync(string? find = null, CancellationToken ct = default);
}

/// <summary>
/// A treatment <see cref="ITreatmentStore.CreateAsync"/> wrote, and what the create knows of how
/// reads serve it.
/// </summary>
/// <param name="Created">The treatment as the create returned it.</param>
internal abstract record StoredTreatment(Treatment Created)
{
    /// <summary>
    /// Whether a record was stored for the treatment before the create, whatever the create changed of it: a
    /// client's resend, a connector republish, a span sent again.
    /// </summary>
    public bool Updated { get; init; }

    /// <summary>The data source of the record that names the treatment.</summary>
    public string? Source { get; init; }

    /// <summary>The row of the record that names the treatment, or <c>null</c> when none does.</summary>
    public StoredTreatmentRow? NamedBy { get; init; }

    /// <summary>The legacy id of the record that names the treatment.</summary>
    public string? LegacyId { get; init; }

    /// <summary>
    /// Whether the upload is served as two treatments, a dose and the exercise, the fingerstick or the other event it was
    /// sent as, of which the next stored treatment is the second (<see cref="IsBeside"/>).
    /// </summary>
    public bool HasBeside { get; init; }

    /// <summary>Whether this is the second treatment of the upload before it (<see cref="HasBeside"/>).</summary>
    public bool IsBeside { get; init; }

    /// <summary>The records the create left stored for the treatment, but for its state span.</summary>
    public IReadOnlyList<IV4Record> Records { get; init; } = [];

    /// <summary>The rows the create inserted for the treatment.</summary>
    public IReadOnlyList<Guid> InsertedRows { get; init; } = [];

    /// <summary>The stored rows the create wrote over for the treatment.</summary>
    public IReadOnlyList<Guid> UpdatedRows { get; init; } = [];

    /// <summary>
    /// A temp basal, mapped from the record <paramref name="RecordId"/> as written. A later write of
    /// the batch can change that record: a re-send of it, or a Profile Switch that re-resolves its
    /// rate from the schedule.
    /// </summary>
    internal sealed record Served(Treatment Created, Guid RecordId) : StoredTreatment(Created);

    /// <summary>
    /// <see cref="Treatment.Id"/> of <paramref name="Created"/> names the treatment, which starts at
    /// <paramref name="Mills"/>.
    /// </summary>
    internal sealed record Named(Treatment Created, long Mills) : StoredTreatment(Created)
    {
        /// <summary>
        /// The id a read of <see cref="Mills"/> alone serves the treatment under, or <c>null</c> when that read lacks a
        /// part of it that has another time.
        /// </summary>
        public string? ServedId { get; init; } = Created.Id;
    }

    /// <summary><paramref name="Created"/> keeps the id it was sent with, which a read resolves.</summary>
    internal sealed record Unnamed(Treatment Created) : StoredTreatment(Created);

    /// <summary>
    /// A live treatment the create deleted, being sent under its id with <c>isValid: false</c>;
    /// <paramref name="Created"/> is it as reads served it before, and <paramref name="Key"/> the legacy id its records
    /// were deleted by.
    /// </summary>
    internal sealed record Deleted(Treatment Created, string? Key) : StoredTreatment(Created);
}

/// <param name="Served">
/// The treatment as reads served it before the delete, or <c>null</c> for a record reads do not
/// serve.
/// </param>
internal sealed record TreatmentDeletion(Treatment? Served)
{
    /// <summary>The id of the treatment left of a meal whose carbs alone were deleted, or <c>null</c>.</summary>
    public string? LeftId { get; init; }

    /// <summary>
    /// The treatment of <see cref="LeftId"/> when reads show another source's copy in its place, or <c>null</c>: only
    /// upstream holds its document.
    /// </summary>
    public Treatment? LeftHidden { get; init; }
}

/// <param name="Row">The stored row.</param>
/// <param name="Source">The data source that reported it.</param>
internal sealed record GroupCopy(StoredTreatmentRow Row, string? Source)
{
    public bool IsOf(string? source) => string.Equals(Source, source, StringComparison.OrdinalIgnoreCase);
}

/// <param name="Treatment">The treatment one upload stored, under its own id.</param>
/// <param name="IsCopy">Whether reads show another source's copy in place of a record of it.</param>
internal sealed record StoredUpload(Treatment Treatment, bool IsCopy);

/// <summary>The document to send upstream, or none (<see cref="ITreatmentStore.GetUpstreamDocumentAsync"/>).</summary>
internal sealed record UpstreamDocument(Treatment? Treatment);

/// <summary>An upload that reads serve as more than one treatment.</summary>
/// <param name="Whole">Its own records as one document.</param>
/// <param name="Served">The treatments reads serve its own records as, the dose first. A dose that is a hidden copy is not among them.</param>
internal sealed record SplitUpload(Treatment Whole, IReadOnlyList<Treatment> Served)
{
    /// <summary>
    /// The document upstream holds of it, or null when its dose is served with a half that is not its own, which goes
    /// upstream by rows (<see cref="Treatment.JoinsRecords"/>).
    /// </summary>
    public Treatment? Upstream =>
        Served.Any(t => t.JoinsRecords || (t.CarbsRecordId is { } carbs && carbs != Whole.CarbsRecordId)) ? null : Whole;
}

/// <summary>What the write of <see cref="ITreatmentStore.EditAsync"/> answers.</summary>
/// <param name="Served">The treatment the edit serves, or <c>null</c> when it serves none.</param>
/// <param name="Applied">
/// Whether the edit was stored. A write that refuses the treatment without throwing answers
/// <c>false</c>, so the store takes back the keys it gave.
/// </param>
internal sealed record TreatmentEdit(Treatment? Served, bool Applied = true);
