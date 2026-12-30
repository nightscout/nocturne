using Nocturne.Core.Models;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Infrastructure.Data.Repositories.V4;

namespace Nocturne.API.Services.Treatments;

/// <summary>
/// Projects V4 granular records (Bolus, CarbIntake, BGCheck, Note, DeviceEvent)
/// back into the legacy Treatment shape required by the v1/v2/v3 API endpoints.
/// </summary>
/// <seealso cref="IEntryService"/>
/// <seealso cref="ITreatmentService"/>
internal interface IV4ToLegacyProjectionService
{
    /// <summary>
    /// Returns a set of legacy <see cref="Treatment"/> objects synthesised from V4 treatment records
    /// (Bolus, CarbIntake, BGCheck, Note, DeviceEvent).
    /// These supplement the treatments already stored in the legacy treatments table for connectors
    /// that write V4 directly. The newest <see cref="LegacyTreatmentRange.Limit"/> treatments in the
    /// window newest first, or, when <see cref="LegacyTreatmentRange.Descending"/> is <c>false</c>, the
    /// oldest oldest first. With <see cref="LegacyTreatmentRange.IncludeDeleted"/> the rows stored
    /// deleted are read as well as the live ones, a deleted one projected with <c>isValid: false</c>
    /// and its delete as its modification stamp; the window, the limit and the order apply to live and
    /// deleted rows together.
    /// </summary>
    Task<IEnumerable<Treatment>> GetProjectedTreatmentsAsync(
        LegacyTreatmentRange range,
        CancellationToken ct = default
    );

    /// <inheritdoc cref="ITreatmentService.GetDosesByRangeAsync"/>
    Task<IReadOnlyList<Treatment>> GetDosesByRangeAsync(long fromMills, long toMills, CancellationToken ct = default);

    /// <summary>
    /// The treatments that start exactly at one of <paramref name="instants"/>, each served as a read
    /// of its instant alone serves it: a bolus and a carb intake at different instants are not paired.
    /// Each table is read once however many instants there are, and nothing between them is read.
    /// </summary>
    Task<IEnumerable<Treatment>> GetProjectedTreatmentsAtAsync(
        IReadOnlyCollection<long> instants,
        CancellationToken ct = default
    );

    /// <summary>
    /// The treatments <paramref name="records"/> would be served as if no other record were written with them.
    /// </summary>
    Task<IReadOnlyList<Treatment>> GetProjectedTogetherAsync(
        IReadOnlyCollection<Nocturne.Core.Models.V4.IV4Record> records, CancellationToken ct = default);

    /// <summary>
    /// The treatments reads serve from the boluses, carb intakes and calculations of <paramref name="correlationIds"/>,
    /// whatever their times.
    /// </summary>
    Task<IReadOnlyList<Treatment>> GetProjectedOfCorrelationsAsync(
        IReadOnlyCollection<Guid> correlationIds, CancellationToken ct = default);

    /// <inheritdoc cref="ITreatmentService.GetLatestTreatmentOfTypeAsync"/>
    /// <remarks>Served by an index seek, not a scan of the window.</remarks>
    Task<Treatment?> GetLatestProjectedTreatmentAsync(
        string eventType,
        long fromMills,
        long toMills,
        CancellationToken ct = default
    );

    /// <summary>
    /// Returns legacy <see cref="Treatment"/> objects synthesised from V4 records whose system
    /// update stamp is strictly after the given threshold, oldest first. Used for v3 incremental
    /// sync, and shaped exactly as <see cref="GetProjectedTreatmentsAsync"/> shapes a time range:
    /// records of both provenances, meals paired into one treatment, carb foods populated.
    /// </summary>
    Task<IEnumerable<Treatment>> GetProjectedTreatmentsModifiedSinceAsync(
        long lastModifiedMills,
        int limit,
        CancellationToken ct = default
    );

    /// <summary>
    /// The legacy <see cref="Treatment"/> a state span decomposed from a treatment projects into, found
    /// by any id a client may hold for it, or <c>null</c> when no such span has that id. Its
    /// <see cref="Treatment.Id"/> is the span's primary key.
    /// </summary>
    Task<Treatment?> GetProjectedStateSpanTreatmentAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// The treatment id a state span decomposed from a treatment was written under, which the
    /// decomposer upserts that span on, or <c>null</c> when no such span has that id.
    /// </summary>
    Task<string?> GetStateSpanTreatmentIdAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Whether a live state span is stored under the treatment id <paramref name="id"/> and a by-id
    /// read, update or delete naming it reaches a span: the one it is, or the one its duplicate group is
    /// shown as when it is a live member the group is not shown through.
    /// </summary>
    Task<bool> HoldsStateSpanTreatmentIdAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// The live duplicate group of each of <paramref name="records"/> that is in one, keyed by the record's id. One
    /// read per table.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, ServedGroup>> GetServedGroupsAsync(
        IReadOnlyCollection<Nocturne.Core.Models.V4.IV4Record> records, CancellationToken ct = default);

    /// <summary>
    /// The treatments reads serve from the rows whose serving a delete or a restore of <paramref name="rows"/> can
    /// change: the copies of each, live or deleted, the halves of its meal, the parts of its dose, and the Notes and records of its
    /// treatment. The difference from <see cref="GetServedNowAsync"/> after the write is what it changed.
    /// </summary>
    /// <param name="rows">The rows the write names.</param>
    /// <param name="joins">The correlation id the write moves them to, whose other records they are then served with.</param>
    /// <param name="ct">Cancels the operation.</param>
    Task<ServedRows> GetServedAroundAsync(
        IReadOnlyCollection<StoredTreatmentRow> rows, Guid? joins = null, CancellationToken ct = default);

    /// <summary>
    /// The treatments reads serve now from the rows of <paramref name="before"/>, and from those another write put around
    /// the written rows since: a linked copy, or the other half of a meal.
    /// </summary>
    Task<ServedRows> GetServedNowAsync(ServedRows before, CancellationToken ct = default);

    /// <summary>What <paramref name="write"/> changed of the treatments reads serve, for the records it hid as copies.</summary>
    Task<ServedCopies> GetServedCopiesAsync(CopyWrite write, CancellationToken ct = default);

    /// <summary>
    /// The treatments the live records of <paramref name="rows"/> are served as now, and those of the records written
    /// with them or shown in place of a deleted one, each once. A row the caller cannot read is left out.
    /// </summary>
    Task<ServedByRows> GetServedRowsAsync(IReadOnlyCollection<Guid> rows, CancellationToken ct = default);

    /// <summary>Those of <paramref name="rows"/> v3 clients are not told of (<see cref="Infrastructure.Data.Extensions.LoopRecords"/>).</summary>
    Task<IReadOnlySet<Guid>> GetWithheldFromLoopsAsync(IReadOnlyCollection<Guid> rows, CancellationToken ct = default);

    /// <summary>As <see cref="GetServedRowsAsync"/>, reading only the tables the rows are in.</summary>
    Task<ServedByRows> GetServedRecordsAsync(IReadOnlyCollection<StoredTreatmentRow> rows, CancellationToken ct = default);

    /// <summary>
    /// What <paramref name="write"/> changed of the treatments stored records are served as, by the records it deleted
    /// or resized and by those of <paramref name="besideStored"/> it inserted for a treatment that keeps a stored record.
    /// </summary>
    Task<ServedReshape> GetReshapedAsync(
        LinkedCopies write, IReadOnlySet<Guid> besideStored, CancellationToken ct = default);

    /// <summary>
    /// <paramref name="records"/>, the records one upload stored, as that upload: their own values under their own id,
    /// where reads show another copy of one, or fill it from one.
    /// </summary>
    /// <returns>The upload, or null when it is served as no treatment.</returns>
    Task<StoredUpload?> GetUploadAsync(
        IReadOnlyCollection<Nocturne.Core.Models.V4.IV4Record> records, CancellationToken ct = default);

    /// <summary>
    /// The live records reads can serve of the duplicate groups <paramref name="rows"/> are in, those rows included. A row
    /// linked with no other gives none.
    /// </summary>
    Task<IReadOnlyList<GroupCopy>> GetCopiesAsync(IReadOnlyCollection<StoredTreatmentRow> rows, CancellationToken ct = default);

    /// <summary>
    /// The treatment the span that <paramref name="id"/> names was written from, under the id of that span. For a span
    /// written from none, that of the span its duplicate group is shown as. Null when no span has the id.
    /// </summary>
    Task<Treatment?> GetUploadedStateSpanTreatmentAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Every upload stored at one of <paramref name="instants"/>, as <see cref="GetUploadAsync"/> gives one, those behind
    /// another copy included. Uploads at different instants are not paired
    /// (<see cref="GetProjectedTreatmentsAtAsync"/>).
    /// </summary>
    Task<IReadOnlyList<Treatment>> GetUploadsAtAsync(IReadOnlyCollection<long> instants, CancellationToken ct = default);

    /// <summary>
    /// The treatment id the span each of <paramref name="ids"/> names was written under, for a span written from a
    /// treatment; else that of the span its duplicate group is shown as (<see cref="GetStateSpanTreatmentIdAsync"/>).
    /// The reads are batched per span table.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> GetStateSpanTreatmentIdsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>
    /// <see cref="GetProjectedStateSpanTreatmentAsync"/> for each of <paramref name="ids"/> some span
    /// has, with the reads it takes to find them in batches and to project them together.
    /// </summary>
    Task<IReadOnlyDictionary<string, Treatment>> GetProjectedStateSpanTreatmentsAsync(
        IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>
    /// The row of a treatment with the own id <paramref name="id"/> names that the system deleted
    /// (<see cref="ILegacyTreatmentTable.SystemDeleted"/>), or none.
    /// </summary>
    Task<LegacyWireIdLookups.KeyedRow?> GetSystemDeletedRowAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// The deleted state spans decomposed from a treatment that has that id, by any id a client may
    /// hold for it.
    /// </summary>
    Task<IReadOnlyList<StoredTombstone>> GetStateSpanTombstonesAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// The treatments served over the window, bounds inclusive: those that start inside it.
    /// </summary>
    Task<long> CountProjectedTreatmentsAsync(
        DateTime? from,
        DateTime? to,
        CancellationToken ct = default
    );

    /// <summary>
    /// How many of the treatments <see cref="GetProjectedTreatmentsAsync"/> serves over the window
    /// <paramref name="matches"/> passes, however many there are, with one page of them in memory at a time.
    /// </summary>
    Task<long> CountMatchingTreatmentsAsync(
        DateTime? from,
        DateTime? to,
        bool includeDeleted,
        Func<Treatment, bool> matches,
        CancellationToken ct = default
    );
}
