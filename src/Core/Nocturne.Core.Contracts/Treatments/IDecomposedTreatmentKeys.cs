using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.Core.Contracts.Treatments;

/// <summary>
/// The legacy ids the records a <see cref="Treatment"/> decomposes into are stored under, across
/// every decomposed table and the state spans of overrides and temporary targets: which ids are held
/// against a re-upload and by whom, the moving of a source's records from a client id to a server id,
/// and the upstream fingerprints a source's rows carry.
/// </summary>
public interface IDecomposedTreatmentKeys : IWriteBackSentRecords
{
    /// <inheritdoc cref="IFingerprintedLegacyKeys.GetHeldLegacyIdsAsync"/>
    Task<HeldLegacyIds> GetHeldLegacyIdsAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <summary>
    /// The ids among <paramref name="legacyIds"/> of treatments a person deleted after a write had replaced a row of them,
    /// as a change of the event type does: no row is live, and the system deleted one, each of them before the person
    /// did. A row it deleted after that is another part, whose own table says whether it may be sent again.
    /// </summary>
    Task<IReadOnlySet<string>> GetDeletedAfterReplacedAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <summary>
    /// The rows that hold each of <paramref name="legacyIds"/> against a re-upload, as
    /// <see cref="GetHeldLegacyIdsAsync"/> finds them, each with the client ids it keeps.
    /// </summary>
    Task<IReadOnlyList<HeldClientIds>> GetHeldClientIdsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <summary>
    /// The live rows and treatment spans that start at one of <paramref name="times"/>, hidden copies included, whether or
    /// not the caller's history clamp shows them. They decide only which stored treatment a re-send is written over.
    /// </summary>
    Task<StoredTreatmentRecords> GetStoredAtAsync(IReadOnlyCollection<DateTime> times, CancellationToken ct = default);

    /// <summary>
    /// The live rows of the decomposed tables stored under <paramref name="legacyIds"/>, whether or not the
    /// caller's history clamp shows them. They decide only which group a re-sent treatment is written
    /// under, which of its kinds it no longer writes, and the sync key each of its parts is written with,
    /// and are never answered. Null, read with no query, when the clamp does not limit the caller, whose own
    /// reads then hold every row. In no order: a table holds one live row per legacy id
    /// (<c>ix_&lt;table&gt;_tenant_legacy_id</c>), so a reader that picks a row by table and legacy id finds at
    /// most one.
    /// </summary>
    Task<IReadOnlyList<StoredGroupRow>?> GetStoredGroupRowsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <summary>
    /// The parts of <paramref name="source"/> that went last: for each decomposed table and each of
    /// <paramref name="syncIdentifiers"/> that neither a live row nor a record the user deleted holds, the legacy id of the row
    /// deleted last with it. A part that had no row, and a table that keeps no sync identifier, are absent.
    /// </summary>
    Task<IReadOnlyDictionary<(Type Model, string SyncIdentifier), string>> GetFreedSyncIdentifiersAsync(
        string source, IReadOnlyCollection<string> syncIdentifiers, CancellationToken ct = default);

    /// <summary>The ids among <paramref name="legacyIds"/> a deleted row is stored under, whoever deleted it.</summary>
    Task<IReadOnlySet<string>> GetDeletedLegacyIdsAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <summary>
    /// The legacy ids of the live temp basals, profile activations, and override and temporary target
    /// spans that kept <c>isValid: false</c>. Only a record written before such an upload was stored
    /// deleted keeps it.
    /// </summary>
    Task<IReadOnlyList<string>> GetLiveInvalidLegacyIdsAsync(CancellationToken ct = default);

    /// <summary>
    /// Stores <paramref name="records"/> and <paramref name="spans"/> as rows already deleted, in one
    /// save: nothing reads them live, and nothing a live write sets off (deduplication, a change
    /// broadcast, the settling of the records around them) runs for them. The delete is attributed as
    /// the scope's audit actor attributes it.
    /// </summary>
    Task StoreDeletedAsync(
        IReadOnlyCollection<Models.V4.IV4Record> records, IReadOnlyCollection<StateSpan> spans,
        CancellationToken ct = default);

    /// <summary>
    /// Moves <paramref name="source"/>'s records under each client id onto one of its
    /// <paramref name="equivalents"/>: the one at a stored record's time, else the first. A client id
    /// whose records the user deleted keeps them, and a copy of each is stored under every equivalent.
    /// An id something already holds is neither moved to nor copied to.
    /// </summary>
    /// <param name="source">The source whose records are moved.</param>
    /// <param name="equivalents">The treatments sharing each client id, in the order they were delivered.</param>
    /// <param name="ct">Cancels the operation.</param>
    Task<ClientIdRekey> RekeyClientIdsAsync(
        string source, IReadOnlyList<ClientIdEquivalent> equivalents, CancellationToken ct = default);

    /// <summary>
    /// Gives each live row of <paramref name="handovers"/> the legacy id of the record it now holds, and clears
    /// what it keeps of the sends of the record it held before: that record's sends name its own documents, and
    /// kept here they would make a copy of the new one read as an echo or an upstream edit of them.
    /// </summary>
    /// <remarks>
    /// These rows keep their id and their sends:
    /// <list type="bullet">
    /// <item>one that no longer holds <see cref="LegacyIdHandover.From"/>;</item>
    /// <item>one whose <see cref="LegacyIdHandover.From"/> no live row or treatment span holds beside the rows of
    /// <paramref name="handovers"/>: it is all that says the record it held before is stored, and was sent;</item>
    /// <item>one whose <see cref="LegacyIdHandover.To"/> a live row of its table, or a record the user deleted from
    /// it, holds.</item>
    /// </list>
    /// </remarks>
    /// <returns>The ids of the rows that took their new legacy id.</returns>
    Task<IReadOnlySet<Guid>> HandOverAsync(IReadOnlyCollection<LegacyIdHandover> handovers, CancellationToken ct = default);

    /// <summary>
    /// Gives the rows a document stored under its own <c>_id</c> the key it names, in each table where nothing holds
    /// that key: no live row, and no row a person deleted before the copy was stored. A row the system deleted holds
    /// nothing. The document is then written onto those rows instead of beside them.
    /// </summary>
    /// <returns>How many rows took their key.</returns>
    Task<int> GatherCopiesAsync(IReadOnlyCollection<SecondCopy> copies, CancellationToken ct = default);

    /// <summary>
    /// Marks the live carbs under each key of <paramref name="waiting"/> with its <see cref="StoredFingerprint.KeptForSplit"/>,
    /// whichever source stored them, and takes the mark off those under <paramref name="written"/>.
    /// </summary>
    Task MarkCarbsKeptForSplitAsync(
        IReadOnlyDictionary<string, string> waiting, IReadOnlyCollection<string> written, CancellationToken ct = default);

    /// <summary>
    /// The upstream fingerprint of each of <paramref name="source"/>'s rows under
    /// <paramref name="legacyIds"/>, by legacy id. An id with no such row is absent.
    /// </summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<StoredFingerprint>>> GetFingerprintsFromSourceAsync(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <summary>
    /// Marks the live temp basals under <paramref name="legacyIds"/> as <see cref="StoredFingerprint.KeptForUnread"/>,
    /// whichever source stored them.
    /// </summary>
    Task MarkTempBasalsKeptForUnreadAsync(IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <summary>The ids among <paramref name="legacyIds"/> whose live temp basal is <see cref="StoredFingerprint.KeptForUnread"/>.</summary>
    Task<IReadOnlySet<string>> GetTempBasalsKeptForUnreadAsync(
        IReadOnlyCollection<string> legacyIds, CancellationToken ct = default);

    /// <inheritdoc cref="IFingerprintedLegacyKeys.StampUnfingerprintedAsync"/>
    Task StampUnfingerprintedAsync(
        string source, IReadOnlyDictionary<string, string> fingerprints, CancellationToken ct = default);
}

/// <summary>
/// A document read from Nightscout that is stored under the key it names, <paramref name="Key"/>, and may be stored
/// a second time under its own <c>_id</c>, <paramref name="CopyId"/>, by a pull that did not find the key.
/// Both are in the form of <see cref="LegacyIdCase.Stored"/>.
/// </summary>
public sealed record SecondCopy(string Key, string CopyId);

/// <summary>The upstream fingerprint one stored row carries.</summary>
/// <param name="Fingerprint">The fingerprint, or <c>null</c> when the row carries none.</param>
/// <param name="Model">The model the row is stored as: one of the decomposed tables', or <see cref="StateSpan"/>.</param>
public readonly record struct StoredFingerprint(string? Fingerprint, Type Model)
{
    /// <summary>
    /// What a temp basal carries in place of a fingerprint when its document has become a dose that could not be read
    /// (<see cref="Treatment.UnreadDoses"/>): it stands in for that dose until a version that can be read replaces it.
    /// The next write from its source stamps the fingerprint again.
    /// </summary>
    public const string KeptForUnread = "kept for an unread dose";

    /// <summary>
    /// What the carbs of a meal carry in place of a fingerprint when Nightscout split them from its document and the
    /// document that has them now is not stored yet: the event type and the time that document will have, in Unix
    /// milliseconds. The next write of the carbs from their source replaces it.
    /// </summary>
    public static string KeptForSplit(string? eventType, long mills) =>
        $"{SplitPrefix}{mills} {eventType?.Trim().ToLowerInvariant()}";

    /// <summary>Whether <paramref name="fingerprint"/> is a <see cref="KeptForSplit"/>.</summary>
    public static bool IsKeptForSplit(string? fingerprint) =>
        fingerprint?.StartsWith(SplitPrefix, StringComparison.Ordinal) == true;

    private const string SplitPrefix = "kept for split carbs at ";
}

/// <param name="Held">Every id a re-upload would find stored.</param>
/// <param name="DeletedByUser">The ids in <paramref name="Held"/> held only by a record the user deleted.</param>
public sealed record HeldLegacyIds(IReadOnlySet<string> Held, IReadOnlySet<string> DeletedByUser)
{
    public static HeldLegacyIds None { get; } = new(new HashSet<string>(), new HashSet<string>());
}

/// <summary>
/// A row holding <paramref name="LegacyId"/>, whether it is <paramref name="Live"/> or a tombstone, and its
/// client ids by <see cref="TreatmentClientId.Fields"/>, null at each field it keeps none of.
/// </summary>
public sealed record HeldClientIds(string LegacyId, bool Live, IReadOnlyList<string?> ClientIds);

/// <summary>The rows of the decomposed tables and the treatment spans one read found.</summary>
public sealed record StoredTreatmentRecords(IReadOnlyList<Models.V4.IV4Record> Records, IReadOnlyList<StateSpan> Spans);

/// <summary>
/// A live row a treatment was decomposed into, as the model type its table is served as, with the sync key
/// <c>(data_source, sync_identifier)</c> it is stored under; <paramref name="SyncIdentifier"/> is null for a
/// table that keeps none. <paramref name="IsExtendedBolus"/> marks the extended part of a Combo Bolus
/// (<see cref="Nocturne.Core.Models.V4.TempBasal.ExtendedBolusRate"/>), <paramref name="IsUploadedCalculation"/> a
/// calculation that is no pump connector's (<see cref="TreatmentUploadedEventType.For(Nocturne.Core.Models.V4.BolusCalculation, Nocturne.Core.Models.V4.Bolus?)"/>).
/// </summary>
public sealed record StoredGroupRow(
    Type Model, string LegacyId, Guid? CorrelationId, string? DataSource, string? SyncIdentifier, bool IsExtendedBolus = false,
    bool IsUploadedCalculation = false);

/// <summary>A treatment delivered under <paramref name="ClientId"/> with its own <paramref name="Id"/>.</summary>
public sealed record ClientIdEquivalent(string ClientId, string Id, long Mills);

/// <summary>
/// The row <paramref name="RowId"/> of the table served as <paramref name="Model"/>, stored under the legacy id
/// <paramref name="From"/> and written with the record <paramref name="To"/> names.
/// </summary>
public sealed record LegacyIdHandover(Type Model, Guid RowId, string From, string To);

/// <param name="Moved">The records moved onto a server id.</param>
/// <param name="Written">Whether anything was moved or copied.</param>
public sealed record ClientIdRekey(int Moved, bool Written);
