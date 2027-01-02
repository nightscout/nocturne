using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Nocturne.API.Services.AidConfigurations;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Logging;
using Nocturne.Infrastructure.Data.Repositories.V4;

using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Decomposes legacy <see cref="DeviceStatus"/> records into typed v4 snapshot tables.
/// Extracts APS (<see cref="V4Models.ApsSnapshot"/> for OpenAPS/AAPS/Trio and Loop), pump
/// (<see cref="V4Models.PumpSnapshot"/>), and uploader (<see cref="V4Models.UploaderSnapshot"/>)
/// snapshots, and persists them with idempotent create-or-update via <c>LegacyId</c> matching. The
/// sections no snapshot holds go to <see cref="V4Models.DeviceStatusExtras"/>, and what the status
/// reports of its CGM sensor (<see cref="ReportedSensorStates"/>) to a <see cref="V4Models.SensorStateReport"/>
/// written with them.
/// Device override state is folded into one <see cref="StateSpanCategory.Override"/> span per
/// override period.
/// </summary>
/// <seealso cref="IDeviceStatusDecomposer"/>
internal class DeviceStatusDecomposer : DecomposerBase, IDeviceStatusDecomposer, IStatusOverrideKeeper
{
    private readonly IApsSnapshotRepository _apsRepo;
    private readonly IPumpSnapshotRepository _pumpRepo;
    private readonly IUploaderSnapshotRepository _uploaderRepo;
    private readonly IDeviceStatusExtrasRepository _extrasRepo;
    private readonly ISensorStateReportRepository _sensorStateRepo;
    private readonly IStateSpanService _stateSpanService;
    private readonly IDeviceService _deviceService;
    private readonly IAuditContext _auditContext;
    private readonly ILoopClosedLoopStamper _closedLoop;
    private readonly AidConfigurationRecorder _configurations;
    private readonly PumpModeFolder _pumpModes;
    private readonly ITreatmentService _treatments;
    private readonly TimeProvider _time;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public DeviceStatusDecomposer(
        IApsSnapshotRepository apsRepo,
        IPumpSnapshotRepository pumpRepo,
        IUploaderSnapshotRepository uploaderRepo,
        IDeviceStatusExtrasRepository extrasRepo,
        ISensorStateReportRepository sensorStateRepo,
        IStateSpanService stateSpanService,
        IDeviceService deviceService,
        IAuditContext auditContext,
        ILoopClosedLoopStamper closedLoop,
        AidConfigurationRecorder configurations,
        PumpModeFolder pumpModes,
        ITreatmentService treatments,
        TimeProvider timeProvider,
        ILogger<DeviceStatusDecomposer> logger)
        : base(logger)
    {
        _apsRepo = apsRepo;
        _pumpRepo = pumpRepo;
        _uploaderRepo = uploaderRepo;
        _extrasRepo = extrasRepo;
        _sensorStateRepo = sensorStateRepo;
        _stateSpanService = stateSpanService;
        _deviceService = deviceService;
        _auditContext = auditContext;
        _closedLoop = closedLoop;
        _configurations = configurations;
        _pumpModes = pumpModes;
        _treatments = treatments;
        _time = timeProvider;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The group is found by its stored id and rewritten row by row, so a status stored without a
    /// legacy id (connector statuses keyed on their sync key, V4-native snapshots) is updated in place
    /// instead of being inserted a second time. Such a group takes the ObjectId its anchor already has
    /// on the wire as its legacy id, which keeps the status's identifier stable even when the update
    /// adds or drops the anchoring snapshot. The removals are system-attributed so they do not hold
    /// the legacy id against a later update that brings the section back.
    /// <para>
    /// This is the last moment the override the earlier version sent is stored, so a span withdrawn here that still
    /// holds it is erased here: a permanent delete could no longer tell it from one a person edited. It goes once
    /// the new version is written, so a replacement that fails leaves it deleted. The database failing the erase
    /// leaves it deleted too, and the new version, already stored, is still announced.
    /// </para>
    /// </remarks>
    public async Task<DeviceStatusDecomposition?> ReplaceAsync(
        string storedId, DeviceStatus ds, WriteOrigin origin, CancellationToken ct = default, Guid? anchorId = null)
    {
        if (await LoadStoredGroupAsync(storedId, anchorId, ct) is not { } group)
            return null;

        NormalizeMills(ds);
        // A status with no snapshot is stored under a short form of its id, and its override under the id as sent. One read
        // back to be edited names its row instead.
        var overrideKey = StaysAlone(group, ds) && MongoObjectId.Coerce(ds.Id) == group.LegacyId
            && !(Guid.TryParse(ds.Id, out var row) && row == group.Alone!.Id)
                ? ds.Id : group.LegacyId;
        ds.Id = group.LegacyId;
        group = group with { OverrideRebuilt = await IsRebuiltOverrideAsync(group, ds.Override, ct) };

        IReadOnlyList<StateSpan> withdrawn;
        using (SystemAttributedBatchWrites(_auditContext))
        {
            if (group.Aps is { } aps && ds.OpenAps == null && ds.Loop == null)
                await _apsRepo.DeleteAsync(aps.Id, origin, ct);
            if (group.Pump is { } pump && ds.Pump == null)
                await DeletePumpsAsync([pump], () => _pumpRepo.DeleteAsync(pump.Id, origin, ct), origin);
            if (group.Uploader is { } uploader && !HasUploader(ds))
                await _uploaderRepo.DeleteAsync(uploader.Id, origin, ct);
            if (!StaysAlone(group, ds))
                await _extrasRepo.DeleteByCorrelationIdAsync(group.CorrelationId, ct);
            await _sensorStateRepo.DeleteByCorrelationIdAsync(group.CorrelationId, origin, ct);
            withdrawn = await RetractOverrideAsync(group, origin, ct);
        }

        var replaced = withdrawn
            .FirstOrDefault(s => IsSameKey(s.OriginalId, group.LegacyId) && IsAsSent(s, group.Aps?.OverrideJson));

        // A section the edit adds has no fingerprint, which beside its siblings' would read as a change of the source.
        using var restated = OpenRestatedScope([group.LegacyId]);
        BatchStatus status = new(ds, group.LegacyId, group.CorrelationId, ResolveTimestamp(ds)) { OverrideKey = overrideKey };
        var result = new DeviceStatusDecomposition { CorrelationId = status.CorrelationId };
        result.Begin([status.CorrelationId]);
        // An edit by id never claims, so it names no source.
        await DecomposeAsync([status], source: null, group, origin, result, ct);
        if (replaced?.RecordId is { } recordId)
            await EraseReplacedAsync(recordId, ct);
        return result;
    }

    /// <summary>
    /// Whether the replacement <paramref name="ds"/> writes onto the extras row <paramref name="group"/> is: a status
    /// that gains a snapshot has that hold its id.
    /// </summary>
    private bool StaysAlone(StoredGroup group, DeviceStatus ds) => group.Alone is not null && !HasLegacyKeyedSnapshot(ds);

    private async Task EraseReplacedAsync(Guid spanId, CancellationToken ct)
    {
        try
        {
            await _stateSpanService.EraseWithdrawnAsync(spanId, ct);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            Logger.LogWarning(ex, "Could not erase the replaced override span {SpanId}; it stays deleted", spanId);
        }
    }

    /// <inheritdoc />
    /// <remarks>Mirrors the pump, <see cref="MapToApsSnapshot"/> and uploader conditions in
    /// <see cref="BuildModels"/>.</remarks>
    public bool HasLegacyKeyedSnapshot(DeviceStatus ds)
        => ds.Pump != null || ds.OpenAps != null || ds.Loop != null
            || HasUploader(ds);

    private static bool HasUploader(DeviceStatus ds) => ds.Uploader is not null || ds.UploaderBattery is not null;

    /// <summary>
    /// AAPS sends <c>date</c> instead of <c>mills</c>. A status without <c>created_at</c> is dated
    /// by its receipt; see <see cref="ResolveTimestamp"/>.
    /// </summary>
    private void NormalizeMills(DeviceStatus ds)
    {
        if (ds.Mills == 0 && ds.Date is > 0)
            ds.Mills = ds.Date.Value;

        ds.CreatedAt ??= IsoTimestamp.Format(_time.GetUtcNow());
    }

    private Task StampLoopAsync(V4Models.DecompositionResult result, CancellationToken ct) =>
        _closedLoop.AfterSnapshotsWrittenAsync(
            result.StoredRecords.OfType<V4Models.ApsSnapshot>(), ct);

    /// <summary>
    /// The pump-device identity key. Only the CareLink connector supplies a real pump serial today;
    /// preferring serial for other sources would re-key existing devices that newly start reporting
    /// <c>pump.serial</c>, orphaning their history. So the serial preference is gated to CareLink
    /// (identified by its device-name prefix); every other source keeps the model-as-key behavior.
    /// </summary>
    private static string? PumpDeviceKey(DeviceStatus ds) =>
        V4Models.CareLinkLevels.IsFrom(ds.Device)
            ? ds.Pump?.Serial ?? ds.Pump?.Model
            : ds.Pump?.Model;

    #region Override Spans

    private const int OverrideQueryLimit = 10;

    /// <summary>
    /// The end the observation declares, or <see langword="null"/> for one with no duration or one whose
    /// end is not after the status time. The span starts at the status time, so an end already past it
    /// cannot be stored as-is.
    /// </summary>
    private static DateTime? DeclaredOverrideEnd(OverrideStatus reported, DateTime timestamp)
    {
        DateTime? end = reported.Duration is > 0
            ? RecordTime.AtMillisecond((RecordTime.ParseUploaded(reported.Timestamp) ?? timestamp)
                .AddSeconds(reported.Duration.Value))
            : null;
        return end > timestamp ? end : null;
    }

    private static StateSpan BuildOverrideSpan(
        OverrideStatus reported, string? device, DateTime timestamp, string? legacyId)
    {
        return new StateSpan
        {
            Category = StateSpanCategory.Override,
            State = OverrideState.Custom.ToString(),
            StartTimestamp = timestamp,
            EndTimestamp = DeclaredOverrideEnd(reported, timestamp),
            Source = device,
            OriginalId = legacyId,
            Metadata = BuildOverrideMetadata(reported),
        };
    }

    private Task<V4Models.ApsSnapshotMark?> FirstApsBetweenAsync(
        string? spanSource, DateTime after, DateTime? before, LeavingStatuses leaving, CancellationToken ct) =>
        _apsRepo.GetNextMarkAsync(spanSource, after, before, leaving.Selector, leaving.Ids, ct);

    /// <summary>The stored statuses that are about to go, or gone, and so carry no span.</summary>
    /// <param name="AtStart">Whether a snapshot at the start of the span is one of them.</param>
    /// <param name="Selector">Those of a purge, or null.</param>
    /// <param name="Ids">The row ids of APS snapshots that no <paramref name="Selector"/> names.</param>
    private sealed record LeavingStatuses(
        Func<V4Models.IV4Record, bool> AtStart, RecordSelector? Selector, IReadOnlyCollection<Guid> Ids)
    {
        public static readonly LeavingStatuses None = new(_ => false, null, []);
    }

    /// <summary>
    /// Whether the span is the uploader's own devicestatus span rather than a treatment override
    /// whose source happens to equal the device.
    /// </summary>
    private static bool IsUploaderSpan(StateSpan span, string? device) =>
        span.Source == StateSpan.StoredSource(device) && !span.Metadata.IsFromTreatment();

    private static bool NamesOverride(Dictionary<string, object>? metadata, Dictionary<string, object> observed) =>
        metadata is not null
        && metadata.TryReadString("name") == observed.TryReadString("name")
        && metadata.OverrideScaleFactor() == observed.OverrideScaleFactor();

    /// <summary>
    /// Moves a span's start to a status and keys the span to that status. Upserts match on
    /// OriginalId, so a span keyed to a status inside it would be overwritten when that status's
    /// replacement opens a span of its own.
    /// </summary>
    private static void StartAt(StateSpan span, DateTime start, string? key)
    {
        span.StartTimestamp = start;
        span.OriginalId = key ?? span.OriginalId;
    }

    #endregion

    #region Extras Decomposition

    /// <summary>
    /// The sub-objects and unknown top-level keys with no typed snapshot of their own, or
    /// <see langword="null"/> when the device status carries none.
    /// </summary>
    private V4Models.DeviceStatusExtras? BuildExtras(DeviceStatus ds, Guid correlationId, string? source)
    {
        var extras = new Dictionary<string, object?>();

        if (ds.XDripJs != null)
            extras["xdripjs"] = ds.XDripJs;
        if (ds.RadioAdapter != null)
            extras["radioAdapter"] = ds.RadioAdapter;
        if (ds.Connect != null)
            extras["connect"] = ds.Connect;
        if (ds.Cgm != null)
            extras["cgm"] = ds.Cgm;
        if (ds.Meter != null)
            extras["meter"] = ds.Meter;
        if (ds.InsulinPen != null)
            extras["insulinPen"] = ds.InsulinPen;
        if (ds.MmTune != null)
            extras["mmtune"] = ds.MmTune;
        // Beside an uploader the snapshot holds it; one made for this value alone would read as an uploader.
        if (ds.IsCharging is { } charging && !HasUploader(ds))
            extras["isCharging"] = charging;
        // RileyLinks live on the Loop object, which is already fully serialized into
        // ApsSnapshot.LoopJson when ds.Loop is present — no need to duplicate here.

        // Capture unknown top-level keys from JSON deserialization
        if (ds.ExtensionData != null)
        {
            foreach (var kvp in ds.ExtensionData)
                extras[kvp.Key] = kvp.Value;
        }

        if (extras.Count == 0)
            return null;

        return new V4Models.DeviceStatusExtras
        {
            // With no snapshot to hold it, the status keeps its id in that of this row.
            Id = ds.Id is { Length: > 0 } id && !HasLegacyKeyedSnapshot(ds) ? MongoObjectId.NewRowId(id) : Guid.Empty,
            CorrelationId = correlationId,
            Timestamp = ResolveTimestamp(ds),
            Device = ds.Device ?? "",
            DataSource = source,
            UtcOffset = ds.UtcOffset,
            Extras = extras,
        };
    }

    #endregion

    #region Replacement

    /// <summary>
    /// The live snapshots of one stored device status, and the legacy id and correlation id a
    /// replacement writes them under. A replacement writes each snapshot onto its stored row, which keeps its
    /// sync identity (<c>StoredDataSourceExtensions</c>), so a connector's later re-sync still matches the row
    /// rather than inserting beside it.
    /// </summary>
    private sealed record StoredGroup(
        string LegacyId,
        Guid CorrelationId,
        DateTime Timestamp,
        V4Models.ApsSnapshot? Aps,
        V4Models.PumpSnapshot? Pump,
        V4Models.UploaderSnapshot? Uploader,
        bool OverrideRebuilt = false)
    {
        /// <summary>The extras of a status that has no snapshot, whose row id is the only id it is addressed by.</summary>
        public V4Models.DeviceStatusExtras? Alone { get; init; }
    }

    /// <summary>
    /// Resolves <paramref name="storedId"/>, the id a projected status carries (its legacy id, else its
    /// anchor's uuid), to the snapshots stored for it. A sibling is found under the anchor's legacy id
    /// first, so a group whose correlation ids have forked still converges on one row per table.
    /// </summary>
    /// <remarks>
    /// One status's legacy id can be the uuid of another's row, so a status that was read is resolved by
    /// <paramref name="anchorId"/>, the row it was read from (<see cref="DeviceStatus.AnchorId"/>), alone.
    /// </remarks>
    private async Task<StoredGroup?> LoadStoredGroupAsync(string storedId, Guid? anchorId, CancellationToken ct)
    {
        V4Models.IV4Record? anchor = anchorId is not null
            ? null
            : await _apsRepo.GetByLegacyIdAsync(storedId, ct)
                ?? (V4Models.IV4Record?)await _pumpRepo.GetByLegacyIdAsync(storedId, ct)
                ?? await _uploaderRepo.GetByLegacyIdAsync(storedId, ct);
        var rowId = anchorId ?? (Guid.TryParse(storedId, out var uuid) ? uuid : null);
        if (anchor is null && rowId is { } row)
        {
            anchor = await _apsRepo.GetByIdAsync(row, ct)
                ?? (V4Models.IV4Record?)await _pumpRepo.GetByIdAsync(row, ct)
                ?? await _uploaderRepo.GetByIdAsync(row, ct);
        }

        if (anchor is null)
        {
            var alone = rowId is { } extrasId ? await _extrasRepo.GetByIdAsync(extrasId, ct) : null;
            if (alone is null && anchorId is null && MongoObjectId.TryGetUploadedIdRange(storedId, out var low, out var high))
                alone = await _extrasRepo.GetByGuidRangeAsync(low, high, ct);
            return alone is { } extras
                ? new StoredGroup(
                    MongoObjectId.FromGuid(extras.Id), extras.CorrelationId, extras.Timestamp, Aps: null, Pump: null, Uploader: null)
                {
                    Alone = extras,
                }
                : null;
        }

        var correlationId = anchor.CorrelationId is { } stored && stored != Guid.Empty
            ? stored
            : Guid.CreateVersion7();

        return new StoredGroup(
            StoredKey(anchor),
            correlationId,
            anchor.Timestamp,
            anchor as V4Models.ApsSnapshot
                ?? await FindSiblingAsync(_apsRepo, _apsRepo.GetByCorrelationIdsAsync, anchor, ct),
            anchor as V4Models.PumpSnapshot
                ?? await FindSiblingAsync(_pumpRepo, _pumpRepo.GetByCorrelationIdsAsync, anchor, ct),
            anchor as V4Models.UploaderSnapshot
                ?? await FindSiblingAsync(_uploaderRepo, _uploaderRepo.GetByCorrelationIdsAsync, anchor, ct));
    }

    private static async Task<TRecord?> FindSiblingAsync<TRecord>(
        ILegacyKeyedRepository<TRecord> repository,
        Func<IEnumerable<Guid>, CancellationToken, Task<IEnumerable<TRecord>>> byCorrelationIds,
        V4Models.IV4Record anchor,
        CancellationToken ct)
        where TRecord : class, V4Models.IV4Record
    {
        if (anchor.LegacyId is { } legacyId && await repository.GetByLegacyIdAsync(legacyId, ct) is { } byLegacyId)
            return byLegacyId;

        return anchor.CorrelationId is { } correlationId && correlationId != Guid.Empty
            ? (await byCorrelationIds([correlationId], ct)).FirstOrDefault()
            : null;
    }

    /// <summary>
    /// The id a stored status is addressed by: its anchoring snapshot's legacy id, else the ObjectId
    /// that snapshot's uuid gives on the wire. The anchor is the one the projection picks.
    /// </summary>
    private static string StoredKey(V4Models.IV4Record anchor) => anchor.LegacyId ?? MongoObjectId.FromGuid(anchor.Id);

    private static string StoredKey(V4Models.ApsSnapshotMark mark) => mark.LegacyId ?? MongoObjectId.FromGuid(mark.Id);

    /// <summary>
    /// The <see cref="StoredKey(V4Models.IV4Record)"/> of the status whose snapshots were just written, so an override
    /// uploaded with a status that has no id is still stored under the key a replace or delete finds.
    /// <see langword="null"/> when no snapshot was written.
    /// </summary>
    private static string? GroupKey(IEnumerable<V4Models.IV4Record> written)
    {
        var records = written.ToList();
        var anchor = records.OfType<V4Models.ApsSnapshot>().FirstOrDefault()
            ?? (V4Models.IV4Record?)records.OfType<V4Models.PumpSnapshot>().FirstOrDefault()
            ?? records.OfType<V4Models.UploaderSnapshot>().FirstOrDefault();
        return anchor is null ? null : StoredKey(anchor);
    }

    /// <summary>
    /// Whether <paramref name="submitted"/> is the override the read rebuilds from the span of a status stored
    /// without an override object. A client that edits such a status sends that rebuild back, and it must not be
    /// stored as if Loop had uploaded it.
    /// </summary>
    private async Task<bool> IsRebuiltOverrideAsync(StoredGroup group, OverrideStatus? submitted, CancellationToken ct)
    {
        if (submitted is null || group.Aps is not { OverrideJson: null })
            return false;

        var span = (await _stateSpanService.GetStateSpansAsync(
                category: StateSpanCategory.Override,
                from: group.Timestamp,
                to: group.Timestamp,
                count: int.MaxValue,
                cancellationToken: ct))
            .FirstOrDefault(s => IsUploaderSpan(s, group.Aps.Device)
                && s.StartTimestamp <= group.Timestamp
                && (!s.EndTimestamp.HasValue || s.EndTimestamp.Value > group.Timestamp));
        if (span is null)
            return false;

        var rebuilt = new DeviceStatus();
        DeviceStatusProjectionService.ProjectOverrideData(rebuilt, span);
        return JsonSerializer.Serialize(rebuilt.Override, JsonOptions) == JsonSerializer.Serialize(submitted, JsonOptions);
    }

    /// <summary>
    /// Withdraws the group's override observation. A span the status opened stays under another status of the
    /// same time that still reports the override (<see cref="HolderAtAsync"/>), with what that status sent
    /// (<see cref="TakeHeldAsync"/>), else starts at its device's next status instead (<see cref="NextCarrierAsync"/>),
    /// or is withdrawn when there is none. A span whose end the fold set stays ended; one the store ended at the opened span follows its
    /// start (<see cref="IStateSpanService.UpdateStateSpanAsync(string, StateSpan, WriteOrigin, CancellationToken)"/>).
    /// </summary>
    /// <remarks>
    /// The spans are read with the copies reads hide, since the status's own span can be a copy of another
    /// source's. Such a copy is not moved to the next status: started later than the span shown, it would end
    /// that one. Two spans can start together. An open one is asked before a closed one, whose move would end it, and
    /// then the status's own first, since only one can take a key.
    /// </remarks>
    /// <returns>The spans withdrawn, without the copies that went with them.</returns>
    private async Task<IReadOnlyList<StateSpan>> RetractOverrideAsync(StoredGroup group, WriteOrigin origin, CancellationToken ct)
    {
        // One stored before its device was kept names none, so a span that names none would pass for its own
        if (group.Alone is not null)
            return [];

        var device = group.Aps?.Device ?? group.Pump?.Device ?? group.Uploader?.Device;
        var opened = (await _stateSpanService.GetAllCopiesAsync(
                StateSpanCategory.Override, group.Timestamp, group.Timestamp, ct))
            .Where(s => IsUploaderSpan(s, device) && s.StartTimestamp == group.Timestamp && s.Id is not null)
            .OrderBy(s => s.EndTimestamp is not null)
            .ThenByDescending(s => s.OriginalId == group.LegacyId)
            .ToList();
        if (opened.Count == 0)
            return [];

        var shown = (await _stateSpanService.GetStateSpansAsync(
                category: StateSpanCategory.Override,
                from: group.Timestamp,
                to: opened.Any(s => s.EndTimestamp is null) ? null : opened.Max(s => s.EndTimestamp),
                count: int.MaxValue,
                cancellationToken: ct))
            .Where(s => s.Id is not null)
            .Select(s => new LiveOverride(s.Id!, s.StartTimestamp, s.EndTimestamp, Group: null, IsDuplicate: false, Leaves: false))
            .ToList();
        var shownIds = shown.Select(s => s.Id).ToHashSet();
        var sent = ReportedOverride(group.Aps?.OverrideJson);
        var leaving = new LeavingStatuses(r => IsOf(group, r), Selector: null, group.Aps is { } aps ? [aps.Id] : []);
        var timeline = new OverrideTimeline(shown, opened.Select(s => s.Id!));

        List<StateSpan> withdrawn = [];
        foreach (var span in opened)
        {
            if (await KeepAsync(span, sent, hidden: !shownIds.Contains(span.Id!), leaving, timeline, origin, ct))
                continue;

            timeline.Remove(span.Id!);
            if ((await _stateSpanService.WithdrawStateSpanAsync(span.Id!, StateSpanCategory.Override, origin, ct)).Count > 0)
                withdrawn.Add(span);
        }

        return withdrawn;
    }

    /// <summary>
    /// The live override spans that stay beside the ones a delete or purge decides on, as its moves so far leave
    /// them. A dry run stores no move, so it and the purge read them here alike.
    /// </summary>
    /// <param name="live">The live override spans.</param>
    /// <param name="deciding">The ids of those the delete or purge decides on.</param>
    private sealed class OverrideTimeline(IEnumerable<LiveOverride> live, IEnumerable<string> deciding)
    {
        private readonly Dictionary<string, LiveOverride> _spans = live.Where(s => !s.Leaves).ToDictionary(s => s.Id);
        private readonly HashSet<string> _undecided = [.. deciding];
        private readonly HashSet<string> _givenKeys = new(StringComparer.Ordinal);

        /// <summary>The keys given to spans so far, as <see cref="LegacyIdCase.Stored"/> forms them.</summary>
        public IReadOnlySet<string> GivenKeys => _givenKeys;

        public void Keep(StateSpan span, string key)
        {
            _givenKeys.Add(LegacyIdCase.Stored(key)!);
            _undecided.Remove(span.Id!);
            if (_spans.TryGetValue(span.Id!, out var stored))
                _spans[span.Id!] = stored with { Start = span.StartTimestamp, End = span.EndTimestamp };
        }

        public void Remove(string id)
        {
            _undecided.Remove(id);
            _spans.Remove(id);
        }

        /// <summary>
        /// Whether a copy of the same group that stays is shown in place of <paramref name="id"/>. A copy that is
        /// not decided on yet does not count, so of copies that only leaving spans hide, the first with a carrier is
        /// kept.
        /// </summary>
        public bool IsHidden(string id) =>
            _spans.TryGetValue(id, out var span) && span is { IsDuplicate: true, Group: { } group }
            && _spans.Values.Any(s => s.Group == group && s.Id != id && !_undecided.Contains(s.Id));

        /// <summary>
        /// The span of another override that covers <paramref name="at"/> in place of <paramref name="span"/>, the
        /// last to end when several do: one that started after it, or an open one that started with it. Moved to
        /// that time, <paramref name="span"/> would end an open one. A hidden copy covers unless the one shown in its
        /// place stays.
        /// </summary>
        public LiveOverride? CoverAt(StateSpan span, DateTime at)
        {
            var group = _spans.GetValueOrDefault(span.Id!)?.Group;
            return _spans.Values
                .Where(s => s.Id != span.Id && (group is null || s.Group != group)
                    && s.Start <= at && (s.End is null || s.End > at)
                    && (s.Start > span.StartTimestamp
                        || (s.Start == span.StartTimestamp && s.End is null && !_undecided.Contains(s.Id)))
                    && !(s is { IsDuplicate: true, Group: { } copies }
                        && _spans.Values.Any(o => o.Group == copies && !o.IsDuplicate)))
                .MaxBy(s => s.End ?? DateTime.MaxValue);
        }
    }

    /// <summary>
    /// Moves <paramref name="span"/> to what carries it on once the statuses <paramref name="leaving"/> names are
    /// gone: the status that holds it at its start, else its device's next status within it. A
    /// <paramref name="hidden"/> copy has no next one. <paramref name="origin"/> is how the move is written, or null to
    /// decide only.
    /// </summary>
    /// <returns>Whether the span has a carrier. One without is left as it was.</returns>
    private async Task<bool> KeepAsync(
        StateSpan span, OverrideStatus? sent, bool hidden, LeavingStatuses leaving,
        OverrideTimeline timeline, WriteOrigin? origin, CancellationToken ct)
    {
        bool changed;
        string key;
        if (await HolderAtAsync(span, sent, leaving, timeline.GivenKeys, ct) is { } holder)
        {
            key = holder.Key;
            changed = await TakeHeldAsync(span, holder, sent, hidden, leaving, ct);
        }
        else if (!hidden && await NextCarrierAsync(span, leaving, timeline, ct) is { } next)
        {
            key = StoredKey(next);
            changed = true;
            StartAt(span, next.Timestamp, key);
        }
        else
        {
            return false;
        }

        timeline.Keep(span, key);
        if (changed && origin is { } write)
            await _stateSpanService.UpdateStateSpanAsync(span.Id!, span, write, ct);
        return true;
    }

    /// <summary>
    /// The first status within <paramref name="span"/>, of those that stay, whose time no other override covers
    /// (<see cref="OverrideTimeline.CoverAt"/>) and whose key no live span has, or <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// A person can extend a span over a later override. That one covers its own time, so the search goes on from its
    /// end: the statuses after it opened nothing while the extended span covered them. Each step passes one stored
    /// span.
    /// </remarks>
    private async Task<V4Models.ApsSnapshotMark?> NextCarrierAsync(
        StateSpan span, LeavingStatuses leaving, OverrideTimeline timeline, CancellationToken ct)
    {
        var after = span.StartTimestamp;
        while (await FirstApsBetweenAsync(span.Source, after, span.EndTimestamp, leaving, ct) is { } next)
        {
            if (timeline.CoverAt(span, next.Timestamp) is { } cover)
            {
                if (cover.End is not { } end)
                    return null;

                // A status at the very end of that span is not covered by it, and the search is strict.
                after = end.AddMicroseconds(-1);
                continue;
            }

            var key = StoredKey(next);
            if (IsSameKey(span.OriginalId, key)
                || (!timeline.GivenKeys.Contains(LegacyIdCase.Stored(key)!)
                    && !IsSameKey((await _stateSpanService.GetStateSpanByIdAsync(key, ct))?.OriginalId, key)))
                return next;

            after = next.Timestamp;
        }

        return null;
    }

    private static bool IsSameKey(string? one, string? other) => LegacyIdCase.Stored(one) == LegacyIdCase.Stored(other);

    /// <inheritdoc />
    /// <remarks>
    /// The writes are <see cref="WriteOrigin.Backfill"/>: a purge announces the types it wrote, not each record.
    /// </remarks>
    public Task<IReadOnlyList<Guid>> KeepHeldAsync(
        OpenedStatusOverrides opened, RecordSelector leaving, CancellationToken ct = default) =>
        UnheldAsync(opened, leaving, WriteOrigin.Backfill, ct);

    /// <inheritdoc />
    public async Task<int> CountUnheldAsync(
        OpenedStatusOverrides opened, RecordSelector leaving, CancellationToken ct = default) =>
        (await UnheldAsync(opened, leaving, origin: null, ct)).Count;

    /// <summary>
    /// The row ids of the spans of <paramref name="opened"/> that no status <paramref name="leaving"/> leaves
    /// carries, after the others are moved to theirs, or with no <paramref name="origin"/> without moving them.
    /// </summary>
    /// <remarks>
    /// The spans shown are decided on before the hidden ones, so that a hidden copy reads whether the one shown in its
    /// place stays. Of spans that start together, an open one is decided on before a closed one, whose move would end
    /// it.
    /// </remarks>
    private async Task<IReadOnlyList<Guid>> UnheldAsync(
        OpenedStatusOverrides opened, RecordSelector leaving, WriteOrigin? origin, CancellationToken ct)
    {
        var unheld = opened.Spans.Where(o => !o.Contested).Select(o => o.Id).ToList();
        var duplicates = opened.Live.Where(s => s.IsDuplicate).Select(s => s.Id).ToHashSet();
        var contested = opened.Spans.Where(o => o.Contested)
            .OrderBy(o => duplicates.Contains(o.Span.Id!)).ThenBy(o => o.Span.StartTimestamp)
            .ThenBy(o => o.Span.EndTimestamp is not null).ThenBy(o => o.Id)
            .ToList();

        var timeline = new OverrideTimeline(opened.Live, contested.Select(o => o.Span.Id!));
        foreach (var candidate in contested)
        {
            var id = candidate.Span.Id!;
            var start = candidate.Span.StartTimestamp;
            var span = candidate.Span;
            if (origin is not null)
            {
                // The move of an earlier span can have changed the end of this one.
                span = (await _stateSpanService.GetAllCopiesAsync(StateSpanCategory.Override, start, start, ct))
                    .FirstOrDefault(s => s.Id == id && s.StartTimestamp == start);
                if (span is null)
                {
                    timeline.Remove(id);
                    continue;
                }
            }

            var statuses = new LeavingStatuses(r => candidate.LeavingSnapshots.Contains(r.Id), leaving, []);
            if (await KeepAsync(
                    span, ReportedOverride(candidate.SentOverrideJson), timeline.IsHidden(id), statuses, timeline, origin, ct))
                continue;

            unheld.Add(candidate.Id);
            timeline.Remove(id);
        }

        return unheld;
    }

    /// <summary>
    /// Keys <paramref name="span"/> to the status that now holds it and gives it what the remaining statuses of
    /// its time sent, as <see cref="BuildOverrideSpan"/> reads them, in place of what the retracted one
    /// <paramref name="sent"/>.
    /// </summary>
    /// <remarks>
    /// A person's edit leaves no mark on the row, so it is told by what no status accounts for. A metadata value
    /// other than the one the retracted status sent is kept. So is an end that the retracted status did not
    /// declare, no status stands at and no later span gave. Any other end becomes
    /// <see cref="OverrideHolder.DeclaredEnd"/> when that is earlier; a later one would have extended the span
    /// when the status that declares it was stored. While a later status lies in
    /// the span, that status carries the end, as when the span moves to it. The end of a
    /// <paramref name="hidden"/> open copy is left, since ending it would end the span shown with it.
    /// </remarks>
    /// <returns>Whether the span changed.</returns>
    private async Task<bool> TakeHeldAsync(
        StateSpan span, OverrideHolder holder, OverrideStatus? sent, bool hidden, LeavingStatuses leaving,
        CancellationToken ct)
    {
        var changed = span.OriginalId != holder.Key;
        StartAt(span, span.StartTimestamp, holder.Key);
        if (holder.Reported is not { } reported)
            return changed;

        if (sent is not null && span.Metadata is { } stored)
        {
            var replaced = BuildOverrideMetadata(sent);
            var given = BuildOverrideMetadata(reported);
            foreach (var key in replaced.Keys.Union(given.Keys).ToList())
            {
                if (!IsSameValue(stored, replaced, key) || IsSameValue(stored, given, key))
                    continue;
                if (given.TryGetValue(key, out var value))
                    stored[key] = value;
                else
                    stored.Remove(key);
                changed = true;
            }
        }

        if (hidden && span.EndTimestamp is null)
            return changed;

        var end = TimeBounds.Earlier(holder.DeclaredEnd, span.EndTimestamp);
        if (end == span.EndTimestamp
            || await FirstApsBetweenAsync(span.Source, span.StartTimestamp, span.EndTimestamp, leaving, ct) is not null
            || !await IsReplaceableEndAsync())
            return changed;

        span.EndTimestamp = end;
        return true;

        async Task<bool> IsReplaceableEndAsync() =>
            span.SupersededById is not null
            || (sent is not null && DeclaredOverrideEnd(sent, span.StartTimestamp) == span.EndTimestamp)
            || (span.EndTimestamp is { } at && (await StatusesAtAsync(_apsRepo, span.Source, at, ct)).Count > 0);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A copy from another source that the delete took with the span is not among them, since the status did not send it.
    /// </remarks>
    public async Task<IReadOnlyList<StoredTombstone>> GetErasableOverridesAsync(
        IReadOnlyCollection<StoredTombstone> snapshots, CancellationToken ct = default)
    {
        var erasable = new List<StoredTombstone>();
        foreach (var candidate in await _stateSpanService.GetDeletedStatusOverridesAsync(snapshots, ct))
        {
            if (IsAsSent(candidate.Span, candidate.SentOverrideJson)
                && await HolderAtAsync(candidate.Span, ReportedOverride(candidate.SentOverrideJson), LeavingStatuses.None, new HashSet<string>(), ct) is null)
                erasable.Add(candidate.Tombstone);
        }

        return erasable;
    }

    /// <summary>
    /// Whether the span is known to still hold the override the status sent. A person's edit leaves no mark on the
    /// row, so one of the name, scale factor, target range or state is read from the difference. Any other edit is
    /// not seen: a changed end reads as an end a later status gave. With no readable override there is nothing to
    /// compare, and an erasure cannot be undone, so the answer is no.
    /// </summary>
    private bool IsAsSent(StateSpan span, string? sentOverrideJson)
    {
        if (span.State != nameof(OverrideState.Custom)
            || DeviceStatusProjectionService.DeserializeOrNull<OverrideStatus>(sentOverrideJson, Logger) is not { } sent)
            return false;

        var observed = BuildOverrideMetadata(sent);
        return span.Metadata is { } stored
            && IsSameSentOverride(stored, observed)
            && IsSameNumber(stored, observed, "currentCorrectionRange.minValue")
            && IsSameNumber(stored, observed, "currentCorrectionRange.maxValue");
    }

    /// <summary>A computed number has more digits as stored JSON than <c>TryReadDecimal</c> keeps of a double.</summary>
    private static decimal? Rounded(decimal? value) => ((double?)value)?.ToDecimal();

    private static bool IsSameNumber(Dictionary<string, object> held, Dictionary<string, object> observed, string key)
    {
        try
        {
            return !HoldsUnreadable(held, key) && !HoldsUnreadable(observed, key)
                && Rounded(held.TryReadDecimal(key)) == Rounded(observed.TryReadDecimal(key));
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    /// <summary>Whether a number is held that no decimal holds, which <c>TryReadDecimal</c> reads as missing.</summary>
    private static bool HoldsUnreadable(Dictionary<string, object> metadata, string key) =>
        metadata.TryReadDouble(key) is not null && metadata.TryReadDecimal(key) is null;

    private static bool HoldsUnreadableScale(Dictionary<string, object> metadata) =>
        HoldsUnreadable(metadata, "multiplier") || HoldsUnreadable(metadata, "insulinNeedsScaleFactor");

    private static bool IsSameValue(Dictionary<string, object> held, Dictionary<string, object> observed, string key) =>
        held.TryReadString(key) == observed.TryReadString(key) && IsSameNumber(held, observed, key);

    /// <summary>
    /// <see cref="NamesOverride"/> for an override read back from its stored JSON, whose numbers are compared
    /// <see cref="Rounded"/>. A number that no decimal holds is equal to none.
    /// </summary>
    private static bool IsSameSentOverride(Dictionary<string, object>? held, Dictionary<string, object> observed)
    {
        try
        {
            return held is not null
                && held.TryReadString("name") == observed.TryReadString("name")
                && !HoldsUnreadableScale(held) && !HoldsUnreadableScale(observed)
                && Rounded(held.OverrideScaleFactor()) == Rounded(observed.OverrideScaleFactor());
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    /// <summary>A stored status that holds a span at the time it starts.</summary>
    /// <param name="Key">The status's <see cref="StoredKey(V4Models.IV4Record)"/>.</param>
    /// <param name="Reported">The active override it sent, or null when it stored none that can be read.</param>
    /// <param name="DeclaredEnd">
    /// The latest end declared by the statuses of that time, but the retracted one, that report
    /// <paramref name="Reported"/>, or null when one of them declares none.
    /// </param>
    private sealed record OverrideHolder(string Key, OverrideStatus? Reported, DateTime? DeclaredEnd);

    /// <summary>
    /// The stored status, other than those <paramref name="leaving"/> names, that holds <paramref name="span"/> at
    /// the time it starts, or <see langword="null"/>: the status the span is keyed to, else the first stored one of its
    /// device that reports the override. A status that stored no readable override, an inactive one or another one
    /// does not report it, and one whose key is taken (<see cref="IStateSpanService.GetTakenKeysAsync"/>) has a
    /// span of its own, or had one a person deleted. An override is the span's own or the one the retracted status
    /// <paramref name="sent"/>, which differ once a person has edited the span.
    /// </summary>
    private async Task<OverrideHolder?> HolderAtAsync(
        StateSpan span, OverrideStatus? sent, LeavingStatuses leaving, IReadOnlySet<string> givenKeys, CancellationToken ct)
    {
        var aps = (await OthersAsync(_apsRepo))
            .OrderBy(a => a.Id)
            .Select(a => (Key: StoredKey(a), Reported: ReportedOverride(a.OverrideJson)))
            .ToList();
        if (span.OriginalId is { } opener
            && (aps.Any(a => a.Key == opener)
                || (await OthersAsync(_pumpRepo)).Any(p => StoredKey(p) == opener)
                || (await OthersAsync(_uploaderRepo)).Any(u => StoredKey(u) == opener)))
            return Holder(opener, aps.FirstOrDefault(a => a.Key == opener).Reported);

        var sentMetadata = sent is null ? null : BuildOverrideMetadata(sent);
        var reporting = aps.Where(a => a.Reported is { } reported && Reports(BuildOverrideMetadata(reported))).ToList();
        if (reporting.Count == 0)
            return null;

        var taken = await _stateSpanService.GetTakenKeysAsync([.. reporting.Select(a => a.Key)], ct);
        return reporting
            .Where(a => !taken.Contains(a.Key) && !givenKeys.Contains(LegacyIdCase.Stored(a.Key)!))
            .Select(a => Holder(a.Key, a.Reported))
            .FirstOrDefault();

        OverrideHolder Holder(string key, OverrideStatus? held)
        {
            if (held is null)
                return new OverrideHolder(key, null, null);

            var metadata = BuildOverrideMetadata(held);
            var ends = aps.Select(a => a.Reported).OfType<OverrideStatus>()
                .Where(o => ReferenceEquals(o, held) || IsSameSentOverride(metadata, BuildOverrideMetadata(o)))
                .Select(o => DeclaredOverrideEnd(o, span.StartTimestamp))
                .ToList();
            return new OverrideHolder(key, held, ends.Contains(null) ? null : ends.Max());
        }

        bool Reports(Dictionary<string, object> reported) =>
            IsSameSentOverride(span.Metadata, reported) || IsSameSentOverride(sentMetadata, reported);

        async Task<IEnumerable<TRecord>> OthersAsync<TRecord>(IV4Repository<TRecord> repository)
            where TRecord : class, V4Models.IV4Record =>
            (await StatusesAtAsync(repository, span.Source, span.StartTimestamp, ct))
            .Where(r => !leaving.AtStart(r));
    }

    /// <summary>
    /// Whether <paramref name="record"/> is a snapshot of <paramref name="group"/>: by its key, or by its row,
    /// since the snapshots of one status can be stored under different keys.
    /// </summary>
    private static bool IsOf(StoredGroup group, V4Models.IV4Record record) =>
        StoredKey(record) == group.LegacyId
        || record.Id == group.Aps?.Id || record.Id == group.Pump?.Id || record.Id == group.Uploader?.Id;

    /// <summary>The stored statuses at <paramref name="at"/> whose device is a span's <paramref name="source"/>.</summary>
    private static async Task<List<TRecord>> StatusesAtAsync<TRecord>(
        IV4Repository<TRecord> repository, string? source, DateTime at, CancellationToken ct)
        where TRecord : class, V4Models.IV4Record =>
        (await repository.GetAsync(
            at, at, device: null, source: null, limit: int.MaxValue, offset: 0, descending: false, ct))
        .Where(r => StateSpan.StoredSource(r.Device) == source && r.Timestamp == at)
        .ToList();

    private OverrideStatus? ReportedOverride(string? overrideJson) =>
        DeviceStatusProjectionService.DeserializeOrNull<OverrideStatus>(overrideJson, Logger) is { Active: true } reported
            ? reported
            : null;

    #endregion

    #region Batch Decomposition

    /// <inheritdoc />
    /// <remarks>
    /// Four phases, each a fixed number of queries whatever the batch's size: the preload, the models
    /// built in memory, one bulk upsert per table, and the override and pump-mode folds over the
    /// spans the preload read, written back in one update and one upsert. A stored sensor state report whose status
    /// its source changed adds one write. Written with no connector publish
    /// under way, the snapshots' upstream fingerprints are cleared (<see cref="DecomposerBase.OpenRestatedScope"/>).
    /// </remarks>
    public async Task<DeviceStatusDecomposition> DecomposeBatchAsync(
        IReadOnlyList<DeviceStatus> statuses, string? source, WriteOrigin origin, CancellationToken ct = default,
        DeviceStatusDecomposition? into = null)
    {
        if (statuses.Count == 0)
            return into ?? new DeviceStatusDecomposition();

        foreach (var ds in statuses)
            NormalizeMills(ds);

        var echoes = await PointAtStoredStatusesAsync(statuses, ct);
        if (echoes.Count > 0)
            statuses = [.. statuses.Where(s => !echoes.Contains(s))];
        if (statuses.Count == 0)
            return into ?? new DeviceStatusDecomposition();

        List<UploadedStatusExtras> alone =
            [.. await _extrasRepo.FindUploadedAsync([.. statuses.SelectMany(s => new[] { s.Id, CopyOf(s) }).OfType<string>()], ct)];
        var storedAlone = alone.Select(a => a.UploadedId).ToHashSet(StringComparer.Ordinal);
        var copies = statuses.Where(s => CopyOf(s) is { } original && storedAlone.Contains(original)).ToHashSet<DeviceStatus>(ReferenceEqualityComparer.Instance);
        if (copies.Count > 0)
        {
            foreach (var copy in copies)
                copy.Id = CopyOf(copy);
            // Nightscout holds an original beside its copy when write-back could not remove it. The copy is the newer version.
            var copied = copies.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            statuses = [.. statuses.Where(s => copies.Contains(s) || !copied.Contains(MongoObjectId.Coerce(s.Id)))];
        }

        // What write-back sent of such a status comes back as its echo, as that of a snapshot does.
        var sent = ReadFromNightscout ? alone.Where(a => a.SentUpstream).Select(a => a.UploadedId).ToHashSet(StringComparer.Ordinal) : [];
        if (sent.Count > 0)
            statuses = [.. statuses.Where(s => s.Id is not { } id || HasLegacyKeyedSnapshot(s) || !sent.Contains(id))];
        if (statuses.Count == 0)
            return into ?? new DeviceStatusDecomposition();

        var correlationIds = await GetStoredCorrelationIdsAsync(statuses.Select(s => s.Id), SnapshotTables, ct);
        var deletedAlone = alone.Where(a => !a.Live).Select(a => a.UploadedId)
            .Concat(await PersonDeletedWithSnapshotAsync([.. statuses.Where(s => !HasLegacyKeyedSnapshot(s)).Select(s => s.Id).OfType<string>()], ct))
            .Except(correlationIds.Keys).ToHashSet(StringComparer.Ordinal);
        foreach (var held in alone.Where(a => a.Live))
            correlationIds.TryAdd(held.UploadedId, held.CorrelationId);
        var stored = statuses
            .Where(s => s.Id is { } id && correlationIds.ContainsKey(id))
            .ToHashSet<DeviceStatus>(ReferenceEqualityComparer.Instance);
        var batch = statuses
            .Select(ds => new BatchStatus(ds, ds.Id, CorrelationIdFor(ds.Id, correlationIds, GroupIdOf), ResolveTimestamp(ds)))
            .ToList();
        var result = into ?? new DeviceStatusDecomposition();
        result.CorrelationId = batch[0].CorrelationId;
        result.Stored = stored;
        result.Begin([.. batch.Select(s => s.CorrelationId)]);

        using var restated = OpenRestatedScope(batch.Select(s => s.LegacyId));
        var writing = await SettleInvalidAsync(
            batch, [.. alone.Where(a => a.Live).Select(a => a.UploadedId)], source, origin, result, ct);
        if (deletedAlone.Count > 0)
        {
            var kept = writing.Where(s => s.LegacyId is not { } id || !deletedAlone.Contains(id)).ToList();
            result.SkippedDeleted += writing.Count - kept.Count;
            writing = kept;
        }

        return writing.Count == 0 ? result : await DecomposeAsync(writing, source, group: null, origin, result, ct);
    }

    /// <summary>
    /// Those of <paramref name="ids"/> under which a person deleted a snapshot. A status sent without one writes to no
    /// snapshot table, whose upsert would withhold it.
    /// </summary>
    private async Task<IEnumerable<string>> PersonDeletedWithSnapshotAsync(HashSet<string> ids, CancellationToken ct) =>
        ids.Count == 0
            ? []
            :
            [
                .. (await _apsRepo.GetHeldLegacyIdsAsync(ids, ct)).DeletedByUser,
                .. (await _pumpRepo.GetHeldLegacyIdsAsync(ids, ct)).DeletedByUser,
                .. (await _uploaderRepo.GetHeldLegacyIdsAsync(ids, ct)).DeletedByUser,
            ];

    /// <summary>
    /// The id of the status that <paramref name="ds"/>, read from Nightscout under another <c>_id</c>, is the copy of when
    /// write-back made it, or <see langword="null"/>. An edit is sent as a new document whose <c>identifier</c> is the id
    /// the status has here; <see cref="PointAtStoredStatusesAsync"/> resolves that of a status with a snapshot.
    /// </summary>
    private static string? CopyOf(DeviceStatus ds) =>
        ReadFromNightscout && MongoObjectId.Coerce(ds.UpstreamIdentifier) is { Length: > 0 } original && original != MongoObjectId.Coerce(ds.Id)
            ? original
            : null;

    /// <inheritdoc />
    public async Task<IReadOnlyList<(DateTime At, Guid Id)>> ImportSeededAsync(
        IReadOnlyList<DeviceStatus> statuses, string? source, CancellationToken ct = default)
    {
        if (statuses.Count == 0)
            return [];

        if (statuses.Any(s => s.Override is { Active: not null } || s.IsValid == false))
            throw new ArgumentException(
                "A status with an override, or sent invalid, settles against stored rows.", nameof(statuses));

        foreach (var ds in statuses)
            NormalizeMills(ds);
        var batch = statuses
            .Select(ds => new BatchStatus(ds, ds.Id, Guid.CreateVersion7(), ResolveTimestamp(ds)))
            .ToList();
        var devices = await ResolveDevicesAsync(batch, ct);
        var links = await _deviceService.GetPatientDeviceLinksAsync(devices.Select(d => d.Pump), ct);

        List<V4Models.ApsSnapshot> apsModels = [];
        List<V4Models.PumpSnapshot> pumpModels = [];
        List<V4Models.UploaderSnapshot> uploaderModels = [];
        List<V4Models.DeviceStatusExtras> extrasModels = [];
        List<V4Models.SensorStateReport> sensorStateModels = [];
        foreach (var (status, i) in batch.Select((status, i) => (status, i)))
        {
            var models = BuildModels(status, source, devices[i].Pump, devices[i].Uploader, links, group: null);
            if (models.Aps is { } aps) apsModels.Add(aps);
            if (models.Pump is { } pump) pumpModels.Add(pump);
            if (models.Uploader is { } uploader) uploaderModels.Add(uploader);
            if (models.Extras is { } extras) extrasModels.Add(extras);
            if (models.SensorState is { } sensorState) sensorStateModels.Add(sensorState);
        }

        var insertedAps = (await _apsRepo.BulkCreateAsync(apsModels, WriteOrigin.Backfill, ct)).ToList();
        var insertedPumps = (await _pumpRepo.BulkCreateAsync(pumpModels, WriteOrigin.Backfill, ct)).ToList();
        var insertedUploaders = (await _uploaderRepo.BulkCreateAsync(uploaderModels, WriteOrigin.Backfill, ct)).ToList();
        await _closedLoop.AfterSnapshotsWrittenAsync(insertedAps, ct);

        var groups = insertedAps.Select(a => a.CorrelationId)
            .Concat(insertedPumps.Select(p => p.CorrelationId))
            .Concat(insertedUploaders.Select(u => u.CorrelationId))
            .OfType<Guid>()
            .ToHashSet();
        await _extrasRepo.BulkCreateAsync(
            [.. extrasModels.Where(e => groups.Contains(e.CorrelationId))], WriteOrigin.Backfill, ct);
        await _sensorStateRepo.BulkCreateAsync(
            [.. sensorStateModels.Where(s => s.CorrelationId is { } id && groups.Contains(id))], WriteOrigin.Backfill, ct);

        return [.. insertedPumps.Select(p => (p.Timestamp, p.Id))];
    }

    /// <summary>
    /// Settles the statuses of <paramref name="batch"/> sent with <c>isValid: false</c> by
    /// <see cref="InvalidUploads{TUpload}"/>: a status whose id holds a live group deletes it, and one
    /// whose id holds none is stored as rows already deleted. A status is named only by its id. A write
    /// that <see cref="DecomposerBase.RemovesNothing"/> leaves the live group as it is.
    /// </summary>
    /// <remarks>
    /// A status stored deleted with a snapshot keeps its snapshots alone: its extras and sensor state are read
    /// only with a live one. Resolving its devices would mark them in use.
    /// </remarks>
    /// <returns>The statuses that write as usual.</returns>
    private async Task<IReadOnlyList<BatchStatus>> SettleInvalidAsync(
        IReadOnlyList<BatchStatus> batch, IReadOnlyList<string> liveAlone, string? source, WriteOrigin origin,
        DeviceStatusDecomposition result, CancellationToken ct)
    {
        var ids = batch.Where(s => s.Status.IsValid == false).Select(s => s.LegacyId).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToList();
        if (!batch.Any(s => s.Status.IsValid == false))
            return batch;

        var live = (await _apsRepo.GetByLegacyIdsAsync(ids, ct)).Select(r => r.LegacyId)
            .Concat((await _pumpRepo.GetByLegacyIdsAsync(ids, ct)).Select(r => r.LegacyId))
            .Concat((await _uploaderRepo.GetByLegacyIdsAsync(ids, ct)).Select(r => r.LegacyId))
            .OfType<string>()
            .Concat(liveAlone)
            .ToHashSet(StringComparer.Ordinal);

        var indexed = batch.Select((status, index) => (Status: status, Index: index)).ToList();
        var sorted = await InvalidUploads<(BatchStatus Status, int Index)>.SortAsync(indexed, indexed, new(
            s => s.Status.LegacyId,
            s => s.Index,
            s => s.Status.Status.IsValid,
            (s, valid) => s.Status.Status.IsValid = valid,
            s => live.Contains(s.Status.LegacyId!),
            _ => true,
            async (unstored, token) =>
            {
                var deleted = new HashSet<string>(await _apsRepo.GetDeletedLegacyIdsAsync(unstored, token), StringComparer.Ordinal);
                deleted.UnionWith(await _pumpRepo.GetDeletedLegacyIdsAsync(unstored, token));
                deleted.UnionWith(await _uploaderRepo.GetDeletedLegacyIdsAsync(unstored, token));
                deleted.UnionWith(await _extrasRepo.GetDeletedUploadedIdsAsync(unstored, token));
                return deleted;
            }), ct);

        using (SystemAttributedBatchWrites(_auditContext))
        {
            List<(BatchStatus Status, int Index)> invalidating = RemovesNothing ? [] : sorted.Invalidating;
            foreach (var (status, _) in invalidating.DistinctBy(s => s.Status.LegacyId, StringComparer.Ordinal))
            {
                if (await DeleteStoredAsync(status.LegacyId!, origin, ct) > 0)
                    result.AddInvalidated(status.Status);
            }

            var models = sorted.StoredDeleted
                .Select(s => BuildModels(s.Status, source, pumpDeviceId: null, uploaderDeviceId: null, NoLinks.Instance, group: null))
                .ToList();
            if (models.Select(m => m.Aps).OfType<V4Models.ApsSnapshot>().ToList() is { Count: > 0 } aps)
                await _apsRepo.StoreDeletedAsync(aps, ct);
            if (models.Select(m => m.Pump).OfType<V4Models.PumpSnapshot>().ToList() is { Count: > 0 } pumps)
                await _pumpRepo.StoreDeletedAsync(pumps, ct);
            if (models.Select(m => m.Uploader).OfType<V4Models.UploaderSnapshot>().ToList() is { Count: > 0 } uploaders)
                await _uploaderRepo.StoreDeletedAsync(uploaders, ct);
            if (models.Where(m => m is { Aps: null, Pump: null, Uploader: null }).Select(m => m.Extras)
                    .OfType<V4Models.DeviceStatusExtras>().ToList() is { Count: > 0 } alone)
                await _extrasRepo.StoreDeletedAsync(alone, ct);
        }

        return [.. sorted.Writing.Select(s => s.Status)];
    }

    /// <summary>The links of a status that resolved no device.</summary>
    private sealed class NoLinks : IPatientDeviceLinks
    {
        public static readonly NoLinks Instance = new();

        public Guid? Resolve(Guid? deviceId, long mills) => null;
    }

    /// <summary>
    /// <see cref="DecomposerBase.PointAtStoredRecordsAsync"/> across the snapshot tables. A status
    /// with no legacy id is named by its anchor snapshot's id, as <see cref="StoredKey(V4Models.IV4Record)"/> puts it on
    /// the wire, and the anchor's siblings follow it through their shared correlation id.
    /// </summary>
    /// <remarks>
    /// An override uploaded with such a status is stored under that same <see cref="StoredKey(V4Models.IV4Record)"/>, so
    /// the adopted legacy id is the override's key too, and its upsert updates the span in place.
    /// </remarks>
    /// <returns>The write-back echoes, which store nothing.</returns>
    private Task<IReadOnlySet<DeviceStatus>> PointAtStoredStatusesAsync(
        IEnumerable<DeviceStatus> statuses, CancellationToken ct)
        => PointAtStoredRecordsAsync(
            statuses,
            [
                Table(_apsRepo, WireForms.UuidPrefix),
                Table(_pumpRepo, WireForms.UuidPrefix),
                Table(_uploaderRepo, WireForms.UuidPrefix),
            ],
            ct);

    /// <inheritdoc />
    public async Task SettleServedIdsAsync(IReadOnlyList<DeviceStatus> statuses, CancellationToken ct = default)
    {
        foreach (var ds in statuses.Where(s => MongoObjectId.IsObjectId(s.Id)))
            NormalizeMills(ds);

        await SettleServedIdsAsync(
            statuses, ResolveTimestamp,
            [_apsRepo.ResolveHashedLegacyIdsAsync, _pumpRepo.ResolveHashedLegacyIdsAsync, _uploaderRepo.ResolveHashedLegacyIdsAsync],
            ct);
    }

    /// <summary>
    /// The snapshot tables a status's stored correlation id is read from, in the APS, pump, uploader
    /// order <see cref="DeleteStoredAsync"/> prefers. The group's extras row carries no legacy id
    /// of its own and is found through that id, so a re-send that moved the snapshots onto a new one
    /// would orphan it beyond <see cref="DeleteStoredAsync"/>'s reach.
    /// </summary>
    private StoredCorrelationLookup[] SnapshotTables =>
    [
        _apsRepo.GetCorrelationIdsByLegacyIdAsync,
        _pumpRepo.GetCorrelationIdsByLegacyIdAsync,
        _uploaderRepo.GetCorrelationIdsByLegacyIdAsync,
    ];

    /// <summary>A status of a batch, with the legacy id and correlation id its group is written under.</summary>
    private sealed record BatchStatus(DeviceStatus Status, string? LegacyId, Guid CorrelationId, DateTime Timestamp)
    {
        public long Mills => Timestamp.ToMills();

        /// <summary>The id its override is stored under.</summary>
        public string? OverrideKey { get; init; } = LegacyId;
    }

    /// <summary>The models one status builds, before any is written.</summary>
    private sealed record BatchModels(
        Guid CorrelationId,
        V4Models.ApsSnapshot? Aps,
        V4Models.PumpSnapshot? Pump,
        V4Models.UploaderSnapshot? Uploader,
        V4Models.DeviceStatusExtras? Extras,
        V4Models.SensorStateReport? SensorState);

    /// <remarks>
    /// <paramref name="group"/> is the stored group a replacement rewrites row by row, or
    /// <see langword="null"/> for a batch, whose rows are matched by legacy id.
    /// </remarks>
    private async Task<DeviceStatusDecomposition> DecomposeAsync(
        IReadOnlyList<BatchStatus> batch, string? source, StoredGroup? group, WriteOrigin origin,
        DeviceStatusDecomposition result, CancellationToken ct)
    {
        var devices = await ResolveDevicesAsync(batch, ct);
        var links = await _deviceService.GetPatientDeviceLinksAsync(devices.Select(d => d.Pump), ct);

        var models = batch
            .Select((status, i) => BuildModels(status, source, devices[i].Pump, devices[i].Uploader, links, group))
            .ToList();
        if (group is null)
            (batch, models) = await WithoutRefusedMovesAsync(batch, models, source, result, ct);
        if (batch.Count == 0)
            return result;

        var earlier = await EarlierPumpsAsync(batch, group, result, ct);
        // Settled before the fold, which reads what the earlier version did to the suspensions as this one's.
        await SettlingPumpsAsync(
            earlier, (was, now) => now is not null && SaysSuspended(now) != SaysSuspended(was),
            () => WriteSnapshotsAsync(models, group, source, result, origin, ct), origin);
        await StampLoopAsync(result, ct);
        var spans = await PreloadSpansAsync(batch, result, ct);

        await FoldOverridesAsync(batch, spans, result, result.SpanOwners, ct);
        await _pumpModes.FoldAsync(result.StoredRecords.OfType<V4Models.PumpSnapshot>(), spans, result.SpanOwners, ct);
        await spans.WriteAsync(_stateSpanService, result, result.SpanOwners, origin, ct, kept: (span, category) =>
        {
            if (result.SpanOwners.TryGetValue(span, out var owner) && batch.FirstOrDefault(s => s.CorrelationId == owner) is { } status)
                result.KeepSpan(status.Status, category);
        });
        await RecordConfigurationsAsync();
        return result;

        // Of the extras stored, as those of a status deleted here before are withheld. The result can hold earlier batches.
        Task RecordConfigurationsAsync()
        {
            var groups = models.Select(m => m.Extras?.CorrelationId).OfType<Guid>().ToHashSet();
            return _configurations.RecordAsync(
                result.StoredRecords.OfType<V4Models.DeviceStatusExtras>().Where(e => groups.Contains(e.CorrelationId)), ct);
        }
    }

    private static bool? SaysSuspended(V4Models.PumpSnapshot pump) => V4Models.PumpSnapshotSuspension.SaysSuspended(pump);

    /// <summary>The stored pump snapshots that the write of <paramref name="batch"/> writes onto, as they are before it.</summary>
    private async Task<IReadOnlyList<V4Models.PumpSnapshot>> EarlierPumpsAsync(
        IReadOnlyList<BatchStatus> batch, StoredGroup? group, DeviceStatusDecomposition result, CancellationToken ct)
    {
        if (group is not null)
            return group.Pump is { } pump ? [pump] : [];

        string[] ids = [.. batch.Where(s => s.Status.Pump is not null && result.Stored.Contains(s.Status)).Select(s => s.LegacyId).OfType<string>()];
        return ids.Length == 0 ? [] : [.. await _pumpRepo.GetByLegacyIdsAsync(ids, ct)];
    }

    /// <summary>
    /// Runs <paramref name="write"/>, which writes or deletes <paramref name="pumps"/>, and settles the pump suspensions around
    /// those that are <paramref name="gone"/> by what is stored after it. Also when it throws or is cancelled: the same write
    /// sent again finds nothing to change.
    /// </summary>
    private async Task SettlingPumpsAsync(
        IReadOnlyList<V4Models.PumpSnapshot> pumps, Func<V4Models.PumpSnapshot, V4Models.PumpSnapshot?, bool> gone,
        Func<Task> write, WriteOrigin origin)
    {
        try
        {
            await write();
        }
        finally
        {
            if (pumps.Count > 0)
            {
                var stored = (await _pumpRepo.GetByIdsAsync([.. pumps.Select(p => p.Id)], CancellationToken.None)).ToDictionary(p => p.Id);
                await _treatments.SettleGonePumpStatusesAsync([.. pumps.Where(p => gone(p, stored.GetValueOrDefault(p.Id)))], origin);
            }
        }
    }

    private Task DeletePumpsAsync(IReadOnlyList<V4Models.PumpSnapshot> pumps, Func<Task> delete, WriteOrigin origin) =>
        SettlingPumpsAsync(pumps, (_, stored) => stored is null, delete, origin);

    /// <summary>
    /// The statuses of <paramref name="batch"/> with their models, without each status whose write would move a
    /// snapshot the caller's history clamp hides into the window. Such a status is refused whole, since the rest of it
    /// would be stored under a time its hidden snapshot does not have.
    /// </summary>
    private async Task<(IReadOnlyList<BatchStatus> Batch, List<BatchModels> Models)> WithoutRefusedMovesAsync(
        IReadOnlyList<BatchStatus> batch, List<BatchModels> models, string? source, DeviceStatusDecomposition result,
        CancellationToken ct)
    {
        HashSet<object> refused = new(ReferenceEqualityComparer.Instance);
        refused.UnionWith(await _apsRepo.FindRefusedMovesAsync([.. models.Select(m => m.Aps).OfType<V4Models.ApsSnapshot>()], replaced: [], ct));
        refused.UnionWith(await _pumpRepo.FindRefusedMovesAsync([.. models.Select(m => m.Pump).OfType<V4Models.PumpSnapshot>()], replaced: [], ct));
        refused.UnionWith(await _uploaderRepo.FindRefusedMovesAsync([.. models.Select(m => m.Uploader).OfType<V4Models.UploaderSnapshot>()], replaced: [], ct));
        if (refused.Count == 0)
            return (batch, models);

        var refusal = new HistoryClampRefusalException();
        var kept = batch.Zip(models).ToList();
        foreach (var (status, _) in kept.Where(s => IsRefused(s.Second)))
        {
            Logger.LogRefused(nameof(DeviceStatus), refusal.Message, source ?? "api", refusal);
            result.Reject(status.Status, refusal.Message);
        }

        kept.RemoveAll(s => IsRefused(s.Second));
        return ([.. kept.Select(s => s.First)], [.. kept.Select(s => s.Second)]);

        bool IsRefused(BatchModels m) => new object?[] { m.Aps, m.Pump, m.Uploader }.Any(r => r is not null && refused.Contains(r));
    }

    /// <inheritdoc />
    /// <remarks>
    /// The fold reads snapshots by when their source dated them, which a source clock behind the pump dates
    /// before the pump's time for them.
    /// </remarks>
    public async Task<DateTime> PumpSuspensionWindowStartAsync(DateTime from, DateTime through, CancellationToken ct = default)
    {
        var openerIds = (await _stateSpanService.GetStateSpansAroundAsync(StateSpanCategory.PumpMode, from, through, [], 0, ct))
            .Where(s => s.StartTimestamp >= from && s.StartTimestamp <= through)
            .Select(PumpModeFolder.OpenerId)
            .OfType<Guid>()
            .Distinct()
            .ToList();
        if (openerIds.Count == 0)
            return from;

        var openers = await _pumpRepo.GetByIdsAsync(openerIds, ct);
        return openers.Select(p => p.Timestamp).Append(from).Min();
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredArrival>> GetPumpSuspensionInputsAsync(
        DateTime from, DateTime? storedAfter, int count, CancellationToken ct = default) =>
        _pumpRepo.GetArrivalsAsync(from, storedAfter, count, ct);

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> ReplayPumpModesAsync(
        IReadOnlyCollection<Guid> snapshotIds, WriteOrigin origin, bool moveEndsWithStarts = false,
        PumpFoldSpans? rebuilt = null, CancellationToken ct = default)
    {
        var pumps = await _pumpRepo.GetByIdsAsync(snapshotIds, ct);
        if (pumps.Count == 0)
            return new HashSet<string>();

        var spans = await _pumpModes.FoldAndWriteAsync(
            pumps, origin, ct, storedBy: pumps.Max(p => p.CreatedAt), moveEndsWithStarts, rebuilt);
        return spans.Opened.Select(s => s.OriginalId).OfType<string>().ToHashSet(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <see cref="PumpSuspensionFold"/> and <see cref="PumpModeFolder.FoldPumpMode"/> write nothing for a snapshot whose
    /// suspension, and whose pump mode where it has one, are its prior's. The prior
    /// <see cref="PumpModeFolder.FoldAsync"/> gives a snapshot folded again is one at the latest date before it among
    /// those stored by then, so a snapshot whose every snapshot at the latest date before it was stored no
    /// later and is in its state has a prior in its state, when the upload it is folded in holds the snapshots
    /// it held when stored. For the suspension, the prior is the latest snapshot that says whether the pump is
    /// suspended, and a snapshot that does not contradict it is left to the folds when it can expire a suspension
    /// (<see cref="ReportedSuspensions"/>). The rest are left to the folds
    /// (<see cref="IPumpSnapshotRepository.GetStateChangesAsync"/>).
    /// The exception is a delivering snapshot while a snapshot's suspension is open, which can end it
    /// (<see cref="PumpSuspensionFold.EndContradictedAsync"/>) and is not among these.
    /// </remarks>
    public Task<IReadOnlySet<Guid>> GetPumpModeTransitionsAsync(
        DateTime from, DateTime? storedAfter, DateTime storedThrough, CancellationToken ct = default) =>
        _pumpRepo.GetStateChangesAsync(from, storedAfter, storedThrough, PumpSuspensionFold.Expiry, ct);

    /// <inheritdoc />
    public async Task<(DateTime At, TimeSpan Offset)?> FindFirstMisdatedCareLinkClockAsync(CancellationToken ct = default)
    {
        TimeSpan? offset = null;
        var first = await _pumpRepo.FindFirstByClockAsync(DataSources.CareLinkConnector, Misdated, ct);
        return first is { } at && offset is { } by ? (at, by) : null;

        bool Misdated(DateTime at, string clock)
        {
            offset = CareLinkPumpClocks.MisdatedBy(at, clock);
            return offset is not null;
        }
    }

    /// <inheritdoc />
    public Task<((DateTime At, Guid Id)? Last, int Written)> CorrectCareLinkClocksAsync(
        (DateTime At, Guid Id)? after, int count, CancellationToken ct = default) =>
        _pumpRepo.CorrectClocksAsync(DataSources.CareLinkConnector, after, count, CareLinkPumpClocks.Corrected, ct);

    /// <summary>
    /// The pump and uploader device of each status, resolved with its CGM in one call, so each device's
    /// seen window is written once for the batch. The CGM has no snapshot table: resolving it registers
    /// the sensor as an in-use device.
    /// </summary>
    private async Task<IReadOnlyList<(Guid? Pump, Guid? Uploader)>> ResolveDevicesAsync(
        IReadOnlyList<BatchStatus> batch, CancellationToken ct)
    {
        var sightings = new List<DeviceSighting>();
        var slots = new List<(int? Pump, int? Uploader)>(batch.Count);
        foreach (var status in batch)
        {
            var ds = status.Status;
            int? pump = null, uploader = null;
            if (ds.Pump != null)
            {
                pump = sightings.Count;
                sightings.Add(new(V4Models.DeviceCategory.InsulinPump, ds.Pump.Manufacturer, PumpDeviceKey(ds), status.Mills));
            }

            if (ds.Cgm != null)
                sightings.Add(new(V4Models.DeviceCategory.CGM, ds.Cgm.Manufacturer, ds.Cgm.Serial ?? ds.Cgm.Model, status.Mills));

            if (HasUploader(ds))
            {
                uploader = sightings.Count;
                sightings.Add(new(V4Models.DeviceCategory.Uploader, ds.Uploader?.Name, ds.Uploader?.Type ?? "unknown", status.Mills));
            }

            slots.Add((pump, uploader));
        }

        var ids = await _deviceService.ResolveManyAsync(sightings, ct);
        return [.. slots.Select(s => (s.Pump is { } p ? ids[p] : null, s.Uploader is { } u ? ids[u] : null))];
    }

    /// <summary>
    /// The correlation id of a status not stored yet, made of its id: two uploads of it that overlap find no stored group,
    /// and its extras and sensor state report are held off a second one only by the correlation id.
    /// </summary>
    private static Guid GroupIdOf(string id) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"devicestatus\n{id}")).AsSpan(0, 16));

    private BatchModels BuildModels(
        BatchStatus status, string? source, Guid? pumpDeviceId, Guid? uploaderDeviceId,
        IPatientDeviceLinks links, StoredGroup? group)
    {
        var (ds, legacyId, correlationId, _) = status;
        var statusSource = source;
        if (group is not null
            && StoredDataSourceExtensions.SyncKeyOfAddedPart(
                [(group.Pump?.DataSource, null), (group.Uploader?.DataSource, null), (group.Aps?.DataSource, null), (group.Alone?.DataSource, null)],
                source) is { } key)
        {
            statusSource = key.DataSource;
        }

        V4Models.PumpSnapshot? pump = null;
        if (ds.Pump != null)
        {
            pump = MapToPumpSnapshot(ds, legacyId, source, correlationId);
            pump.DeviceId = pumpDeviceId;
            pump.PatientDeviceId = links.Resolve(pumpDeviceId, status.Mills);
            if (group is { Pump: null })
                pump.DataSource = statusSource;
        }

        var aps = MapToApsSnapshot(ds, legacyId, source, correlationId);
        if (aps is not null)
        {
            aps.DeviceId = pumpDeviceId;
            aps.PatientDeviceId = links.Resolve(pumpDeviceId, status.Mills);
            if (group is { Aps: null })
                aps.DataSource = statusSource;
            // The edited document holds the read's span rebuild, not an override Loop sent.
            if (group is { OverrideRebuilt: true })
                aps.OverrideJson = null;
        }

        V4Models.UploaderSnapshot? uploader = null;
        if (HasUploader(ds))
        {
            uploader = MapToUploaderSnapshot(ds, legacyId, source, correlationId);
            uploader.DeviceId = uploaderDeviceId;
            if (group is { Uploader: null })
                uploader.DataSource = statusSource;
        }

        var extras = BuildExtras(ds, correlationId, statusSource);
        return new BatchModels(
            correlationId, aps, pump, uploader, extras, extras is null ? null : ReportedSensorStates.Of(ds, extras, statusSource));
    }

    /// <summary>
    /// One bulk upsert per snapshot table, then the extras of the groups still holding a snapshot, each
    /// with its sensor state report. A replacement writes its group's rows by their stored ids
    /// instead: a row may carry no legacy id, or another one, for the bulk upsert to match it by.
    /// </summary>
    /// <remarks>
    /// NIGHTSCOUT-COMPAT: a status that a client sends again keeps the extras it is stored with, since 15.0.9
    /// (<c>lib/server/devicestatus.js</c>, <c>withoutStoredIds</c>) writes no field of a second v1 post of an
    /// <c>_id</c>. One read from a <paramref name="source"/> again is what the source serves now, so its extras follow.
    /// </remarks>
    private async Task WriteSnapshotsAsync(
        IReadOnlyList<BatchModels> models, StoredGroup? group, string? source, V4Models.DecompositionResult result,
        WriteOrigin origin, CancellationToken ct)
    {
        var apsList = models.Select(m => m.Aps).OfType<V4Models.ApsSnapshot>().ToList();
        var pumpList = models.Select(m => m.Pump).OfType<V4Models.PumpSnapshot>().ToList();
        var uploaderList = models.Select(m => m.Uploader).OfType<V4Models.UploaderSnapshot>().ToList();
        var follows = group is null && source is not null;
        if (follows)
        {
            // The snapshot upserts write the last of a batch's copies of a status.
            models = [.. models.Reverse().DistinctBy(m => m.CorrelationId).Reverse()];
        }

        var extrasList = models.Select(m => m.Extras).OfType<V4Models.DeviceStatusExtras>().ToList();
        var sensorStates = models.Select(m => m.SensorState).OfType<V4Models.SensorStateReport>().ToList();
        using var kept = KeptCorrelationIds.Open();

        if (group is not null)
        {
            foreach (var pump in pumpList)
                await WriteOntoStoredAsync(_pumpRepo, group.Pump, pump, result, origin, ct);
            foreach (var aps in apsList)
                await WriteOntoStoredAsync(_apsRepo, group.Aps, aps, result, origin, ct);
            foreach (var uploader in uploaderList)
                await WriteOntoStoredAsync(_uploaderRepo, group.Uploader, uploader, result, origin, ct);
            if (group.Alone is { } alone && apsList.Count + pumpList.Count + uploaderList.Count == 0)
            {
                var replacement = extrasList.SingleOrDefault()
                    ?? new V4Models.DeviceStatusExtras
                    {
                        CorrelationId = alone.CorrelationId,
                        Timestamp = alone.Timestamp,
                        Device = alone.Device,
                        UtcOffset = alone.UtcOffset,
                    };
                replacement.Id = alone.Id;
                if (await _extrasRepo.UpdateAsync(replacement, ct) is { } updated)
                    result.UpdatedRecords.Add(updated);
                await BulkCreateAsync(_sensorStateRepo, sensorStates, result, origin, ct);
                return;
            }

            await WriteExtrasAsync(Unheld(extrasList), lone: []);
            return;
        }

        using (SystemAttributedBatchWrites(_auditContext))
        {
            await BulkUpsertAsync(_apsRepo, apsList, result, origin, ct);
            await BulkUpsertAsync(_pumpRepo, pumpList, result, origin, ct);
            await BulkUpsertAsync(_uploaderRepo, uploaderList, result, origin, ct);
            if (follows)
                await FollowSourceAsync();
            var unheld = Unheld(extrasList);
            await WriteExtrasAsync(unheld, LoneAmong(unheld));
        }

        // The stored extras and reports of the statuses their source changed, a status left with none included. The
        // extras go last, so a write that stops before them finds the status changed again.
        async Task FollowSourceAsync()
        {
            var sent = models.Select(m => m.Extras ?? NoExtrasOf(m)).OfType<V4Models.DeviceStatusExtras>().ToList();
            var changed = (await _extrasRepo.FindChangedAsync(sent, ct)).ToHashSet();
            if (changed.Count == 0)
                return;

            var reports = models.Where(m => m.SensorState is not null).ToDictionary(m => m.CorrelationId, m => m.SensorState!);
            foreach (var stored in await _sensorStateRepo.GetByCorrelationIdsAsync(changed, ct))
            {
                var id = stored.CorrelationId!.Value;
                if (reports.TryGetValue(id, out var report))
                {
                    try
                    {
                        await _sensorStateRepo.UpdateAsync(stored.Id, report, origin, ct);
                    }
                    catch (KeyNotFoundException)
                    {
                        // Deleted since it was read, and so are its extras.
                    }
                }
                else
                    await _sensorStateRepo.DeleteByCorrelationIdAsync(id, origin, ct);
            }

            result.UpdatedRecords.AddRange(
                await _extrasRepo.UpdateByCorrelationIdAsync([.. sent.Where(e => changed.Contains(e.CorrelationId))], ct));
        }

        static V4Models.DeviceStatusExtras? NoExtrasOf(BatchModels m) =>
            ((V4Models.IV4Record?)m.Aps ?? (V4Models.IV4Record?)m.Pump ?? m.Uploader) is { } snapshot
                ? new V4Models.DeviceStatusExtras
                {
                    CorrelationId = m.CorrelationId,
                    Timestamp = snapshot.Timestamp,
                    Device = snapshot.Device ?? "",
                    UtcOffset = snapshot.UtcOffset,
                }
                : null;

        // A sensor state report is a part of its status's extras: written only with them, under the
        // correlation id its repository holds a re-send off by. That is the id the group's stored
        // snapshots kept when the history clamp hides them (KeptCorrelationIds).
        async Task WriteExtrasAsync(List<V4Models.DeviceStatusExtras> extras, List<V4Models.DeviceStatusExtras> lone)
        {
            foreach (var e in extras)
                e.CorrelationId = kept.Resolve(e.CorrelationId);
            foreach (var s in sensorStates)
            {
                if (s.CorrelationId is { } id)
                    s.CorrelationId = kept.Resolve(id);
            }

            await BulkCreateAsync(_extrasRepo, [.. extras.Except(lone)], result, origin, ct);
            var held = await CreateLoneAsync(lone);
            var groups = extras.Except(held).Select(e => e.CorrelationId).ToHashSet();
            await BulkCreateAsync(
                _sensorStateRepo, [.. sensorStates.Where(s => s.CorrelationId is { } id && groups.Contains(id))], result, origin, ct);
        }

        // Those of statuses that wrote no snapshot.
        List<V4Models.DeviceStatusExtras> LoneAmong(List<V4Models.DeviceStatusExtras> extras)
        {
            var snapshotGroups = apsList.Select(a => a.CorrelationId)
                .Concat(pumpList.Select(p => p.CorrelationId))
                .Concat(uploaderList.Select(u => u.CorrelationId))
                .ToHashSet();
            return [.. extras.Where(e => !snapshotGroups.Contains(e.CorrelationId))];
        }

        // A status sent again without its id, or stored before its row kept the id, mints a fresh correlation
        // id; its extras are matched to the stored row by what they hold instead. Returns those a row held.
        async Task<List<V4Models.DeviceStatusExtras>> CreateLoneAsync(List<V4Models.DeviceStatusExtras> lone)
        {
            if (lone.Count == 0)
                return [];

            var write = await _extrasRepo.CreateUnlessHeldAsync(lone, origin, ct);
            Fold(write.Created, result);
            var matched = lone.Zip(write.Held).Where(m => m.Second is not null).ToList();
            result.UnchangedRecords.AddRange(matched.Select(m => m.Second!));
            foreach (var (sent, stored) in matched)
                (result as GroupedDecomposition)?.RecordOwners.Add(stored!, sent.CorrelationId);
            return [.. matched.Select(m => m.First)];
        }

        // Extras carry no legacy id, so nothing holds them when a group's snapshots are all withheld;
        // written anyway they would join nothing. A stored group's extras row, already live under the
        // correlation id the group keeps, holds its own re-send off in BulkCreateAsync.
        List<V4Models.DeviceStatusExtras> Unheld(List<V4Models.DeviceStatusExtras> extras)
        {
            var stored = result.StoredRecords.OfType<V4Models.IV4Record>().Select(r => r.CorrelationId).ToHashSet();
            var held = apsList.Select(a => a.CorrelationId)
                .Concat(pumpList.Select(p => p.CorrelationId))
                .Concat(uploaderList.Select(u => u.CorrelationId))
                .Where(id => !stored.Contains(id))
                .ToHashSet();
            return [.. extras.Where(e => !held.Contains(e.CorrelationId))];
        }
    }

    #endregion

    #region Span Folds

    /// <summary>
    /// The spans the folds read, one query per category the batch observes: every open span, every span
    /// overlapping the batch's observations, and the first <see cref="OverrideQueryLimit"/> override spans
    /// after them from each observing device, which is as far as the next span of an observation is read.
    /// The pump-mode observations are each stored pump snapshot's timestamp and its transition's
    /// <see cref="PumpModeSpanClock.Transition.ReadAt"/>, which needs when the snapshot was stored, so the
    /// spans are read once the snapshots are written.
    /// </summary>
    private async Task<SpanState> PreloadSpansAsync(
        IReadOnlyList<BatchStatus> batch, V4Models.DecompositionResult written, CancellationToken ct)
    {
        var observing = batch.Where(s => s.Status.Override is { Active: not null }).ToList();
        IReadOnlyList<StateSpan> overrides = observing.Count == 0
            ? []
            : await _stateSpanService.GetStateSpansAroundAsync(
                StateSpanCategory.Override,
                observing.Min(s => s.Timestamp),
                observing.Max(s => s.Timestamp),
                [.. observing.Select(s => s.Status.Device).Distinct()],
                OverrideQueryLimit,
                ct);

        return new SpanState([.. overrides, .. await _pumpModes.SpansAroundAsync([.. written.StoredRecords.OfType<V4Models.PumpSnapshot>()], ct)]);
    }

    /// <summary>
    /// Folds each status's override observation into the spans, newest first: the batch's APS rows are
    /// already stored and would contradict older observations.
    /// </summary>
    private async Task FoldOverridesAsync(
        IReadOnlyList<BatchStatus> batch, SpanState spans, V4Models.DecompositionResult result,
        Dictionary<StateSpan, Guid> owners, CancellationToken ct)
    {
        var observing = batch.Where(s => s.Status.Override is { Active: not null })
            .OrderByDescending(s => s.Timestamp)
            .ToList();
        if (observing.Count == 0)
            return;

        // An APS row the batch wrote for a status carrying no override observation says nothing about
        // the override, as that status decomposed on its own would not.
        var observingGroups = observing.Select(s => s.CorrelationId).ToHashSet();
        var silent = result.StoredRecords.OfType<V4Models.ApsSnapshot>()
            .Where(a => a.CorrelationId is not { } group || !observingGroups.Contains(group))
            .Select(a => a.Id)
            .ToHashSet();
        var marks = await _apsRepo.GetMarksAsync(
            [.. observing.Select(s => s.Status.Device).Distinct()],
            observing[^1].Timestamp, observing[0].Timestamp, OverrideQueryLimit, silent, ct);
        var stored = result.StoredRecords.OfType<V4Models.IV4Record>().ToLookup(r => r.CorrelationId);

        var deleted = await ReadDeletedOverridesAsync(observing, spans, ct);
        var keys = observing.ToDictionary(s => s, s => s.OverrideKey ?? GroupKey(stored[s.CorrelationId]));
        var moved = await ReadMovedKeysAsync([.. observing.Where(s => s.Status.Override!.Active == true).Select(s => keys[s]).OfType<string>()], spans, ct);

        foreach (var status in observing)
        {
            var key = keys[status];
            foreach (var span in FoldOverride(status, key, spans, marks, deleted, moved))
                owners[span] = status.CorrelationId;
        }
    }

    /// <summary>
    /// Those of <paramref name="keys"/> whose live span a person moved to another category. No other span can take the
    /// key, so the override of that status is left to the store, which keeps the moved span.
    /// </summary>
    private async Task<IReadOnlySet<string>> ReadMovedKeysAsync(
        IReadOnlyCollection<string> keys, SpanState spans, CancellationToken ct)
    {
        var moved = new HashSet<string>(StringComparer.Ordinal);
        if (keys.Count + spans[StateSpanCategory.Override].Count < 2 || keys.Count == 0)
            return moved;

        var held = spans[StateSpanCategory.Override].Select(s => s.OriginalId).ToHashSet(StringComparer.Ordinal);
        var taken = await _stateSpanService.GetTakenKeysAsync([.. keys.Where(key => !held.Contains(LegacyIdCase.Stored(key)))], ct);
        foreach (var key in keys.Where(key => taken.Contains(LegacyIdCase.Stored(key)!)))
        {
            if (await _stateSpanService.GetStateSpanByIdAsync(key, ct) is { Category: not StateSpanCategory.Override })
                moved.Add(key);
        }

        return moved;
    }

    private const int SentOverridePage = 500;

    /// <summary>An override a person deleted, which an observation of it opens no span for.</summary>
    /// <param name="Device">The device whose statuses reported it, or null when a treatment did.</param>
    /// <param name="Metadata">What it was sent with.</param>
    /// <param name="From">The earliest time an observation repeats it at.</param>
    /// <param name="Through">The latest such time, or null when it has no end.</param>
    /// <param name="Span">The span deleted, whose source's next override ends one a treatment left open.</param>
    private sealed record DeletedOverride(
        string? Device, Dictionary<string, object> Metadata, DateTime From, DateTime? Through, StateSpan Span)
    {
        public bool IsRepeatedBy(string? device, DateTime at, Dictionary<string, object> observed, SpanState spans)
        {
            if (at < From || at > Through)
                return false;
            if (!Span.Metadata.IsFromTreatment())
                return Device == device && IsSameSentOverride(Metadata, observed);
            return Metadata.IsSameOverrideAs(observed)
                && !spans[StateSpanCategory.Override].Any(s =>
                    s.Source == Span.Source && s.StartTimestamp > From && s.StartTimestamp <= at);
        }
    }

    /// <summary>
    /// The overrides a person deleted that <paramref name="observing"/> can repeat. A deleted span takes no more
    /// observations, so how long its override went on is read from the statuses around it: they repeat it until one
    /// reports none or another one, or comes after the end the ones before it declared. An override from a treatment
    /// states its own end, as in <see cref="FoldOverride"/>.
    /// </summary>
    /// <remarks>A span whose own status is gone is not one of them: a client that deletes a status deletes its span too.</remarks>
    private async Task<IReadOnlyList<DeletedOverride>> ReadDeletedOverridesAsync(
        IReadOnlyList<BatchStatus> observing, SpanState spans, CancellationToken ct)
    {
        var opening = observing.Where(s => s.Status.Override!.Active == true && !IsHeld(s)).ToList();
        if (opening.Count == 0)
            return [];

        var (from, through) = (opening[^1].Timestamp, opening[0].Timestamp);
        var devices = opening.Select(s => s.Status.Device).Distinct().ToList();
        var result = new List<DeletedOverride>();
        foreach (var span in await _stateSpanService.GetDeletedOverridesAsync(devices, from, through, OverrideQueryLimit, ct))
        {
            if (span.Metadata.IsFromTreatment())
            {
                result.Add(new DeletedOverride(null, span.Metadata!, span.StartTimestamp, span.EndTimestamp, span));
                continue;
            }

            foreach (var device in devices.Where(d => StateSpan.StoredSource(d) == span.Source))
            {
                if (await RunOfAsync(span, device, from, through, ct) is { } run)
                    result.Add(run);
            }
        }

        return result;

        bool IsHeld(BatchStatus status) => spans[StateSpanCategory.Override].Any(s =>
            IsUploaderSpan(s, status.Status.Device) && s.StartTimestamp <= status.Timestamp
            && !(s.EndTimestamp < status.Timestamp) && NamesOverride(s.Metadata, BuildOverrideMetadata(status.Status.Override!)));
    }

    /// <summary>
    /// The time the statuses of <paramref name="device"/> reported the override of <paramref name="deleted"/>, read no
    /// further than <paramref name="from"/> and <paramref name="through"/>; null when no status reports it where it starts.
    /// </summary>
    private async Task<DeletedOverride?> RunOfAsync(
        StateSpan deleted, string? device, DateTime from, DateTime through, CancellationToken ct)
    {
        Dictionary<string, object>? sent = null;
        DateTime? end = null;
        await foreach (var status in SentOverridesAsync(device, deleted.StartTimestamp, forward: true, ct))
        {
            var at = status.Mark.Timestamp;
            // As in the fold, an override object that does not say whether it is active says nothing.
            if (DeviceStatusProjectionService.DeserializeOrNull<OverrideStatus>(status.OverrideJson, Logger) is not { Active: { } active } said)
                continue;
            var reported = active ? said : null;
            if (sent is null)
            {
                if (at != deleted.StartTimestamp)
                    return null;
                if (reported is null)
                    continue;
                sent = BuildOverrideMetadata(reported);
                end = DeclaredOverrideEnd(reported, at);
                continue;
            }

            if (at > through || at > end)
                break;
            if (at == deleted.StartTimestamp)
                continue;
            if (reported is null || !IsSameSentOverride(sent, BuildOverrideMetadata(reported)))
            {
                end = at;
                break;
            }

            var declared = DeclaredOverrideEnd(reported, at);
            end = declared is null || declared > end ? declared : end;
        }

        if (sent is null)
            return null;

        var start = deleted.StartTimestamp;
        if (from < start)
        {
            await foreach (var status in SentOverridesAsync(device, start, forward: false, ct))
            {
                var at = status.Mark.Timestamp;
                if (at < from
                    || ReportedOverride(status.OverrideJson) is not { } reported
                    || !IsSameSentOverride(sent, BuildOverrideMetadata(reported))
                    || DeclaredOverrideEnd(reported, at) < start)
                    break;
                start = at;
            }
        }

        return new DeletedOverride(device, sent, start, end, deleted);
    }

    private async IAsyncEnumerable<V4Models.SentOverride> SentOverridesAsync(
        string? device, DateTime from, bool forward, [EnumeratorCancellation] CancellationToken ct)
    {
        for (var offset = 0; ; offset += SentOverridePage)
        {
            var page = await _apsRepo.GetSentOverridesAsync(device, from, forward, offset, SentOverridePage, ct);
            foreach (var status in page)
                yield return status;
            if (page.Count < SentOverridePage)
                yield break;
        }
    }

    /// <summary>
    /// A span stays open until a contrary observation or its declared end.
    /// </summary>
    /// <remarks>
    /// An observation never ends a span from a "Temporary Override" treatment: the treatment states its
    /// own end, and Loop uploads it again with the actual duration when the override ends early. Loop
    /// 3.15 reports <c>active: false</c> on every loop cycle while an override runs and the override
    /// only on a bolus decision (LoopKit/Loop dev <c>LoopDataManager.swift</c>, NightscoutService
    /// <c>StoredDosingDecision.swift</c> <c>overrideStatus</c>), so its statuses cannot end one.
    /// </remarks>
    /// <returns>The spans the observation opened or changed.</returns>
    private List<StateSpan> FoldOverride(
        BatchStatus status, string? key, SpanState spans, IReadOnlyList<V4Models.ApsSnapshotMark> marks,
        IReadOnlyList<DeletedOverride> deleted, IReadOnlySet<string> moved)
    {
        var (ds, _, _, at) = status;
        var device = ds.Device;
        var observed = ds.Override!.Active == true ? BuildOverrideMetadata(ds.Override) : null;
        var touched = new List<StateSpan>();

        bool Unchanged(StateSpan span) =>
            observed is not null
            && (!IsUploaderSpan(span, device)
                ? span.Metadata.IsSameOverrideAs(observed)
                : NamesOverride(span.Metadata, observed));

        var covered = false;
        var conflicted = false;
        var restated = new List<StateSpan>();
        // A span that ended at this instant is still met: the loop below restates or leaves it as it ended.
        var containing = spans[StateSpanCategory.Override].AsQueryable()
            .ActiveAt(s => s.StartTimestamp, s => s.EndTimestamp, at, ActiveEnd.Inclusive)
            .ToList();
        foreach (var span in containing)
        {
            var unchanged = Unchanged(span);
            // Of two conflicting observations at one instant, the first decomposed wins.
            if (unchanged || span.StartTimestamp >= at)
            {
                var uploaders = IsUploaderSpan(span, device);
                covered |= uploaders;
                conflicted |= !unchanged;
                if (uploaders && unchanged)
                    restated.Add(span);
                continue;
            }

            if (span.EndTimestamp == at || span.Metadata.IsFromTreatment())
                continue;

            span.EndTimestamp = at;
            spans.Change(span);
            touched.Add(span);
        }

        if (observed is null)
            return touched;

        var next = spans[StateSpanCategory.Override]
            .Where(s => (string.IsNullOrEmpty(device) || s.Source == StateSpan.StoredSource(device)) && s.StartTimestamp >= at)
            .OrderBy(s => s.StartTimestamp)
            .Take(OverrideQueryLimit)
            .FirstOrDefault(s => s.StartTimestamp > at && IsUploaderSpan(s, device));

        var before = next?.StartTimestamp ?? DateTime.MaxValue;
        var storedDevice = ColumnText.DeviceOrApp(device);
        var contraryAt = marks
            .Where(m => (device is null || m.Device == storedDevice) && m.Timestamp > at && m.Timestamp < before
                        && StoredKey(m) != key)
            .OrderBy(m => m.Timestamp).ThenBy(m => m.Id)
            .FirstOrDefault()?.Timestamp;

        var firstLater = contraryAt ?? next?.StartTimestamp;

        if (covered)
        {
            // A conflict decomposed at this instant ends the restated span here. An extension outlives the
            // status that made it, as a span it ended stays ended.
            var end = TimeBounds.Earlier(DeclaredOverrideEnd(ds.Override!, at), firstLater);
            foreach (var span in restated.Where(s => !conflicted && s.EndTimestamp is not null && (end is null || end > s.EndTimestamp)))
            {
                span.EndTimestamp = end;
                spans.Change(span);
                touched.Add(span);
            }

            return touched;
        }

        if (deleted.Any(d => d.IsRepeatedBy(device, at, observed, spans)))
            return touched;

        var opened = BuildOverrideSpan(ds.Override!, device, at, key);

        if (next is not null
            && contraryAt is null
            && !(key is not null && moved.Contains(key))
            && Unchanged(next)
            && !(opened.EndTimestamp < next.StartTimestamp))
        {
            StartAt(next, at, key);
            spans.Change(next);
            touched.Add(next);
            return touched;
        }

        opened.EndTimestamp = TimeBounds.Earlier(opened.EndTimestamp, firstLater);

        spans.Open(opened);
        touched.Add(opened);
        return touched;
    }

    #endregion

    #region Mapping Helpers

    /// <summary>
    /// An OpenAPS/AAPS/Trio payload wins over a Loop one; <see langword="null"/> when the device
    /// status carries neither.
    /// </summary>
    internal V4Models.ApsSnapshot? MapToApsSnapshot(
        DeviceStatus ds, string? legacyId, string? source, Guid? correlationId)
    {
        var snapshot = ds.OpenAps != null ? MapToApsSnapshotFromOpenAps(ds, legacyId, source, correlationId)
            : ds.Loop != null ? MapToApsSnapshotFromLoop(ds, legacyId, source, correlationId)
            : null;
        if (snapshot is not null)
            snapshot.OverrideJson = ds.Override is null ? null : JsonSerializer.Serialize(ds.Override, JsonOptions);
        return snapshot;
    }

    private V4Models.ApsSnapshot MapToApsSnapshotFromOpenAps(
        DeviceStatus ds, string? legacyId, string? source, Guid? correlationId)
    {
        var openAps = ds.OpenAps!;
        var command = ApsStoredColumns.FreshestCommand(openAps);
        var apsSystem = DetectOpenApsVariant(ds);

        var snapshot = new V4Models.ApsSnapshot
        {
            Timestamp = ResolveTimestamp(ds),
            UtcOffset = ds.UtcOffset,
            Device = ds.Device,
            LegacyId = legacyId,
            DataSource = source,
            CorrelationId = correlationId,
            AidAlgorithm = apsSystem,
            Iob = openAps.Iob?.Iob,
            BasalIob = openAps.Iob?.BasalIob,
            BolusIob = openAps.Iob?.BolusIob,
            Cob = openAps.Cob ?? command?.COB,
            CurrentBg = command?.Bg,
            EventualBg = command?.EventualBG,
            TargetBg = ApsStoredColumns.TargetMgdl(command),
            RecommendedBolus = command?.InsulinReq,
            SensitivityRatio = command?.SensitivityRatio,
            Enacted = openAps.Enacted != null
                && (openAps.Enacted.Received == true || openAps.Enacted.Recieved == true),
            ClosedLoop = OrefClosedLoopOf(ds, apsSystem),
            EnactedRate = openAps.Enacted?.Rate,
            EnactedDuration = openAps.Enacted?.Duration,
            EnactedBolusVolume = openAps.Enacted?.Smb is > 0
                ? openAps.Enacted.Smb
                : openAps.Enacted?.Units,
            AidVersion = openAps.Version,
            AdditionalProperties = UploadedExtras.OfOpenAps(openAps),
        };
        ApsSnapshotCurves.FillColumns(snapshot, command);
        snapshot.SuggestedJson = ApsSnapshotCurves.SerializeCommand(openAps.Suggested, snapshot, JsonOptions);
        snapshot.EnactedJson = ApsSnapshotCurves.SerializeCommand(openAps.Enacted, snapshot, JsonOptions);
        return snapshot;
    }

    private static bool? OrefClosedLoopOf(DeviceStatus ds, V4Models.AidAlgorithm apsSystem) => apsSystem switch
    {
        V4Models.AidAlgorithm.Trio => V4Models.OrefClosedLoop.FromTrioDosingMode(
            ds.OpenAps!.ExtensionData?.GetValueOrDefault("dosingMode") is { ValueKind: JsonValueKind.String } mode
                ? mode.GetString()
                : null),
        V4Models.AidAlgorithm.AndroidAps or V4Models.AidAlgorithm.OpenAps => V4Models.OrefClosedLoop.FromAapsPumpStatus(
            ds.Pump?.Status?.Status),
        _ => null,
    };

    private V4Models.ApsSnapshot MapToApsSnapshotFromLoop(
        DeviceStatus ds, string? legacyId, string? source, Guid? correlationId)
    {
        var snapshot = new V4Models.ApsSnapshot
        {
            Timestamp = ResolveTimestamp(ds),
            UtcOffset = ds.UtcOffset,
            Device = ds.Device,
            LegacyId = legacyId,
            DataSource = source,
            CorrelationId = correlationId,
            AidAlgorithm = V4Models.AidAlgorithm.Loop,
            Iob = ds.Loop!.Iob?.Iob,
            BasalIob = ds.Loop.Iob?.BasalIob,
            BolusIob = null,
            Cob = ds.Loop.Cob?.Cob,
            CurrentBg = ds.Loop.Predicted?.Values?.FirstOrDefault(),
            EventualBg = ds.Loop.Predicted?.Values?.LastOrDefault(),
            RecommendedBolus = ds.Loop.RecommendedBolus,
            Enacted = ds.Loop.Enacted?.Received == true,
            EnactedRate = ds.Loop.Enacted?.Rate,
            EnactedDuration = ds.Loop.Enacted?.Duration,
            EnactedBolusVolume = ds.Loop.Enacted?.BolusVolume,
            AidVersion = null,
        };
        ApsSnapshotCurves.FillColumns(snapshot, ds.Loop);
        snapshot.LoopJson = ApsSnapshotCurves.SerializeLoop(ds.Loop, snapshot, JsonOptions);
        return snapshot;
    }

    private V4Models.PumpSnapshot MapToPumpSnapshot(
        DeviceStatus ds, string? legacyId, string? source, Guid? correlationId)
    {
        return new V4Models.PumpSnapshot
        {
            Timestamp = ResolveTimestamp(ds),
            UtcOffset = ds.UtcOffset,
            Device = ds.Device,
            LegacyId = legacyId,
            DataSource = source,
            CorrelationId = correlationId,
            Manufacturer = ds.Pump!.Manufacturer,
            Model = ds.Pump.Model,
            Reservoir = ds.Pump.Reservoir,
            ReservoirDisplay = ds.Pump.ReservoirDisplayOverride,
            BatteryPercent = ds.Pump.Battery?.Percent,
            BatteryVoltage = ds.Pump.Battery?.Voltage,
            Bolusing = ds.Pump.Status?.Bolusing,
            Suspended = ds.Pump.ReportedSuspended(),
            PumpStatus = ds.Pump.Status?.Status,
            PumpMode = ds.Pump.PumpMode,
            // The folds read the clock back from the stored snapshot.
            Clock = RecordTime.FitUploaded(ds.Pump.Clock, ColumnLengths.PumpSnapshot.Clock),
            Iob = ds.Pump.Iob?.Iob,
            BolusIob = ds.Pump.Iob?.BolusIob,
            AdditionalProperties = UploadedExtras.OfPump(ds.Pump),
        };
    }

    private V4Models.UploaderSnapshot MapToUploaderSnapshot(
        DeviceStatus ds, string? legacyId, string? source, Guid? correlationId)
    {
        return new V4Models.UploaderSnapshot
        {
            Timestamp = ResolveTimestamp(ds),
            UtcOffset = ds.UtcOffset,
            Device = ds.Device,
            LegacyId = legacyId,
            DataSource = source,
            CorrelationId = correlationId,
            Name = ds.Uploader?.Name,
            Battery = ds.ReportedUploaderBattery,
            BatteryVoltage = ds.Uploader?.BatteryVoltage,
            IsCharging = ds.ReportedCharging(),
            Temperature = ds.Uploader?.Temperature,
            Type = ds.Uploader?.Type,
            HasUploaderBlock = ds.Uploader is not null,
            AdditionalProperties = UploadedExtras.OfUploader(ds),
        };
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Distinguishes between vanilla OpenAPS, AAPS, and Trio based on payload heuristics.
    /// All three post under the "openaps" devicestatus key.
    /// - AAPS: uploader name contains "AndroidAPS", or the top-level <c>app</c> is "AAPS" (what
    ///   NSClientV3 sends, with an empty uploader block)
    /// - Trio: openaps block includes a version field
    /// - Vanilla OpenAPS: neither of the above
    /// </summary>
    internal static V4Models.AidAlgorithm DetectOpenApsVariant(DeviceStatus ds)
    {
        if (ds.Uploader?.Name?.Contains("AndroidAPS", StringComparison.OrdinalIgnoreCase) == true
            || IsAapsApp(ds))
            return V4Models.AidAlgorithm.AndroidAps;

        if (!string.IsNullOrEmpty(ds.OpenAps?.Version))
            return V4Models.AidAlgorithm.Trio;

        return V4Models.AidAlgorithm.OpenAps;
    }

    private static bool IsAapsApp(DeviceStatus ds) =>
        ds.ExtensionData?.TryGetValue("app", out var app) == true
        && app.ValueKind == JsonValueKind.String
        && app.GetString() is { } name
        && (name.Equals("AAPS", StringComparison.OrdinalIgnoreCase)
            || name.Equals("AndroidAPS", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Resolves the best available timestamp for a device status record.
    /// Priority: Mills (already normalized from date) > OpenAPS IOB time >
    /// <see cref="ApsStoredColumns.FreshestCommand"/> timestamp > Loop timestamp > Pump clock > CreatedAt >
    /// Loop predicted start date > now. <see cref="NormalizeMills"/> sets CreatedAt to the receipt time
    /// when the upload has none, as Nightscout does, so the last two are reached only when CreatedAt
    /// does not parse.
    /// </summary>
    internal DateTime ResolveTimestamp(DeviceStatus ds)
    {
        // Only a status that deletes by its id gets here with a time no date can hold.
        if (ds.Mills > 0 && RepresentableInstant.Of(ds.Mills) is { } at)
            return at;

        if (RecordTime.ParseUploaded(ds.OpenAps?.Iob?.Time) is { } iobTime)
            return iobTime;

        var command = ds.OpenAps is null ? null : ApsStoredColumns.FreshestCommand(ds.OpenAps);
        if (RecordTime.ParseUploaded(command?.Timestamp) is { } commandTime)
            return commandTime;

        if (RecordTime.ParseUploaded(ds.Loop?.Timestamp) is { } loopTime)
            return loopTime;

        if (RecordTime.ParseUploaded(ds.Pump?.Clock) is { } pumpTime)
            return pumpTime;

        if (RecordTime.ParseUploaded(ds.CreatedAt) is { } createdTime)
            return createdTime;

        // predicted.startDate is the latest reading's time, not the cycle's
        if (RecordTime.ParseUploaded(ds.Loop?.Predicted?.StartDate) is { } predictedTime)
            return predictedTime;

        return RecordTime.AtMillisecond(_time.GetUtcNow().UtcDateTime);
    }

    private static Dictionary<string, object> BuildOverrideMetadata(OverrideStatus overrideStatus)
    {
        var metadata = new Dictionary<string, object>
        {
            [StateSpanMetadataExtensions.CollectionKey] = StateSpanMetadataExtensions.DeviceStatusCollection,
        };

        if (!string.IsNullOrEmpty(overrideStatus.Name))
            metadata["name"] = overrideStatus.Name;

        if (overrideStatus.Multiplier.HasValue)
            metadata["multiplier"] = overrideStatus.Multiplier.Value;

        if (overrideStatus.CurrentCorrectionRange?.MinValue.HasValue == true)
            metadata["currentCorrectionRange.minValue"] = overrideStatus.CurrentCorrectionRange.MinValue.Value;

        if (overrideStatus.CurrentCorrectionRange?.MaxValue.HasValue == true)
            metadata["currentCorrectionRange.maxValue"] = overrideStatus.CurrentCorrectionRange.MaxValue.Value;

        return metadata;
    }

    #endregion

    /// <inheritdoc />
    /// <remarks>
    /// Rows carrying the group's legacy id are deleted under it, which reaches every row of a forked
    /// group; the rest (a status stored without one) by id. Deletes take the caller's attribution, so a
    /// user's delete leaves tombstones that refuse a re-upload.
    /// </remarks>
    public async Task<int> DeleteStoredAsync(
        string storedId, WriteOrigin origin, CancellationToken ct = default, Guid? anchorId = null, bool keepsSuspensions = false)
    {
        if (await LoadStoredGroupAsync(storedId, anchorId, ct) is not { } group)
            return 0;

        List<V4Models.PumpSnapshot> pumps = keepsSuspensions
            ? []
            : [.. (await _pumpRepo.GetByLegacyIdsAsync([group.LegacyId], ct)).Concat(group.Pump is { } pump ? [pump] : []).DistinctBy(p => p.Id)];
        var deleted = 0;
        if (group.Aps?.LegacyId == group.LegacyId || group.Pump?.LegacyId == group.LegacyId
            || group.Uploader?.LegacyId == group.LegacyId)
        {
            deleted += await _apsRepo.DeleteByLegacyIdAsync(group.LegacyId, origin, ct);
            await DeletePumpsAsync(
                [.. pumps.Where(p => p.LegacyId == group.LegacyId)], async () => deleted += await _pumpRepo.DeleteByLegacyIdAsync(group.LegacyId, origin, ct), origin);
            deleted += await _uploaderRepo.DeleteByLegacyIdAsync(group.LegacyId, origin, ct);
        }

        deleted += await DeleteUnkeyedAsync(_apsRepo, group.Aps, group.LegacyId, origin, ct);
        await DeletePumpsAsync(
            [.. pumps.Where(p => p.Id == group.Pump?.Id && p.LegacyId != group.LegacyId)],
            async () => deleted += await DeleteUnkeyedAsync(_pumpRepo, group.Pump, group.LegacyId, origin, ct), origin);
        deleted += await DeleteUnkeyedAsync(_uploaderRepo, group.Uploader, group.LegacyId, origin, ct);
        deleted += await _extrasRepo.DeleteByCorrelationIdAsync(group.CorrelationId, ct);
        deleted += await _sensorStateRepo.DeleteByCorrelationIdAsync(group.CorrelationId, origin, ct);
        deleted += (await RetractOverrideAsync(group, origin, ct)).Count;

        if (deleted > 0)
            Logger.LogDebug("Deleted {Count} v4 records for device status {StoredId}", deleted, storedId);

        return deleted;
    }

    private static async Task<int> DeleteUnkeyedAsync<TRecord>(
        ILegacyKeyedRepository<TRecord> repository, TRecord? member, string legacyId,
        WriteOrigin origin, CancellationToken ct)
        where TRecord : class, V4Models.IV4Record
    {
        if (member is null || member.LegacyId == legacyId)
            return 0;

        await repository.DeleteAsync(member.Id, origin, ct);
        return 1;
    }
}
