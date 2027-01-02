using Nocturne.Connectors.Core.Services;
using System.Runtime.InteropServices;
using System.Text.Json;
using Nocturne.API.Services.Audit;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.V4;

/// <summary>
/// The bulk create-or-update-by-<c>LegacyId</c> writes, the write onto a row resolved by its id, and
/// the correlation and attribution rules shared by the repository-backed decomposers.
/// </summary>
public abstract class DecomposerBase
{
    protected ILogger Logger { get; }

    protected DecomposerBase(ILogger logger) => Logger = logger;

    /// <summary>
    /// A stable hash of the fields that define what an upstream record says, for
    /// <see cref="UpstreamFingerprintScope"/>. A decomposer's field list is fixed: adding a field
    /// re-applies every stored record it covers once, overwriting edits made in Nocturne.
    /// </summary>
    internal static string Fingerprint(object?[] fields) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(fields))));

    /// <summary>
    /// Clears the upstream fingerprint of the rows stored under <paramref name="legacyIds"/>, whatever their
    /// source, when their records are decomposed with no connector publish under way, per
    /// <see cref="UpstreamFingerprintScope"/>.
    /// </summary>
    internal static IDisposable? OpenRestatedScope(IEnumerable<string?> legacyIds) =>
        UpstreamFingerprintScope.IsOpen
            ? null
            : UpstreamFingerprintScope.OpenRestated(
                legacyIds.OfType<string>().ToHashSet(StringComparer.Ordinal));

    /// <summary>
    /// Writes <paramref name="model"/> onto <paramref name="stored"/>, a row its caller resolved by its
    /// own id rather than a legacy id, so it may carry none or another one for a bulk upsert to match
    /// it by; or creates <paramref name="model"/> when nothing is stored, counting a create the
    /// recreation guard refuses in <see cref="DecompositionResult.SkippedDeleted"/>. A model that
    /// resolved no device keeps the stored one, as a bulk upsert does
    /// (<see cref="IPatientDeviceLinked"/>).
    /// </summary>
    protected static async Task WriteOntoStoredAsync<TRecord>(
        IV4Repository<TRecord> repository,
        TRecord? stored,
        TRecord model,
        DecompositionResult result,
        WriteOrigin origin,
        CancellationToken ct)
        where TRecord : class, IV4Record
    {
        if (stored is null)
        {
            try
            {
                result.CreatedRecords.Add(await repository.CreateAsync(model, origin, ct));
            }
            catch (RecreationBlockedException)
            {
                result.SkippedDeleted++;
            }
            return;
        }

        KeepStoredDevice(model, stored);
        model.Id = stored.Id;
        result.UpdatedRecords.Add(await repository.UpdateAsync(stored.Id, model, origin, ct));
    }

    /// <summary>Gives <paramref name="model"/> the device of <paramref name="stored"/>, the row it is written onto, when it resolved none.</summary>
    protected static void KeepStoredDevice(IV4Record model, IV4Record stored)
    {
        if (model is IPatientDeviceLinked { PatientDeviceId: null } linked && stored is IPatientDeviceLinked storedLink)
            linked.PatientDeviceId = storedLink.PatientDeviceId;
    }

    /// <summary>
    /// One table's <see cref="ILegacyKeyedRepository{TRecord}.GetCorrelationIdsByLegacyIdAsync"/>.
    /// </summary>
    protected delegate Task<IEnumerable<LegacyCorrelation>> StoredCorrelationLookup(
        IEnumerable<string> legacyIds, CancellationToken ct);

    /// <summary>
    /// The correlation id the stored rows of each of <paramref name="legacyIds"/> already carry,
    /// taken from the first of <paramref name="tables"/> that holds one.
    /// </summary>
    /// <remarks>
    /// A re-send keeps that id rather than minting a fresh one, so an unchanged re-send stays
    /// unchanged (<see cref="BulkUpsertAsync{TRecord}"/>), and a group row that carries no legacy id of
    /// its own is found only through the stored id. Stamping every sibling with the one id also converges
    /// a group that has forked.
    /// </remarks>
    protected static async Task<Dictionary<string, Guid>> GetStoredCorrelationIdsAsync(
        IEnumerable<string?> legacyIds, IReadOnlyList<StoredCorrelationLookup> tables, CancellationToken ct)
    {
        var correlationIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var ids = legacyIds.OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
            return correlationIds;

        foreach (var table in tables)
        {
            foreach (var stored in await table(ids, ct))
                correlationIds.TryAdd(stored.LegacyId, stored.CorrelationId);
        }

        return correlationIds;
    }

    /// <summary>
    /// The correlation id to write <paramref name="legacyId"/>'s group under: the stored one from
    /// <see cref="GetStoredCorrelationIdsAsync"/>, else one minted and recorded in
    /// <paramref name="correlationIds"/> so the batch's duplicates of the legacy id share it.
    /// </summary>
    /// <param name="legacyId">The legacy id of the group.</param>
    /// <param name="correlationIds">The ids known so far.</param>
    /// <param name="mint">Makes the id of a group that has none; a fresh one when not given.</param>
    protected static Guid CorrelationIdFor(
        string? legacyId, Dictionary<string, Guid> correlationIds, Func<string, Guid>? mint = null)
    {
        if (legacyId is null)
            return Guid.CreateVersion7();
        if (!correlationIds.TryGetValue(legacyId, out var correlationId))
            correlationIds[legacyId] = correlationId = mint?.Invoke(legacyId) ?? Guid.CreateVersion7();
        return correlationId;
    }

    /// <summary>
    /// The id forms beyond its legacy id and its own uuid that a table's records go upstream under,
    /// for <see cref="PointAtStoredRecordsAsync"/> to resolve back.
    /// </summary>
    [Flags]
    protected enum WireForms
    {
        None = 0,

        /// <summary>A uuid-shaped legacy id as its 24-hex prefix (<see cref="MongoObjectId.FromGuid"/>).</summary>
        UuidPrefix = 1,

        /// <summary>Any other non-ObjectId legacy id as its hash (<see cref="MongoObjectId.Coerce"/>).</summary>
        Hashed = 2,

        /// <summary>A record that carries a legacy id, under its own uuid or that uuid's 24-hex prefix.</summary>
        KeyedOwnId = 4,

        /// <summary>
        /// A meal's carbs as write-back splits them off a meal stored as one record, under the hash of
        /// <see cref="PreBolusSplit.WriteBackCarbsId"/> of the meal's legacy id.
        /// </summary>
        PreBolusCarbs = 8,
    }

    /// <summary>One table a legacy record decomposes into, for <see cref="PointAtStoredRecordsAsync"/>.</summary>
    /// <param name="Held">The ids among those given that the table holds as legacy ids
    /// (<see cref="ILegacyKeyedRepository{TRecord}.GetHeldLegacyIdsAsync"/>).</param>
    /// <param name="Resolvers">The lookups of the <see cref="WireForms"/> the table's records go upstream under.</param>
    /// <param name="FindOwnIds"><see cref="ILegacyKeyedRepository{TRecord}.FindUnkeyedOwnIdsAsync"/>.</param>
    /// <param name="AdoptOwnIds">
    /// <see cref="ILegacyKeyedRepository{TRecord}.AdoptOwnIdsAsync"/>, as the ids taken and the group of each.
    /// </param>
    /// <param name="AdoptByCorrelation"><see cref="ILegacyKeyedRepository{TRecord}.AdoptLegacyIdsByCorrelationAsync"/>.</param>
    /// <param name="WriteBackMaySend"><see cref="ILegacyKeyedRepository{TRecord}.GetLegacyIdsWriteBackMaySendAsync"/>.</param>
    /// <param name="PulledOnly">
    /// Whether only the documents read from Nightscout are looked up in the table: those of
    /// a table whose records no other uploader names but by their legacy id, which the upserts match unaided.
    /// </param>
    protected readonly record struct KeyedTable(
        Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlySet<string>>> Held,
        IReadOnlyList<WireIdResolver> Resolvers,
        Func<IReadOnlyCollection<string>, string, CancellationToken, Task<IEnumerable<UnkeyedOwnId>>> FindOwnIds,
        Func<IReadOnlyCollection<string>, CancellationToken, Task<IEnumerable<(string LegacyId, Guid? CorrelationId)>>> AdoptOwnIds,
        Func<IReadOnlyDictionary<Guid, string>, CancellationToken, Task<int>> AdoptByCorrelation,
        Func<IReadOnlyCollection<string>, string, CancellationToken, Task<IEnumerable<WriteBackSendable>>> WriteBackMaySend,
        bool PulledOnly = false)
    {
        /// <summary>
        /// Whether the pull under way leaves the table's rows as they are (<see cref="SwitchedOffRecords"/>). They still
        /// name the record, but say nothing of whether its other rows have what a document holds.
        /// </summary>
        public bool LeftOut { get; init; }
    }

    /// <summary>
    /// One <see cref="WireForms"/> lookup. <paramref name="PulledOnly"/> keeps it to the ids of
    /// documents read from Nightscout, the only ones that carry that form, and gives it
    /// the time those documents span (<see cref="PulledWindow"/>); <paramref name="TakesUuids"/>
    /// offers it a canonical uuid besides the ObjectIds every lookup takes.
    /// </summary>
    protected readonly record struct WireIdResolver(
        Func<IReadOnlyCollection<string>, PulledWindow, CancellationToken, Task<IEnumerable<WireLegacyId>>> Resolve,
        bool PulledOnly,
        bool TakesUuids = false);

    /// <summary>
    /// The time the pulled documents of a batch span, widened by <see cref="PulledWindowMargin"/>, or a time that no
    /// record has when none has one. It bounds the search of the records whose hash is not stored yet
    /// (<see cref="ILegacyKeyedRepository{TRecord}.ResolveHashedLegacyIdsAsync"/>).
    /// </summary>
    protected readonly record struct PulledWindow(DateTime From, DateTime To);

    /// <summary>How far a pulled copy's time may lie from its record's, such as after an edit moved it.</summary>
    private static readonly TimeSpan PulledWindowMargin = TimeSpan.FromDays(1);

    protected static KeyedTable Table<TRecord>(ILegacyKeyedRepository<TRecord> repository, WireForms forms)
        where TRecord : class, IV4Record
        => new(
            async (ids, ct) => (await repository.GetHeldLegacyIdsAsync(ids, ct)).Held,
            Resolvers(
                forms,
                repository.ResolveUuidLegacyIdsAsync,
                repository.ResolveHashedLegacyIdsAsync,
                repository.ResolvePreBolusCarbsLegacyIdsAsync,
                repository.ResolveKeyedOwnIdsAsync),
            async (ids, source, ct) => await repository.FindUnkeyedOwnIdsAsync(ids, source, ct),
            async (ids, ct) => (await repository.AdoptOwnIdsAsync(ids, ct)).Select(r => (r.LegacyId!, r.CorrelationId)),
            repository.AdoptLegacyIdsByCorrelationAsync,
            repository.GetLegacyIdsWriteBackMaySendAsync);

    /// <summary>
    /// The state spans a legacy treatment is stored as. A span is read back as a treatment only when it
    /// carries a legacy id, so no copy can name one that has none, and none is adopted. Only write-back
    /// sends a span under another form of its key, so only a pulled copy is looked up.
    /// </summary>
    protected static KeyedTable Table(StateSpanLegacyKeys spans, WireForms forms)
        => new(
            async (ids, ct) => (await spans.GetHeldLegacyIdsAsync(ids, ct)).Held,
            Resolvers(
                forms,
                spans.ResolveUuidLegacyIdsAsync,
                spans.ResolveHashedLegacyIdsAsync,
                preBolusCarbs: null,
                spans.ResolveKeyedOwnIdsAsync),
            (_, _, _) => Task.FromResult(Enumerable.Empty<UnkeyedOwnId>()),
            (_, _) => Task.FromResult(Enumerable.Empty<(string, Guid?)>()),
            (_, _) => Task.FromResult(0),
            spans.GetLegacyIdsWriteBackMaySendAsync,
            PulledOnly: true);

    private static List<WireIdResolver> Resolvers(
        WireForms forms,
        Func<IReadOnlyCollection<string>, CancellationToken, Task<IEnumerable<WireLegacyId>>> uuidPrefix,
        Func<IReadOnlyCollection<string>, DateTime, DateTime, CancellationToken, Task<IEnumerable<WireLegacyId>>> hashed,
        Func<IReadOnlyCollection<string>, DateTime, DateTime, CancellationToken, Task<IEnumerable<WireLegacyId>>>? preBolusCarbs,
        Func<IReadOnlyCollection<string>, CancellationToken, Task<IEnumerable<WireLegacyId>>> keyedOwnId)
    {
        var resolvers = new List<WireIdResolver>();
        if (forms.HasFlag(WireForms.UuidPrefix))
            resolvers.Add(new((ids, _, ct) => uuidPrefix(ids, ct), PulledOnly: false));
        if (forms.HasFlag(WireForms.Hashed))
            resolvers.Add(new((ids, window, ct) => hashed(ids, window.From, window.To, ct), PulledOnly: true));
        if (forms.HasFlag(WireForms.PreBolusCarbs))
        {
            if (preBolusCarbs is null)
                throw new ArgumentException($"{WireForms.PreBolusCarbs} needs a lookup for it.", nameof(forms));
            resolvers.Add(new((ids, window, ct) => preBolusCarbs(ids, window.From, window.To, ct), PulledOnly: true));
        }
        if (forms.HasFlag(WireForms.KeyedOwnId))
            resolvers.Add(new((ids, _, ct) => keyedOwnId(ids, ct), PulledOnly: false, TakesUuids: true));
        return resolvers;
    }

    /// <summary>
    /// Where <see cref="PlanStoredIdentitiesAsync"/> points one document: the id it is stored under,
    /// whether a record with no legacy id takes that id first, and whether it is a write-back echo.
    /// </summary>
    protected sealed record PlannedIdentity(string? Id, bool Adopt, bool Echo)
    {
        /// <summary>
        /// The <c>_id</c> the document came with, which it is planned again by when the record of an
        /// <see cref="Adopt"/> no longer takes the id.
        /// </summary>
        public string? DocumentId { get; init; }

        /// <summary>
        /// The document is an edit made upstream to a record write-back sent: it differs from the
        /// document that record is known to match. It is applied, keeping the record's
        /// <see cref="Owner"/>.
        /// </summary>
        public bool UpstreamEdit { get; init; }

        /// <summary>The data source of the record an <see cref="UpstreamEdit"/> is applied to.</summary>
        public string? Owner { get; init; }

        /// <summary>
        /// Whether upstream had accepted a send of the record an <see cref="UpstreamEdit"/> is applied to, which
        /// the applied edit keeps (<see cref="WriteBackFingerprint.Applied"/>).
        /// </summary>
        public bool RecordAccepted { get; init; }

        /// <summary>
        /// The document is one half of a meal write-back split (<see cref="PreBolusSplit.ForWriteBack"/>)
        /// and changed upstream: the record went or is going upstream split, or the document came back
        /// under the id write-back sends the carbs under. It names the whole meal's record, which the
        /// half alone cannot be applied to without dropping the other half, so it stays an
        /// <see cref="Echo"/>.
        /// </summary>
        public bool ChangedSplitHalf { get; init; }

        /// <summary>
        /// The document's own <c>_id</c>, when it names a record by another id and rows are stored under that
        /// <c>_id</c> too: an earlier pull did not find the record, and stored the document a second time.
        /// </summary>
        public SecondCopy? StoredTwice { get; init; }

        /// <summary>
        /// The <see cref="Echo"/> is known to be what the record was sent as, or an older copy of it. Without that, an
        /// echo is only a document of a record that keeps nothing to compare it with, or one under an older id that the source
        /// could not be asked about, and may say something newer.
        /// </summary>
        public bool KnownEcho { get; init; }

        /// <summary>What the document is to the record it names.</summary>
        public PulledCopy Copy => Echo ? PulledCopy.Echo : UpstreamEdit ? PulledCopy.UpstreamEdit : PulledCopy.Unsent;
    }

    /// <summary>
    /// What the rows a legacy id names say of write-back, across the tables that hold it. Its live rows
    /// govern; the user's deletions only when no row of it is live, since a deletion keeps what was sent
    /// before it.
    /// </summary>
    private sealed class SentState
    {
        private readonly List<string> _live = [];
        private readonly List<string> _deleted = [];
        private readonly HashSet<string> _taken = new(StringComparer.Ordinal);
        private bool _anyLive;

        public string? Owner { get; private set; }

        /// <summary>The first row that governs, where the lookup names it.</summary>
        public StoredAt? Row { get; private set; }

        public void Add(string? owner, string? stored, bool live, StoredAt? row, bool leftOut)
        {
            if (live && !_anyLive)
                (Owner, Row) = (owner, row);
            else if (!_anyLive)
                (Owner, Row) = (Owner ?? owner, Row ?? row);
            _anyLive |= live;
            if (stored is null)
                return;
            (live ? _live : _deleted).Add(stored);
            if (!leftOut)
                _taken.Add(stored);
        }

        private List<string> Governing => _anyLive ? _live : _deleted;

        /// <summary>Whether any row keeps what was sent; a record sent before that was kept has none.</summary>
        public bool Kept => Governing.Count > 0;

        /// <summary>
        /// Whether a row that the pull writes keeps a send that <paramref name="names"/> the document. With none of those, a
        /// row that it leaves as it is answers, by <paramref name="namesWhole"/>: an edit that was applied in part is then
        /// one that the record has yet to take.
        /// </summary>
        public bool Matches(Func<string, bool> names, Func<string, bool> namesWhole) =>
            Governing.Any(_taken.Contains) ? Governing.Any(stored => _taken.Contains(stored) && names(stored)) : Governing.Any(namesWhole);

        /// <summary>
        /// Whether the record went upstream as the two halves of a split meal in a send upstream may
        /// hold: the confirmed one, or one begun after it (<see cref="WriteBackFingerprint.Sends"/>).
        /// </summary>
        public bool SentSplit => Governing.Any(stored => WriteBackFingerprint.Sends(stored).Any(send => send.Length > 1));

        /// <summary>
        /// Whether upstream accepted a send of the record's own document (<see cref="WriteBackFingerprint.OwnSendAccepted"/>).
        /// </summary>
        public bool SendAccepted => Governing.Any(WriteBackFingerprint.OwnSendAccepted);
    }

    /// <inheritdoc cref="NightscoutDocuments"/>
    protected static bool ReadFromNightscout => NightscoutDocuments.AreUnderWay;

    /// <summary>
    /// Whether the write under way removes no stored row, as an import does not, whatever its documents leave
    /// out or mark invalid. An upstream edit it so applies in part is not recorded as applied, so the next pull
    /// meets it as an edit again and settles the rest.
    /// </summary>
    protected static bool RemovesNothing => NightscoutImport.IsUnderWay;

    /// <inheritdoc cref="NightscoutImport.Rows"/>
    protected static ImportedRows? RowsOfImport => NightscoutImport.Rows;

    /// <summary>
    /// Whether the write under way leaves out and counts a record that carries no time of its own
    /// (<see cref="DecompositionResult.SkippedUndated"/>), as an import does: the time it arrives is not the
    /// record's. An upload or a connector's read is dated by its receipt.
    /// </summary>
    protected static bool SkipsUndated => NightscoutImport.IsUnderWay;

    /// <summary>
    /// Points each incoming document at the stored record it came from, before the legacy-id
    /// upserts run: <see cref="PlanStoredIdentitiesAsync"/>, then
    /// <see cref="ApplyStoredIdentitiesAsync"/>.
    /// </summary>
    /// <returns>The echoes among <paramref name="documents"/>, which the caller stores nothing for.</returns>
    protected static async Task<IReadOnlySet<TDocument>> PointAtStoredRecordsAsync<TDocument>(
        IEnumerable<TDocument> documents,
        IReadOnlyList<KeyedTable> tables,
        CancellationToken ct,
        Func<string, bool>? uploadedNameCanNameRecord = null)
        where TDocument : ProcessableDocumentBase
    {
        Task<Dictionary<TDocument, PlannedIdentity>> PlanAsync(IEnumerable<TDocument> planned) =>
            PlanStoredIdentitiesAsync(planned, tables, ct, uploadedNameCanNameRecord);
        var applied = await ApplyStoredIdentitiesAsync(await PlanAsync(documents), tables, PlanAsync, ct);
        return new HashSet<TDocument>(applied.Where(p => p.Value.Echo).Select(p => p.Key), ReferenceEqualityComparer.Instance);
    }

    /// <summary><see cref="ILegacyKeyedRepository{TRecord}.ResolveHashedLegacyIdsAsync"/> of one table.</summary>
    protected delegate Task<IEnumerable<WireLegacyId>> HashedIdLookup(
        IReadOnlyCollection<string> ids, DateTime from, DateTime to, CancellationToken ct);

    /// <summary>
    /// Gives each uploaded document whose id is the ObjectId a stored text id is served as (<see cref="MongoObjectId.Coerce"/>)
    /// that stored id. A re-send carries the time of the record it read, so only the ids stored about each document's time
    /// are hashed. The first of <paramref name="lookups"/> that resolves an id decides it.
    /// </summary>
    protected static async Task SettleServedIdsAsync<TDocument>(
        IEnumerable<TDocument> documents, Func<TDocument, DateTime> timeOf, IReadOnlyList<HashedIdLookup> lookups,
        CancellationToken ct)
        where TDocument : ProcessableDocumentBase
    {
        List<(TDocument Document, long Ticks)> window = [];
        foreach (var next in documents.Where(d => MongoObjectId.IsObjectId(d.Id))
                     .Select(d => (Document: d, timeOf(d).Ticks)).OrderBy(d => d.Ticks).ToList())
        {
            if (window.Count > 0 && next.Ticks - window[^1].Ticks > ServedIdWindowGap.Ticks)
            {
                await SettleAsync(window);
                window = [];
            }

            window.Add(next);
        }

        if (window.Count > 0)
            await SettleAsync(window);

        async Task SettleAsync(List<(TDocument Document, long Ticks)> named)
        {
            var from = new DateTime(Math.Max(named[0].Ticks - ServedIdMargin.Ticks, DateTime.MinValue.Ticks), DateTimeKind.Utc);
            var to = new DateTime(Math.Min(named[^1].Ticks + ServedIdMargin.Ticks, DateTime.MaxValue.Ticks), DateTimeKind.Utc);
            HashSet<string> ids = [.. named.Select(d => d.Document.Id!)];
            var stored = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var lookup in lookups)
            {
                foreach (var hit in await lookup(ids, from, to, ct))
                    stored.TryAdd(hit.WireId, hit.LegacyId);
            }

            foreach (var (document, _) in named)
                document.Id = stored.GetValueOrDefault(document.Id!, document.Id!);
        }
    }

    /// <summary>How far the time of a re-sent document may lie from the stored record's.</summary>
    private static readonly TimeSpan ServedIdMargin = TimeSpan.FromHours(1);

    /// <summary>How far apart two documents of a batch may be and still be looked up in one read of the ids between them.</summary>
    private static readonly TimeSpan ServedIdWindowGap = TimeSpan.FromDays(1);

    /// <summary>
    /// Works out, reading only, which stored record each document names: by its legacy id, or by a
    /// wire form of it (<see cref="WireForms"/>), or, for a record with no legacy id, by its own
    /// uuid, which that record then adopts as its legacy id. A copy of a record Nightscout
    /// write-back sent upstream then updates the record in place, or finds the user's deletion,
    /// instead of being stored a second time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The document's <see cref="ProcessableDocumentBase.UpstreamIdentifier"/> is tried first: it is
    /// where write-back puts the record's key, which survives every Nightscout version (see the
    /// Nightscout connector's <c>UpstreamIdentityJson</c>). It is taken only when it names a stored
    /// record. Otherwise it is some other client's identifier, and the document's <c>_id</c> is
    /// tried the same way; a <c>_id</c> that names nothing stays as it is.
    /// </para>
    /// <para>
    /// A document read from Nightscout (<see cref="ReadFromNightscout"/>) that names a record write-back may have sent
    /// upstream (<see cref="ILegacyKeyedRepository{TRecord}.GetLegacyIdsWriteBackMaySendAsync"/>) is
    /// that record's write-back echo when the record keeps no fingerprint of the document it matches
    /// (it was sent before one was kept, or its table keeps none), or when
    /// <paramref name="sentCopy"/> says what it keeps names the document. The caller writes nothing
    /// for an echo: the document is the record as it was when it was sent, so writing it would undo an
    /// edit made in Nocturne since. A document with any other fingerprint is an edit made
    /// upstream (<see cref="PlannedIdentity.UpstreamEdit"/>), which the caller applies under the
    /// record's own data source. Any other record it names, such as one only a
    /// Nightscout migration imported, is the upstream's own, and the write updates it, claiming it when no
    /// uploader is named as its source (<c>StoredDataSourceExtensions</c>).
    /// </para>
    /// <para>
    /// A record an app or a connector took back holds nothing, so a document that names it is stored again, but for one that
    /// says what write-back sent of it (<see cref="WriteBackSendable.Swept"/>): that one is still there because its removal
    /// did not reach Nightscout, or because the pull read it before.
    /// </para>
    /// <para>
    /// Of several documents read from Nightscout that name one record by different ids write-back sent, the
    /// current copy decides, whatever the order of reading: the first write-back would look for to write an
    /// edit onto, an <c>identifier</c> before an <c>_id</c> and the form it now sends
    /// (<paramref name="sentUnder"/>) before the older ones: the prefix of the row's uuid, the legacy id, and
    /// that uuid in full. The others are what an earlier write-back left, and are echoes, except a document
    /// under the legacy id an uploader gave the record, which is that uploader's own.
    /// </para>
    /// <para>
    /// The current copy may also be outside <paramref name="documents"/>: on another page, or at a time the pull does
    /// not read. So a document under one of the older ids that reads as an edit is one only when
    /// <paramref name="isOutdated"/> says the source holds no more current copy. Without it such a document is taken
    /// as an edit.
    /// </para>
    /// </remarks>
    /// <param name="documents">The documents to look up, all read from Nightscout or none.</param>
    /// <param name="tables">The tables the documents decompose into. The first that resolves an id decides it.</param>
    /// <param name="ct">Stops the lookups.</param>
    /// <param name="uploadedNameCanNameRecord">
    /// Which ids of a document another uploader sent may name a stored record; by default its own
    /// uuid or that uuid's prefix (<see cref="MongoObjectId.TryGetOwnIdRange"/>).
    /// </param>
    /// <param name="sentCopy">
    /// Whether what a row of its record keeps (<see cref="WriteBackSendable.SentFingerprint"/>) names a
    /// document read from Nightscout as one Nocturne may have sent; with none, every such copy of a record
    /// write-back may have sent is its echo.
    /// </param>
    /// <param name="sentWhole">
    /// As <paramref name="sentCopy"/>, but not for an edit that was applied in part (<see cref="WriteBackFingerprint.InPart"/>).
    /// Null when the records have no such parts.
    /// </param>
    /// <param name="namesSplitHalf">
    /// Whether a name a document came back under is one write-back sends only a half of the
    /// record a legacy id names under (<see cref="PlannedIdentity.ChangedSplitHalf"/>).
    /// </param>
    /// <param name="sentUnder">
    /// The id write-back now sends a record under, by the id it is known by; that id itself by default.
    /// </param>
    /// <param name="isOutdated">Whether the source holds a more current copy of the record a document names by an older id.</param>
    protected static async Task<Dictionary<TDocument, PlannedIdentity>> PlanStoredIdentitiesAsync<TDocument>(
        IEnumerable<TDocument> documents,
        IReadOnlyList<KeyedTable> tables,
        CancellationToken ct,
        Func<string, bool>? uploadedNameCanNameRecord = null,
        Func<TDocument, string, bool>? sentCopy = null,
        Func<TDocument, string, bool>? sentWhole = null,
        Func<string, string, bool>? namesSplitHalf = null,
        Func<string, string?>? sentUnder = null,
        Func<TDocument, OlderName<TDocument>, Task<bool>>? isOutdated = null)
        where TDocument : ProcessableDocumentBase
    {
        var all = documents.Distinct<TDocument>(ReferenceEqualityComparer.Instance).ToList();
        var fromNightscout = ReadFromNightscout;
        sentUnder ??= id => id;
        var pulled = fromNightscout ? all : [];
        if (!fromNightscout)
            tables = [.. tables.Where(t => !t.PulledOnly)];
        var plans = new Dictionary<TDocument, PlannedIdentity>(ReferenceEqualityComparer.Instance);

        // Another uploader names a stored record only by the ids a v1 or v3 read serves: its legacy
        // id, which the upserts match unaided, or its own uuid or that uuid's prefix. A copy read
        // from Nightscout may carry any id write-back sends.
        var names = all.SelectMany(NamesOf)
            .Where(fromNightscout ? _ => true : uploadedNameCanNameRecord ?? (n => MongoObjectId.TryGetOwnIdRange(n, out _, out _)))
            .ToHashSet(StringComparer.Ordinal);
        if (names.Count == 0)
        {
            foreach (var document in all)
                plans[document] = new PlannedIdentity(document.Id, Adopt: false, Echo: false);
            return plans;
        }

        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (var table in tables)
            held.UnionWith(await table.Held(names, ct));

        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        // A document whose identifier is held needs nothing looked up under its _id.
        var unsettled = all
            .Where(d => !(IdentifierOf(d) is { } identifier && held.Contains(identifier)))
            .SelectMany(NamesOf)
            .Where(n => names.Contains(n) && !held.Contains(n))
            .ToHashSet(StringComparer.Ordinal);
        var wireIds = unsettled
            .Where(n => MongoObjectId.IsObjectId(n) || MongoObjectId.TryGetOwnIdRange(n, out _, out _))
            .ToHashSet(StringComparer.Ordinal);
        var pulledTimes = pulled.Where(d => d.Mills > 0 && RepresentableInstant.Holds(d.Mills)).Select(d => d.Mills).ToList();
        var window = pulledTimes.Count == 0
            ? new PulledWindow(DateTime.UnixEpoch, DateTime.UnixEpoch)
            : new PulledWindow(
                DateTimeOffset.FromUnixTimeMilliseconds(pulledTimes.Min()).UtcDateTime - PulledWindowMargin,
                DateTimeOffset.FromUnixTimeMilliseconds(pulledTimes.Max()).UtcDateTime + PulledWindowMargin);
        foreach (var table in tables)
        {
            foreach (var (resolve, pulledOnly, takesUuids) in table.Resolvers)
            {
                if (pulledOnly && !fromNightscout)
                    continue;
                var candidates = wireIds
                    .Where(n => !resolved.ContainsKey(n) && (takesUuids || MongoObjectId.IsObjectId(n)))
                    .ToHashSet(StringComparer.Ordinal);
                if (candidates.Count == 0)
                    continue;
                foreach (var hit in await resolve(candidates, window, ct))
                    resolved.TryAdd(hit.WireId, hit.LegacyId);
            }
        }

        var own = new Dictionary<string, UnkeyedOwnId>(StringComparer.Ordinal);
        var ownIds = unsettled
            .Where(n => !resolved.ContainsKey(n) && MongoObjectId.TryGetOwnIdRange(n, out _, out _))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            ownIds.ExceptWith(own.Keys);
            if (ownIds.Count == 0)
                break;
            foreach (var hit in await table.FindOwnIds(ownIds, DataSources.NightscoutConnector, ct))
                own.TryAdd(hit.WireId, hit);
        }

        var keyedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var document in pulled)
        {
            foreach (var name in NamesOf(document))
            {
                if (held.Contains(name))
                    keyedIds.Add(name);
                else if (resolved.TryGetValue(name, out var legacyId))
                    keyedIds.Add(legacyId);
            }
        }

        var maySend = new Dictionary<string, SentState>(StringComparer.Ordinal);
        var swept = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (fromNightscout)
            keyedIds.UnionWith(unsettled.Where(n => !resolved.ContainsKey(n) && !own.ContainsKey(n)));
        if (keyedIds.Count > 0)
        {
            foreach (var table in tables)
            {
                foreach (var sendable in await table.WriteBackMaySend(keyedIds, DataSources.NightscoutConnector, ct))
                {
                    if (!sendable.Swept)
                        Track(maySend, sendable.LegacyId, sendable.DataSource, sendable.SentFingerprint, sendable.Live, sendable.Row, table.LeftOut);
                    else if (sendable.SentFingerprint is { } sent)
                        (CollectionsMarshal.GetValueRefOrAddDefault(swept, sendable.LegacyId, out _) ??= []).Add(sent);
                }
            }
        }

        foreach (var (wireId, hit) in own.Where(o => o.Value.WriteBackMaySend))
            Track(maySend, wireId, hit.DataSource, hit.SentFingerprint, hit.Live, hit.Row);

        var named = all.ToDictionary(d => d, NameOf, ReferenceEqualityComparer.Instance);
        // A record with no legacy id takes one id, whichever of its names its documents came under.
        var taken = named.Values.OfType<RecordName>()
            .Where(n => n.IsOwn)
            .GroupBy(n => MongoObjectId.Coerce(n.Name)!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g =>
            {
                var fullest = g.MaxBy(n => n.Name.Length)!.Name;
                return g.MinBy(n => Rank(n, fullest))!.Name;
            }, StringComparer.Ordinal);
        string KeyOf(RecordName name) => name.IsOwn ? taken[MongoObjectId.Coerce(name.Name)!] : name.Key;
        bool IsSplitHalf(RecordName name) => namesSplitHalf?.Invoke(name.Name, KeyOf(name)) == true;

        var current = pulled.Select(d => named[d]).OfType<RecordName>()
            .Where(n => !IsSplitHalf(n))
            .GroupBy(KeyOf, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Min(n => Rank(n, g.Key)), StringComparer.Ordinal);

        // A legacy id with the shape of a uuid or its prefix is the record's own where an earlier pull gave it that id,
        // else its uploader's.
        var outranked = !fromNightscout ? [] : named.Values.OfType<RecordName>()
            .Where(n => !n.IsOwn && n.Name == n.Key && !IsSplitHalf(n)
                && MongoObjectId.TryGetOwnIdRange(n.Name, out _, out _) && Rank(n, n.Key).CompareTo(current[n.Key]) > 0)
            .Select(n => n.Name)
            .ToHashSet(StringComparer.Ordinal);
        var takenBefore = new HashSet<string>(StringComparer.Ordinal);
        await FindTakenBeforeAsync(outranked);

        foreach (var document in all)
        {
            if (named[document] is not { } name)
            {
                var sent = fromNightscout && NamesOf(document).Any(id => WasSentBeforeTheSweep(id, document));
                plans[document] = new PlannedIdentity(document.Id, Adopt: false, Echo: sent) { KnownEcho = sent };
                continue;
            }

            var key = KeyOf(name);
            var planned = new PlannedIdentity(key, Adopt: name.IsOwn, Echo: false)
            {
                DocumentId = document.Id,
                StoredTwice = fromNightscout ? StoredTwice(key, document.Id) : null,
            };
            plans[document] = IsSuperseded(name, key) ? planned with { Echo = true, KnownEcho = true } : Sent(planned, name, document);
        }

        if (isOutdated is null)
            return plans;

        // Two copies under one current form, by _id and by identifier, are not asked about: the connector lets the _id count
        // when it reads both, which is not how they rank here.
        var underOlderName = all
            .Where(d => plans[d].UpstreamEdit)
            .Select(d => (Document: d, Name: named[d]!, Key: KeyOf(named[d]!)))
            .Where(d => Rank(d.Name, d.Key).Form > 0)
            .ToList();
        await FindTakenBeforeAsync(underOlderName
            .Where(d => !d.Name.IsOwn && d.Name.Name == d.Key && MongoObjectId.TryGetOwnIdRange(d.Key, out _, out _))
            .Select(d => d.Key)
            .Except(outranked)
            .ToHashSet(StringComparer.Ordinal));
        foreach (var (document, name, key) in underOlderName)
        {
            if (!IsWriteBacksOwn(name, key) || maySend[name.Key].Row is not { } row)
                continue;

            var read = Rank(name, key);
            var older = new OlderName<TDocument>(
                key, name.Name, row, other => RankOf(other, key, row.Id) is { } rank && rank.CompareTo(read) < 0);
            if (await isOutdated(document, older))
                plans[document] = plans[document] with { UpstreamEdit = false, Echo = true };
        }

        return plans;

        async Task FindTakenBeforeAsync(IReadOnlyCollection<string> ids)
        {
            if (ids.Count == 0)
                return;

            foreach (var resolver in tables.SelectMany(t => t.Resolvers).Where(r => r.TakesUuids))
                takenBefore.UnionWith((await resolver.Resolve(ids, window, ct))
                    .Where(hit => hit.WireId == hit.LegacyId)
                    .Select(hit => hit.WireId));
        }

        // The rank of a document that is not of this call, which only its record's own names can say.
        (int Place, int Form)? RankOf(TDocument document, string key, Guid recordId)
        {
            RecordName? NamedBy(string? name, bool isIdentifier) =>
                name is { Length: > 0 }
                && (name == sentUnder(key) || LegacyIdCase.NamesUpstream(name, key)
                    || name == MongoObjectId.FromGuid(recordId) || LegacyIdCase.NamesUpstream(name, recordId.ToString()))
                    ? new RecordName(name, key, IsOwn: false, isIdentifier)
                    : null;

            var name = (IdentifierOf(document) is { } identifier ? NamedBy(identifier, isIdentifier: true) : null)
                       ?? NamedBy(document.Id, isIdentifier: document.UpstreamIdentifier == document.Id);
            return name is null ? null : Rank(name, key);
        }

        RecordName? NameOf(TDocument document) =>
            (IdentifierOf(document) is { } identifier ? Named(identifier, isIdentifier: true) : null)
            ?? Named(document.Id, isIdentifier: document.UpstreamIdentifier == document.Id);

        RecordName? Named(string? name, bool isIdentifier)
        {
            if (string.IsNullOrEmpty(name))
                return null;
            if (held.Contains(name))
                return new RecordName(name, name, IsOwn: false, isIdentifier);
            if (resolved.TryGetValue(name, out var legacyId))
                return new RecordName(name, legacyId, IsOwn: false, isIdentifier);
            return own.ContainsKey(name) ? new RecordName(name, name, IsOwn: true, isIdentifier) : null;
        }

        SecondCopy? StoredTwice(string key, string? documentId) =>
            documentId is { Length: > 0 } && held.Contains(documentId)
            && (Key: LegacyIdCase.Stored(key)!, CopyId: LegacyIdCase.Stored(documentId)!) is var ids && ids.Key != ids.CopyId
                ? new SecondCopy(ids.Key, ids.CopyId)
                : null;

        (int Place, int Form) Rank(RecordName name, string key) =>
            (name.IsIdentifier ? 0 : 1,
                name.Name == sentUnder(key) ? 0
                : name.Name == key ? 2
                : MongoObjectId.IsObjectId(name.Name) ? 1 : 3);

        bool IsSuperseded(RecordName name, string key) =>
            fromNightscout && !IsSplitHalf(name) && IsWriteBacksOwn(name, key)
            && Rank(name, key).CompareTo(current[key]) > 0;

        // Whether write-back gave the document its name, and not the uploader the record is known by.
        bool IsWriteBacksOwn(RecordName name, string key) =>
            name.IsOwn || name.Name != key || takenBefore.Contains(key);

        bool WasSentBeforeTheSweep(string key, TDocument document) =>
            sentCopy is not null && !held.Contains(key) && swept.TryGetValue(key, out var sends) && sends.Any(sent => sentCopy(document, sent));

        PlannedIdentity Sent(PlannedIdentity planned, RecordName name, TDocument document)
        {
            if (!fromNightscout)
                return planned;
            if (!maySend.TryGetValue(name.Key, out var state))
                return WasSentBeforeTheSweep(name.Key, document) ? planned with { Echo = true, KnownEcho = true } : planned;
            if (sentCopy is null || !state.Kept || state.Matches(stored => sentCopy(document, stored), stored => (sentWhole ?? sentCopy)(document, stored)))
                return planned with { Echo = true, KnownEcho = sentCopy is not null && state.Kept };
            if (state.SentSplit || IsSplitHalf(name))
                return planned with { Echo = true, ChangedSplitHalf = true };
            return planned with { UpstreamEdit = true, Owner = state.Owner, RecordAccepted = state.SendAccepted };
        }
    }

    /// <summary>
    /// The name a document came under for the record it names, and the id that record is known by: its legacy id, or
    /// for a record with none (<paramref name="IsOwn"/>) that name.
    /// </summary>
    private sealed record RecordName(string Name, string Key, bool IsOwn, bool IsIdentifier);

    /// <summary>An id an earlier write-back sent a record under, which a document read from Nightscout names it by.</summary>
    /// <param name="Key">The id the record is known by.</param>
    /// <param name="Name">The id the document names it by.</param>
    /// <param name="Row">The record's row.</param>
    /// <param name="Outranks">Whether another document names the record by a more current id.</param>
    protected sealed record OlderName<TDocument>(string Key, string Name, StoredAt Row, Func<TDocument, bool> Outranks);

    private static void Track(
        Dictionary<string, SentState> maySend, string key, string? owner, string? stored, bool live, StoredAt? row, bool leftOut = false)
    {
        if (!maySend.TryGetValue(key, out var state))
            maySend[key] = state = new SentState();
        state.Add(owner, stored, live, row, leftOut);
    }

    private static string? IdentifierOf(ProcessableDocumentBase document)
        => document.UpstreamIdentifier is { Length: > 0 } identifier && identifier != document.Id ? identifier : null;

    private static IEnumerable<string> NamesOf(ProcessableDocumentBase document)
    {
        if (IdentifierOf(document) is { } identifier)
            yield return identifier;
        if (document.Id is { Length: > 0 } id)
            yield return id;
    }

    /// <summary>
    /// Carries out <paramref name="plans"/>: gives the records they name by their own uuid those ids
    /// as legacy ids (<see cref="AdoptOwnIdsAsync"/>), then rewrites each document's id to the id it
    /// is stored under. A record another writer changed since the plan, such as by an edit that gave it its legacy
    /// id, may take none: what names it is planned again, once, by <paramref name="replan"/>.
    /// </summary>
    /// <returns>Where each planned document was pointed.</returns>
    protected static async Task<IReadOnlyDictionary<TDocument, PlannedIdentity>> ApplyStoredIdentitiesAsync<TDocument>(
        IReadOnlyDictionary<TDocument, PlannedIdentity> plans,
        IReadOnlyList<KeyedTable> tables,
        Func<IReadOnlyList<TDocument>, Task<Dictionary<TDocument, PlannedIdentity>>>? replan,
        CancellationToken ct)
        where TDocument : ProcessableDocumentBase
    {
        var adopted = await AdoptOwnIdsAsync(
            plans.Values.Where(p => p.Adopt).Select(p => p.Id!).ToHashSet(StringComparer.Ordinal), tables, ct);

        var pointed = new Dictionary<TDocument, PlannedIdentity>(ReferenceEqualityComparer.Instance);
        var changed = new List<TDocument>();
        foreach (var (document, planned) in plans)
        {
            var applied = planned;
            if (planned.Adopt && !adopted.Contains(planned.Id!))
            {
                applied = new PlannedIdentity(planned.DocumentId, Adopt: false, planned.Echo);
                changed.Add(document);
            }

            document.Id = applied.Id;
            pointed[document] = applied;
        }

        if (changed.Count > 0 && replan is not null)
        {
            foreach (var (document, applied) in await ApplyStoredIdentitiesAsync(await replan(changed), tables, replan: null, ct))
            {
                // What the document was sent as does not change with an edit of its record.
                pointed[document] = plans[document].Echo && applied.UpstreamEdit
                    ? applied with { Echo = true, UpstreamEdit = false }
                    : applied;
            }
        }

        return pointed;
    }

    /// <summary>
    /// Lets the stored record each of <paramref name="ids"/> names by its own uuid
    /// (<see cref="ILegacyKeyedRepository{TRecord}.AdoptOwnIdsAsync"/>) take that id as its legacy
    /// id, in whichever table holds it, then gives the same id to the records sharing its
    /// correlation id in every table: the group the legacy record decomposed into, which the
    /// legacy-id upserts that follow must all match.
    /// </summary>
    /// <returns>The ids a stored record took.</returns>
    private static async Task<IReadOnlySet<string>> AdoptOwnIdsAsync(
        IReadOnlyCollection<string> ids, IReadOnlyList<KeyedTable> tables, CancellationToken ct)
    {
        var adopted = new HashSet<string>(StringComparer.Ordinal);
        if (ids.Count == 0)
            return adopted;

        var legacyIdByCorrelation = new Dictionary<Guid, string>();
        foreach (var table in tables)
        {
            foreach (var (legacyId, correlation) in await table.AdoptOwnIds(ids, ct))
            {
                adopted.Add(legacyId);
                if (correlation is { } correlationId && correlationId != Guid.Empty)
                    legacyIdByCorrelation.TryAdd(correlationId, legacyId);
            }
        }

        if (legacyIdByCorrelation.Count > 0)
        {
            foreach (var table in tables)
                await table.AdoptByCorrelation(legacyIdByCorrelation, ct);
        }

        return adopted;
    }

    /// <summary>
    /// System-attributes the writes made inside the scope, keeping the mutation audit log a human
    /// mutation trail.
    /// </summary>
    /// <remarks>
    /// The audit interceptor drops system-attributed saves, so a decomposer applies this only to writes
    /// whose audit rows would not be a person's trail. Entries and device statuses arrive from uploaders
    /// at CGM sample rate and keep their provenance on each row's <see cref="IV4Record.DataSource"/>, so
    /// they are system-attributed, except a user's edit of one entry
    /// (<see cref="Entries.IEntryDecomposer.EditAsync"/>). A legacy treatment or profile persists only as its decomposed
    /// rows, so their audit rows are the whole trail of a careportal entry or an edit: a live treatment
    /// keeps the caller's attribution and only a backfill is system-attributed. The deletes and writes
    /// the system decides on rather than the caller, such as a reclassified treatment's rows
    /// (<see cref="TreatmentDecomposer.DropAbsentAsync"/>), a profile's dropped stores or a document
    /// sent with <c>isValid: false</c> (<see cref="InvalidUploads{TUpload}"/>), are system-attributed
    /// whatever the origin. Connector syncs are system-attributed by the sync scope's own audit context.
    /// </remarks>
    protected static IDisposable SystemAttributedBatchWrites(IAuditContext auditContext)
        => SystemAuditScope.Push(auditContext, keepWriter: true);

    protected static bool TryGetString(Dictionary<string, object> props, string key, out string value)
    {
        value = default!;
        if (!props.TryGetValue(key, out var obj))
            return false;

        if (obj is string s) { value = s; return true; }
        if (obj is System.Text.Json.JsonElement el && el.ValueKind == System.Text.Json.JsonValueKind.String)
        { value = el.GetString()!; return true; }

        return false;
    }

    /// <summary>
    /// Create-or-update by legacy id: a record whose legacy id is stored updates that row and lands in
    /// <see cref="DecompositionResult.UpdatedRecords"/>, or, when the row already held it, in
    /// <see cref="DecompositionResult.UnchangedRecords"/>. The rows of <paramref name="replaced"/> go in the
    /// same transaction (<see cref="IBulkUpsertRepository{TRecord}.BulkUpsertReplacingAsync"/>).
    /// </summary>
    protected static async Task<BulkWrite<TRecord>> BulkUpsertAsync<TRecord>(
        IBulkUpsertRepository<TRecord> repository,
        List<TRecord> records,
        DecompositionResult result,
        WriteOrigin origin,
        CancellationToken ct,
        IReadOnlyList<ReplacedRecords>? replaced = null)
        where TRecord : class
    {
        if (records.Count == 0)
            return [];

        BulkWrite<TRecord> written;
        try
        {
            written = replaced is { Count: > 0 }
                ? await repository.BulkUpsertReplacingAsync(records, replaced, origin, ct)
                : await repository.BulkUpsertAsync(records, origin, ct);
        }
        catch (Exception ex) when (CommittedWrite.TryGet<BulkWrite<TRecord>>(ex, out var committed))
        {
            Fold(committed, result);
            throw;
        }

        Fold(written, result);
        return written;
    }

    /// <summary><see cref="IMovableRecordRepository{T}.MoveHereAsync"/>, folded into <paramref name="result"/> as a bulk upsert is.</summary>
    protected static async Task MoveHereAsync<TRecord>(
        IMovableRecordRepository<TRecord> repository,
        TRecord record,
        IReadOnlyList<IRecordRetirement> from,
        DecompositionResult result,
        WriteOrigin origin,
        CancellationToken ct)
        where TRecord : class, IV4Record
    {
        BulkWrite<TRecord> written;
        try
        {
            written = await repository.MoveHereAsync(record, from, origin, ct);
        }
        catch (Exception ex) when (CommittedWrite.TryGet<BulkWrite<TRecord>>(ex, out var committed))
        {
            Fold(committed, result);
            throw;
        }

        Fold(written, result);
    }

    protected static async Task BulkCreateAsync<TRecord>(
        IBulkCreateRepository<TRecord> repository,
        List<TRecord> records,
        DecompositionResult result,
        WriteOrigin origin,
        CancellationToken ct)
        where TRecord : class
    {
        if (records.Count == 0)
            return;

        BulkWrite<TRecord> written;
        try
        {
            written = await repository.BulkCreateAsync(records, origin, ct);
        }
        catch (Exception ex) when (CommittedWrite.TryGet<BulkWrite<TRecord>>(ex, out var committed))
        {
            Fold(committed, result);
            throw;
        }

        Fold(written, result);
    }

    protected static void Fold<TRecord>(BulkWrite<TRecord> written, DecompositionResult result)
        where TRecord : class
    {
        result.CreatedRecords.AddRange(written.Created);
        result.UpdatedRecords.AddRange(written.Updated);
        result.UnchangedRecords.AddRange(written.Unchanged);
        result.SkippedDeleted += written.SkippedDeleted;
        result.HeldByAnother.AddRange(written.HeldByAnother);
    }
}
