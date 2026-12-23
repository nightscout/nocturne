using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Nocturne.API.Services.DeviceStatuses;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Repositories.V4;

using V4Models = Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Decomposes legacy <see cref="DeviceStatus"/> records into typed v4 snapshot tables.
/// Extracts APS (<see cref="V4Models.ApsSnapshot"/> for OpenAPS/AAPS/Trio and Loop), pump
/// (<see cref="V4Models.PumpSnapshot"/>), and uploader (<see cref="V4Models.UploaderSnapshot"/>)
/// snapshots, and persists them with idempotent create-or-update via <c>LegacyId</c> matching. The
/// sections no snapshot holds go to <see cref="V4Models.DeviceStatusExtras"/>, and a sensor state the
/// status reports (<see cref="ReportedSensorStates"/>) to a <see cref="V4Models.SensorStateReport"/>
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
    public async Task<V4Models.DecompositionResult?> ReplaceAsync(
        string storedId, DeviceStatus ds, WriteOrigin origin, CancellationToken ct = default)
    {
        if (await LoadStoredGroupAsync(storedId, ct) is not { } group)
            return null;

        NormalizeMills(ds);
        ds.Id = group.LegacyId;
        group = group with { OverrideRebuilt = await IsRebuiltOverrideAsync(group, ds.Override, ct) };

        IReadOnlyList<StateSpan> withdrawn;
        using (SystemAttributedBatchWrites(_auditContext))
        {
            if (group.Aps is { } aps && ds.OpenAps == null && ds.Loop == null)
                await _apsRepo.DeleteAsync(aps.Id, origin, ct);
            if (group.Pump is { } pump && ds.Pump == null)
                await _pumpRepo.DeleteAsync(pump.Id, origin, ct);
            if (group.Uploader is { } uploader && ds.Uploader == null && !ds.UploaderBattery.HasValue)
                await _uploaderRepo.DeleteAsync(uploader.Id, origin, ct);
            await _extrasRepo.DeleteByCorrelationIdAsync(group.CorrelationId, ct);
            await _sensorStateRepo.DeleteByCorrelationIdAsync(group.CorrelationId, origin, ct);
            withdrawn = await RetractOverrideAsync(group, origin, ct);
        }

        var replaced = withdrawn
            .FirstOrDefault(s => IsSameKey(s.OriginalId, group.LegacyId) && IsAsSent(s, group.Aps?.OverrideJson));

        BatchStatus status = new(ds, group.LegacyId, group.CorrelationId, ResolveTimestamp(ds));
        var result = new DeviceStatusDecomposition { CorrelationId = status.CorrelationId };
        result.Begin([status.CorrelationId]);
        // An edit by id never claims, so it names no source.
        await DecomposeAsync([status], source: null, group, origin, result, ct);
        if (replaced?.RecordId is { } recordId)
            await EraseReplacedAsync(recordId, ct);
        return result;
    }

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
            || ds.Uploader != null || ds.UploaderBattery.HasValue;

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
        ds.Device?.StartsWith("CareLink", StringComparison.OrdinalIgnoreCase) == true
            ? ds.Pump?.Serial ?? ds.Pump?.Model
            : ds.Pump?.Model;

    /// <summary>
    /// Parses a stored pump-mode string into the Automatic/Manual subset of <see cref="PumpModeState"/>
    /// that this decomposer tracks. Returns null for absent or out-of-scope states (e.g. Suspended,
    /// which is owned by <see cref="PumpSuspensionFold"/>).
    /// </summary>
    internal static PumpModeState? ParsePumpMode(string? value)
    {
        if (EnumNames.TryParseDefined<PumpModeState>(value, out var mode)
            && mode is PumpModeState.Automatic or PumpModeState.Manual)
            return mode;
        return null;
    }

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
            ? RecordTime.AtMillisecond((ParseTimestampToDateTime(reported.Timestamp) ?? timestamp)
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
    private V4Models.DeviceStatusExtras? BuildExtras(DeviceStatus ds, Guid correlationId)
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
            CorrelationId = correlationId,
            Timestamp = ResolveTimestamp(ds),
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
        bool OverrideRebuilt = false);

    /// <summary>
    /// Resolves <paramref name="storedId"/>, the id a projected status carries (its legacy id, else its
    /// anchor's uuid), to the snapshots stored for it. A sibling is found under the anchor's legacy id
    /// first, so a group whose correlation ids have forked still converges on one row per table.
    /// </summary>
    private async Task<StoredGroup?> LoadStoredGroupAsync(string storedId, CancellationToken ct)
    {
        V4Models.IV4Record? anchor = await _apsRepo.GetByLegacyIdAsync(storedId, ct)
            ?? (V4Models.IV4Record?)await _pumpRepo.GetByLegacyIdAsync(storedId, ct)
            ?? await _uploaderRepo.GetByLegacyIdAsync(storedId, ct);
        if (anchor is null && Guid.TryParse(storedId, out var uuid))
        {
            anchor = await _apsRepo.GetByIdAsync(uuid, ct)
                ?? (V4Models.IV4Record?)await _pumpRepo.GetByIdAsync(uuid, ct)
                ?? await _uploaderRepo.GetByIdAsync(uuid, ct);
        }

        if (anchor is null)
            return null;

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
    /// The <see cref="StoredKey"/> of the status whose snapshots were just written, so an override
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
    /// start (<see cref="IStateSpanService.UpdateStateSpanAsync"/>).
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
            if ((await _stateSpanService.WithdrawStateSpanAsync(span.Id!, origin, ct)).Count > 0)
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
    /// <paramref name="hidden"/> copy has no next one.
    /// </summary>
    /// <param name="origin">How the move is written, or null to decide only.</param>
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
            return Rounded(held.TryReadDecimal(key)) == Rounded(observed.TryReadDecimal(key));
        }
        catch (OverflowException)
        {
            // A sent number that no decimal holds cannot be compared.
            return false;
        }
    }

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
                && Rounded(held.OverrideScaleFactor()) == Rounded(observed.OverrideScaleFactor());
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    /// <summary>A stored status that holds a span at the time it starts.</summary>
    /// <param name="Key">The status's <see cref="StoredKey"/>.</param>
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
    /// spans the preload read, written back in one update and one upsert.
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

        var correlationIds = await GetStoredCorrelationIdsAsync(statuses.Select(s => s.Id), SnapshotTables, ct);
        var stored = statuses
            .Where(s => s.Id is { } id && correlationIds.ContainsKey(id))
            .ToHashSet<DeviceStatus>(ReferenceEqualityComparer.Instance);
        var batch = statuses
            .Select(ds => new BatchStatus(ds, ds.Id, CorrelationIdFor(ds.Id, correlationIds), ResolveTimestamp(ds)))
            .ToList();
        var result = into ?? new DeviceStatusDecomposition();
        result.CorrelationId = batch[0].CorrelationId;
        result.Stored = stored;
        result.Begin([.. batch.Select(s => s.CorrelationId)]);

        var writing = await SettleInvalidAsync(batch, source, origin, result, ct);
        return writing.Count == 0 ? result : await DecomposeAsync(writing, source, group: null, origin, result, ct);
    }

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
    /// whose id holds none is stored as snapshots already deleted. A status is named only by its id. A write
    /// that <see cref="DecomposerBase.RemovesNothing"/> leaves the live group as it is.
    /// </summary>
    /// <remarks>
    /// A status stored deleted keeps its snapshots alone: its extras and sensor state are read only
    /// with a live snapshot, and resolving its devices would mark them in use.
    /// </remarks>
    /// <returns>The statuses that write as usual.</returns>
    private async Task<IReadOnlyList<BatchStatus>> SettleInvalidAsync(
        IReadOnlyList<BatchStatus> batch, string? source, WriteOrigin origin, DeviceStatusDecomposition result,
        CancellationToken ct)
    {
        var ids = batch.Where(s => s.Status.IsValid == false).Select(s => s.LegacyId).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToList();
        if (!batch.Any(s => s.Status.IsValid == false))
            return batch;

        var live = (await _apsRepo.GetByLegacyIdsAsync(ids, ct)).Select(r => r.LegacyId)
            .Concat((await _pumpRepo.GetByLegacyIdsAsync(ids, ct)).Select(r => r.LegacyId))
            .Concat((await _uploaderRepo.GetByLegacyIdsAsync(ids, ct)).Select(r => r.LegacyId))
            .OfType<string>()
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
    /// with no legacy id is named by its anchor snapshot's id, as <see cref="StoredKey"/> puts it on
    /// the wire, and the anchor's siblings follow it through their shared correlation id.
    /// </summary>
    /// <remarks>
    /// An override uploaded with such a status is stored under that same <see cref="StoredKey"/>, so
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
    }

    /// <summary>The models one status builds, before any is written.</summary>
    private sealed record BatchModels(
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

        await WriteSnapshotsAsync(models, group, result, origin, ct);
        await StampLoopAsync(result, ct);
        var spans = await PreloadSpansAsync(batch, result, ct);

        await FoldOverridesAsync(batch, spans, result, result.SpanOwners, ct);
        await FoldPumpModesAsync(result.StoredRecords.OfType<V4Models.PumpSnapshot>(), spans, result.SpanOwners, ct);
        await spans.WriteAsync(_stateSpanService, result, result.SpanOwners, origin, ct);
        return result;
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
            .Select(OpenerId)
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
    public async Task<IReadOnlyDictionary<string, DateTime>> ReplayPumpModesAsync(
        IReadOnlyCollection<Guid> snapshotIds, WriteOrigin origin,
        bool moveEndsWithStarts = false, CancellationToken ct = default)
    {
        var pumps = await _pumpRepo.GetByIdsAsync(snapshotIds, ct);
        if (pumps.Count == 0)
            return new Dictionary<string, DateTime>();

        var result = new DeviceStatusDecomposition();
        var spans = new SpanState(await PumpModeSpansAroundAsync(pumps, ct));
        await FoldPumpModesAsync(pumps, spans, result.SpanOwners, ct, storedBy: pumps.Max(p => p.CreatedAt), moveEndsWithStarts);
        await spans.WriteAsync(_stateSpanService, result, result.SpanOwners, origin, ct);
        return spans.OpenedArrivals();
    }

    /// <inheritdoc />
    /// <remarks>
    /// <see cref="PumpSuspensionFold"/> and <see cref="FoldPumpMode"/> write nothing for a snapshot whose
    /// suspension, and whose pump mode where it has one, are its prior's. The prior
    /// <see cref="FoldPumpModesAsync"/> gives a snapshot folded again is one at the latest date before it among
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
    public Task<(Guid? LastId, int Written)> CorrectCareLinkClocksAsync(Guid afterId, int count, CancellationToken ct = default) =>
        _pumpRepo.CorrectClocksAsync(DataSources.CareLinkConnector, afterId, count, CareLinkPumpClocks.Corrected, ct);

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

            if (ds.Uploader != null || ds.UploaderBattery.HasValue)
            {
                uploader = sightings.Count;
                sightings.Add(new(V4Models.DeviceCategory.Uploader, ds.Uploader?.Name, ds.Uploader?.Type ?? "unknown", status.Mills));
            }

            slots.Add((pump, uploader));
        }

        var ids = await _deviceService.ResolveManyAsync(sightings, ct);
        return [.. slots.Select(s => (s.Pump is { } p ? ids[p] : null, s.Uploader is { } u ? ids[u] : null))];
    }

    private BatchModels BuildModels(
        BatchStatus status, string? source, Guid? pumpDeviceId, Guid? uploaderDeviceId,
        IPatientDeviceLinks links, StoredGroup? group)
    {
        var (ds, legacyId, correlationId, _) = status;
        var statusSource = source;
        if (group is not null
            && StoredDataSourceExtensions.SyncKeyOfAddedPart(
                [(group.Pump?.DataSource, null), (group.Uploader?.DataSource, null), (group.Aps?.DataSource, null)],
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
        if (ds.Uploader != null || ds.UploaderBattery.HasValue)
        {
            uploader = MapToUploaderSnapshot(ds, legacyId, source, correlationId);
            uploader.DeviceId = uploaderDeviceId;
            if (group is { Uploader: null })
                uploader.DataSource = statusSource;
        }

        var extras = BuildExtras(ds, correlationId);
        return new BatchModels(
            aps, pump, uploader, extras, extras is null ? null : ReportedSensorStates.Of(ds, extras, statusSource));
    }

    /// <summary>
    /// One bulk upsert per snapshot table, then the extras of the groups still holding a snapshot, each
    /// with its sensor state report. A replacement writes its group's rows by their stored ids
    /// instead: a row may carry no legacy id, or another one, for the bulk upsert to match it by.
    /// </summary>
    private async Task WriteSnapshotsAsync(
        IReadOnlyList<BatchModels> models, StoredGroup? group, V4Models.DecompositionResult result,
        WriteOrigin origin, CancellationToken ct)
    {
        var apsList = models.Select(m => m.Aps).OfType<V4Models.ApsSnapshot>().ToList();
        var pumpList = models.Select(m => m.Pump).OfType<V4Models.PumpSnapshot>().ToList();
        var uploaderList = models.Select(m => m.Uploader).OfType<V4Models.UploaderSnapshot>().ToList();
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
            await WriteExtrasAsync(Unheld(extrasList));
            return;
        }

        using (SystemAttributedBatchWrites(_auditContext))
        {
            await BulkUpsertAsync(_apsRepo, apsList, result, origin, ct);
            await BulkUpsertAsync(_pumpRepo, pumpList, result, origin, ct);
            await BulkUpsertAsync(_uploaderRepo, uploaderList, result, origin, ct);
            await WriteExtrasAsync(await UnstoredAsync(Unheld(extrasList)));
        }

        // A sensor state report is a part of its status's extras: written only with them, under the
        // correlation id its repository holds a re-send off by. That is the id the group's stored
        // snapshots kept when the history clamp hides them (KeptCorrelationIds).
        async Task WriteExtrasAsync(List<V4Models.DeviceStatusExtras> extras)
        {
            foreach (var e in extras)
                e.CorrelationId = kept.Resolve(e.CorrelationId);
            foreach (var s in sensorStates)
            {
                if (s.CorrelationId is { } id)
                    s.CorrelationId = kept.Resolve(id);
            }

            await BulkCreateAsync(_extrasRepo, extras, result, origin, ct);
            var groups = extras.Select(e => e.CorrelationId).ToHashSet();
            await BulkCreateAsync(
                _sensorStateRepo, [.. sensorStates.Where(s => s.CorrelationId is { } id && groups.Contains(id))], result, origin, ct);
        }

        // A group with no snapshot has no legacy-keyed row to keep its correlation id, so its re-send
        // mints a fresh one; its extras are matched to the stored row by what they hold instead.
        async Task<List<V4Models.DeviceStatusExtras>> UnstoredAsync(List<V4Models.DeviceStatusExtras> extras)
        {
            var snapshotGroups = apsList.Select(a => a.CorrelationId)
                .Concat(pumpList.Select(p => p.CorrelationId))
                .Concat(uploaderList.Select(u => u.CorrelationId))
                .ToHashSet();
            var unkeyed = extras.Where(e => !snapshotGroups.Contains(e.CorrelationId)).ToList();
            if (unkeyed.Count == 0)
                return extras;

            var stored = await _extrasRepo.FindStoredAsync(unkeyed, ct);
            var matched = unkeyed.Zip(stored).Where(m => m.Second is not null).ToList();
            result.UnchangedRecords.AddRange(matched.Select(m => m.Second!));
            var held = matched.Select(m => m.First).ToHashSet();
            return [.. extras.Where(e => !held.Contains(e))];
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

        return new SpanState([.. overrides, .. await PumpModeSpansAroundAsync([.. written.StoredRecords.OfType<V4Models.PumpSnapshot>()], ct)]);
    }

    /// <summary>
    /// The pump-mode spans open or overlapping the observations of <paramref name="pumps"/>, each one's
    /// timestamp and its transition's <see cref="PumpModeSpanClock.Transition.ReadAt"/>, and the first
    /// <see cref="PumpModeSpanClock.FollowingRead"/> after them from each of their pumps.
    /// </summary>
    private async Task<IReadOnlyList<StateSpan>> PumpModeSpansAroundAsync(
        IReadOnlyCollection<V4Models.PumpSnapshot> pumps, CancellationToken ct)
    {
        var transitions = pumps.SelectMany(p => TransitionOf(p).ReadAt.Append(p.Timestamp)).ToList();
        return transitions.Count == 0
            ? []
            : await _stateSpanService.GetStateSpansAroundAsync(
                StateSpanCategory.PumpMode, transitions.Min(), transitions.Max(),
                [.. pumps.Select(p => p.Device).Distinct()], PumpModeSpanClock.FollowingRead, ct);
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

        foreach (var status in observing)
        {
            var key = status.LegacyId ?? GroupKey(stored[status.CorrelationId]);
            foreach (var span in FoldOverride(status, key, spans, marks))
                owners[span] = status.CorrelationId;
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
        BatchStatus status, string? key, SpanState spans, IReadOnlyList<V4Models.ApsSnapshotMark> marks)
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
        var contraryAt = marks
            .Where(m => (device is null || m.Device == device) && m.Timestamp > at && m.Timestamp < before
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

        var opened = BuildOverrideSpan(ds.Override!, device, at, key);

        if (next is not null
            && contraryAt is null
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

    /// <summary>
    /// Folds each of <paramref name="stored"/>, and the snapshot it is now the prior of (<see cref="PumpFoldSuccessors"/>),
    /// oldest first, into the <see cref="StateSpanCategory.PumpMode"/> spans, each against the newest snapshot
    /// dated strictly before it (of those dated alike, the one with the lowest id). A span a successor's fold
    /// opens or changes belongs to the snapshot of <paramref name="stored"/> that made it a successor. For the
    /// suspension, the priors and successors are those among the snapshots that say whether the pump is suspended
    /// (<see cref="ReportedSuspensions"/>).
    /// </summary>
    /// <remarks>
    /// <para>Given <paramref name="storedBy"/>, only the snapshots stored by then are priors or successors: stored
    /// snapshots folded again are judged against the prior their first fold had, as a snapshot stored after
    /// them was not there. A live batch reads every stored snapshot, since one sent again keeps the time it
    /// was first stored, which says nothing of what it is folded against now.</para>
    /// <para>An unchanged snapshot is folded too: its spans may not have been written when it was, since the
    /// snapshots and the spans commit separately. The already-folded guards in
    /// <see cref="PumpSuspensionFold"/> and <see cref="FoldPumpMode"/> make a second fold write nothing. They
    /// look for the spans keyed to each snapshot and its prior, and for the spans a transition ended, which
    /// are read by key and by the ends each transition can give (<see cref="PumpModeSpanClock.Transition.Ends"/>),
    /// since <see cref="PumpModeSpanClock.OpensAt"/> can start one outside the window the fold reads.</para>
    /// </remarks>
    private async Task FoldPumpModesAsync(
        IEnumerable<V4Models.PumpSnapshot> stored, SpanState spans, Dictionary<StateSpan, Guid> owners, CancellationToken ct,
        DateTime? storedBy = null, bool moveEndsWithStarts = false)
    {
        var batch = stored.ToList();
        if (batch.Count == 0)
            return;

        var timeline = await _pumpRepo.GetTimelineAsync(
            batch.Min(p => p.Timestamp), batch.Max(p => p.Timestamp), storedBy, ct);
        var priors = timeline.OrderBy(p => p.Timestamp).ThenBy(p => p.Id).ToList();
        var modePriors = priors.DistinctBy(p => p.Timestamp).ToList();
        var modeSuccessors = PumpFoldSuccessors.Of(batch, priors);
        var reported = await ReportedSuspensions.ReadAsync(
            _pumpRepo, batch, timeline, HoldsAStatusSuspension(spans, batch), storedBy, ct);
        var successors = new Dictionary<Guid, (V4Models.PumpSnapshot Successor, V4Models.PumpSnapshot Follows)>(modeSuccessors);
        foreach (var (id, successor) in PumpFoldSuccessors.Of(batch, reported.Snapshots))
            successors.TryAdd(id, successor);

        var ids = batch.Select(p => p.Id).ToHashSet();
        var newest = batch.MaxBy(p => p.Timestamp)!;
        V4Models.PumpSnapshot OwnerOf(V4Models.PumpSnapshot pump) =>
            successors.TryGetValue(pump.Id, out var successor) ? successor.Follows : pump;
        // The expiries first: the snapshot that ends one can open the next suspension.
        var folds = reported.Expiries.Select(expiry => new PumpFold(
                expiry.First,
                successors.TryGetValue(expiry.Status.Id, out var successor)
                    ? successor.Follows
                    : batch.Where(p => p.Timestamp >= expiry.Status.Timestamp).MinBy(p => p.Timestamp) ?? newest,
                new PumpTransition.Resume(TransitionOf(expiry))
                {
                    Prior = expiry.Delivering is { } delivering ? SuspendOf(expiry.Status, delivering.Device) : null,
                }))
            .Concat(batch.Concat(successors.Values.Select(s => s.Successor)).Select(pump => new PumpFold(
                pump, OwnerOf(pump),
                SuspensionOf(pump, reported.SuspendedBefore(pump.Timestamp), successors.ContainsKey(pump.Id))
                    ?? (reported.EndsASilence(pump) ? new PumpTransition.Resume(TransitionOf(pump)) : null))
            {
                FoldsMode = ids.Contains(pump.Id) || modeSuccessors.ContainsKey(pump.Id),
            }))
            .OrderBy(f => f.Pump.Timestamp)
            .ToList();

        await ReadGuardedSpansAsync(folds, spans, ct);
        var expired = await ReadExpiredSpansAsync(reported, spans, storedBy, ct);
        folds = await WithoutCountedPriorsAsync(folds, reported, spans, storedBy, ct);
        var openerOf = await OpenersAsync(spans, [.. timeline, .. reported.Snapshots], ct);
        foreach (var (suspend, from) in await ContinuationsAsync(reported, expired, openerOf, storedBy, ct))
        {
            folds = [.. folds.Select(f => f.Pump.Id == suspend.Id && f.Suspension is null
                ? f with { Suspension = SuspendOf(suspend, suspend.Device, continuesFrom: from) }
                : f)];
        }

        var suspensionFold = await PumpSuspensionFold.OpenAsync(
            spans, [.. folds.Select(f => f.Suspension).OfType<PumpTransition>()],
            new StoredStatuses(
                _pumpRepo, batch, reported,
                folds.Where(f => f.Suspension is not null).ToDictionary(f => f.Suspension!, f => f.Pump), storedBy),
            openerOf, ct);
        foreach (var fold in folds)
        {
            var owner = fold.Owner.CorrelationId ?? Guid.Empty;
            if (fold.Suspension is not null)
            {
                var folded = suspensionFold.Fold(fold.Suspension);
                foreach (var span in folded.Ended)
                    owners[span] = owner;
                if (folded.Opened is { } opened)
                    owners[opened] = owner;
            }

            if (!fold.FoldsMode)
                continue;
            foreach (var span in FoldPumpMode(
                fold.Pump, ReportedSuspensions.NewestBefore(modePriors, fold.Pump.Timestamp), spans, openerOf))
                owners[span] = owner;
        }

        var contradicted = await suspensionFold.EndContradictedAsync(
            RepeatedDeliveries(batch, reported.Snapshots),
            sentAt => RepeatedDeliveriesAsync(sentAt, newest.Timestamp, storedBy, ct),
            span => storedBy is null ? Task.FromResult<(DateTime End, bool Expired)?>(null) : ReplacedEndAsync(span, moveEndsWithStarts, ct));
        foreach (var span in contradicted)
            owners[span] = newest.CorrelationId ?? Guid.Empty;
    }

    /// <summary>One snapshot a fold takes in order, and what it says.</summary>
    /// <param name="Pump">The snapshot.</param>
    /// <param name="Owner">The snapshot of the batch the spans it opens or changes belong to.</param>
    /// <param name="Suspension">The suspend or resume it reports, if any.</param>
    private sealed record PumpFold(V4Models.PumpSnapshot Pump, V4Models.PumpSnapshot Owner, PumpTransition? Suspension)
    {
        /// <summary>Whether its pump mode is folded, not only its suspension.</summary>
        public bool FoldsMode { get; init; }
    }

    /// <summary>Whether a suspension a snapshot opened is open, or overlaps <paramref name="batch"/>.</summary>
    private static bool HoldsAStatusSuspension(SpanState spans, List<V4Models.PumpSnapshot> batch)
    {
        var (from, through) = (batch.Min(p => p.Timestamp), batch.Max(p => p.Timestamp));
        return spans[StateSpanCategory.PumpMode].Any(s => PumpModeLines.IsSuspension(s.State)
            && s.OriginalId?.StartsWith(SuspendedSpanKey, StringComparison.Ordinal) == true
            && (s.EndTimestamp is null || (s.StartTimestamp <= through && s.EndTimestamp >= from)));
    }

    /// <summary>
    /// The end of the row a rebuild deleted under the key of <paramref name="span"/>, moved as the span's start moved
    /// when <paramref name="moveWithStart"/> says so, and whether that row expired there; none when that row had no end.
    /// </summary>
    private async Task<(DateTime End, bool Expired)?> ReplacedEndAsync(StateSpan span, bool moveWithStart, CancellationToken ct)
    {
        if (await _stateSpanService.GetResetPumpModeSpanAsync(span.OriginalId!, ct) is not { } row || row.End is not { } end)
            return null;
        return (moveWithStart ? end + (span.StartTimestamp - row.Start) : end, row.Expired);
    }

    /// <summary>
    /// The pairs in a row of the run of delivering snapshots that ends <paramref name="reported"/>, oldest first; none
    /// unless <paramref name="batch"/> holds the newest. Of those dated alike, the first stands for all, and each must
    /// say that the pump delivers.
    /// </summary>
    /// <remarks>
    /// All of the run, not its last two: the newest can be dated ahead, which gives no order, when those before it
    /// contradict a suspension.
    /// </remarks>
    /// <param name="batch">The snapshots folded.</param>
    /// <param name="reported">The snapshots around them that say whether the pump is suspended, in date order.</param>
    private static IReadOnlyList<PumpSuspensionFold.RepeatedDelivery> RepeatedDeliveries(
        List<V4Models.PumpSnapshot> batch, List<V4Models.PumpSnapshot> reported)
    {
        var ids = batch.Select(p => p.Id).ToHashSet();
        var dates = reported.GroupBy(p => p.Timestamp).ToList();
        if (dates.Count == 0 || !dates[^1].Any(p => ids.Contains(p.Id)))
            return [];

        var run = Enumerable.Reverse(dates)
            .TakeWhile(dated => dated.All(p => p.Suspended == false))
            .Select(dated => TransitionOf(dated.First()))
            .Reverse()
            .ToList();
        return [.. run.Zip(run.Skip(1), (previous, repeated) => new PumpSuspensionFold.RepeatedDelivery(previous, repeated))];
    }

    private const int SnapshotsPage = 500;

    /// <summary>
    /// The pairs <see cref="RepeatedDeliveries"/> describes among all the stored snapshots dated from
    /// <paramref name="from"/> through <paramref name="through"/>, oldest first, read a page at a time: a suspension can
    /// have been open for months, and its reader stops at the first pairs.
    /// </summary>
    private async IAsyncEnumerable<PumpSuspensionFold.RepeatedDelivery> RepeatedDeliveriesAsync(
        DateTime from, DateTime through, DateTime? storedBy, [EnumeratorCancellation] CancellationToken ct)
    {
        V4Models.PumpSnapshot? previous = null;
        V4Models.PumpSnapshot? dated = null;
        var delivers = false;
        var after = (At: from, Id: Guid.Empty);
        while (true)
        {
            var page = await _pumpRepo.GetPageAfterAsync(after, through, SnapshotsPage, storedBy, ct);
            foreach (var snapshot in page.Where(p => p.Suspended is not null))
            {
                if (snapshot.Timestamp == dated?.Timestamp)
                {
                    delivers &= snapshot.Suspended == false;
                    continue;
                }

                if (delivers && previous is not null)
                    yield return new(TransitionOf(previous), TransitionOf(dated!));
                previous = delivers ? dated : null;
                dated = snapshot;
                delivers = snapshot.Suspended == false;
            }

            if (page.Count < SnapshotsPage)
                break;
            after = (page[^1].Timestamp, page[^1].Id);
        }

        if (delivers && previous is not null)
            yield return new(TransitionOf(previous), TransitionOf(dated!));
    }

    /// <summary>
    /// The suspend or resume <paramref name="snapshot"/> reports, given the snapshot before it that says the pump is
    /// still suspended (<see cref="ReportedSuspensions.SuspendedBefore"/>), if any. None from one that does not say.
    /// </summary>
    /// <remarks>
    /// It assumes one insulin pump a tenant, as alerting does, and compares the snapshots of every device: a second
    /// pump's resume can end the first one's suspension.
    /// </remarks>
    private static PumpTransition? SuspensionOf(
        V4Models.PumpSnapshot snapshot, V4Models.PumpSnapshot? suspendedBy, bool foldedAgain) =>
        (snapshot.Suspended, suspendedBy) switch
        {
            (true, null) => SuspendOf(snapshot, snapshot.Device, foldedAgain),
            (false, { } prior) => new PumpTransition.Resume(TransitionOf(snapshot))
            {
                Prior = SuspendOf(prior, snapshot.Device),
            },
            _ => null,
        };

    private static PumpTransition.Suspend SuspendOf(
        V4Models.PumpSnapshot snapshot, string? source, bool foldedAgain = false, DateTime? continuesFrom = null) =>
        new(TransitionOf(snapshot))
        {
            Key = PumpSuspensionSpanKeys.OfStatus(snapshot.Id),
            Source = source,
            ArrivedAt = snapshot.CreatedAt,
            RepeatsAState = true,
            FoldedAgain = foldedAgain,
            ContinuesFrom = continuesFrom,
        };

    /// <summary>The stored snapshots around those a fold reads.</summary>
    /// <param name="snapshots">Reads the snapshots.</param>
    /// <param name="batch">The snapshots of the batch, which <paramref name="reported"/> holds.</param>
    /// <param name="reported">The snapshots read around the batch.</param>
    /// <param name="snapshotOf">The snapshot each transition takes its time from.</param>
    /// <param name="storedBy">Given, only the snapshots stored by then are read.</param>
    private sealed class StoredStatuses(
        IPumpSnapshotRepository snapshots, IReadOnlyList<V4Models.PumpSnapshot> batch,
        ReportedSuspensions reported,
        IReadOnlyDictionary<PumpTransition, V4Models.PumpSnapshot> snapshotOf,
        DateTime? storedBy) : IPumpTransitionRecords
    {
        public IReadOnlyCollection<PumpModeSpanClock.Transition> Resumes { get; } =
            [.. reported.Snapshots.Where(p => p.Suspended == false).Select(TransitionOf), .. reported.Expiries.Select(TransitionOf)];

        public IReadOnlyCollection<DateTime> Suspends { get; } = [.. reported.Suspends().Select(p => TransitionOf(p).At)];

        public bool SuspendsPastExpiry(DateTime end) => reported.BatchSuspendsAt(end);

        /// <remarks>
        /// During a suspension a status arrives every few minutes, so the timeline does not reach the resume. It also
        /// reads when the timeline holds it: one read a batch costs less than telling that case apart. It reads nothing
        /// for a moved start, since no status's span is told as moved (<see cref="MovedAsync"/>).
        /// </remarks>
        public async Task<IReadOnlyCollection<PumpModeSpanClock.Transition>> ResumesAfterAsync(
            IReadOnlyCollection<PumpTransition> inside, IReadOnlyCollection<DateTime> movedStarts, CancellationToken ct)
        {
            var read = await snapshots.GetFirstDeliveringAfterAsync(
                [.. inside.Select(t => snapshotOf[t].Timestamp)], [.. batch.Select(p => p.Id)], storedBy, ct);
            return [.. read.Select(TransitionOf)];
        }

        /// <remarks>
        /// The snapshot after a resume is folded again as its successor, and those after that one repeat its state.
        /// </remarks>
        public Task<SuspendsInsideCuts> SuspendsInsideAsync(
            IReadOnlyCollection<PumpSuspensionCut> cuts, IReadOnlyCollection<StateSpan> startingAtACutEnd,
            IReadOnlyCollection<PumpTransition.Suspend> unheld, CancellationToken ct) =>
            Task.FromResult(SuspendsInsideCuts.None);

        /// <remarks>None: a status's span also starts later than its pump time when the pump clock is behind.</remarks>
        public Task<IReadOnlyCollection<StateSpan>> MovedAsync(IReadOnlyCollection<StateSpan> spans, CancellationToken ct) =>
            Task.FromResult<IReadOnlyCollection<StateSpan>>([]);

        /// <remarks>None: the stored status next after a late one is folded again with it.</remarks>
        public PumpModeSpanClock.Transition? StoredResumeOf(PumpTransition.Suspend suspend) => null;

        /// <remarks>
        /// None is named. The suspension a deleted span reported covers the suspended status after it: without it, that
        /// status, folded again, opens a suspension that runs past a stored resume no fold reads again.
        /// </remarks>
        public Task<IReadOnlySet<PumpTransition.Suspend>> WithDeletedSpanAsync(
            IReadOnlyCollection<PumpTransition.Suspend> suspends, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<PumpTransition.Suspend>>(new HashSet<PumpTransition.Suspend>());
    }

    /// <summary>
    /// Adds to <paramref name="spans"/> the stored pump-mode spans the already-folded guards look for that it
    /// does not hold yet: those keyed to each snapshot of <paramref name="folds"/> and to the prior of its resume, and those
    /// ending where its transition can end one. Also those ending where a span it holds starts, if that span
    /// starts no earlier than the first of those ends, and in turn those the store ended where a span read
    /// starts: a span a transition ends at its own start starts no earlier, and the store releases the chain of
    /// spans it ended back to the real one (<see cref="PumpModeSpanClock.OpenAfterRelease"/>). Also the first
    /// suspension after each suspend, and after the prior of each resume when no open span is held under that
    /// prior's key, however far past the window, where the store ends the suspension opened there
    /// (<see cref="PumpSuspensionEnds"/>).
    /// </summary>
    /// <remarks>One read for the whole chain: a read per link would cost one per stored span between the batch
    /// and the open span.</remarks>
    private async Task ReadGuardedSpansAsync(
        IReadOnlyList<PumpFold> folds, SpanState spans, CancellationToken ct)
    {
        var pumpModes = spans[StateSpanCategory.PumpMode];
        var heldKeys = pumpModes.Select(s => s.OriginalId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var keys = folds
            .SelectMany(f => f.Suspension is PumpTransition.Resume { Prior: { } prior }
                ? new[] { $"{SuspendedSpanKey}{f.Pump.Id}", $"{ModeSpanKey}{f.Pump.Id}", prior.Key }
                : [$"{SuspendedSpanKey}{f.Pump.Id}", $"{ModeSpanKey}{f.Pump.Id}"])
            .Where(key => !heldKeys.Contains(key))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var ends = folds.SelectMany(f => (f.Suspension?.Clock ?? TransitionOf(f.Pump)).Ends).ToHashSet();
        var from = ends.Min();
        ends.UnionWith(pumpModes.Select(s => s.StartTimestamp).Where(start => start >= from));
        var openKeys = pumpModes.Where(s => s.EndTimestamp is null).Select(s => s.OriginalId).ToHashSet(StringComparer.Ordinal);
        var suspends = folds.Select(f => f.Suspension switch
            {
                PumpTransition.Suspend suspend => suspend,
                PumpTransition.Resume { Prior: { } prior } when !openKeys.Contains(prior.Key) => prior,
                _ => null,
            })
            .OfType<PumpTransition.Suspend>()
            .Select(s => s.At)
            .Distinct()
            .ToList();
        await PumpSuspensionFold.ReadSpansAsync(_stateSpanService, spans, keys, [.. ends], suspends, ct);
    }

    /// <summary>
    /// Adds to <paramref name="spans"/> the suspensions around each snapshot that expired, or that may have before the
    /// batch arrived, when it holds none there: one that expired can have ended long before the batch, at an end none of
    /// the batch's transitions gives. A batch with no such snapshot reads nothing.
    /// </summary>
    /// <returns>
    /// The late reports a suspended snapshot follows, each with the expired suspension that holds the time it said so or,
    /// when none holds it, the one whose end counts it (<see cref="ReadExpiredBeforeAsync"/>).
    /// </returns>
    private async Task<List<(ReportedSuspensions.LateReport Late, StateSpan Expired)>> ReadExpiredSpansAsync(
        ReportedSuspensions reported, SpanState spans, DateTime? storedBy, CancellationToken ct)
    {
        var missing = reported.Expiries.Select(e => e.Status).Concat(reported.Late.Select(l => l.Status))
            .Select(SaidSuspendedAt)
            .Where(at => SuspensionsAt(spans, at).Count == 0)
            .ToList();
        if (missing.Count > 0)
            await ReadSpansBetweenAsync(spans, missing.Min(), missing.Max(), ct);

        var expired = new List<(ReportedSuspensions.LateReport Late, StateSpan Expired)>();
        foreach (var late in reported.Late.Where(l => l.Next.Suspended == true))
        {
            var around = SuspensionsAt(spans, SaidSuspendedAt(late.Status));
            var span = around.Count > 0
                ? around.Where(s => s.EndedByExpiry()).MaxBy(s => s.EndTimestamp)
                : await ReadExpiredBeforeAsync(late.Status, reported.RunOf(late).Last().Timestamp, spans, storedBy, ct);
            if (span is not null)
                expired.Add((late, span));
        }

        return expired;
    }

    private async Task ReadSpansBetweenAsync(SpanState spans, DateTime from, DateTime through, CancellationToken ct)
    {
        var pumpModes = spans[StateSpanCategory.PumpMode];
        var held = pumpModes.Select(s => s.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var read = await _stateSpanService.GetStateSpansAroundAsync(StateSpanCategory.PumpMode, from, through, [], 0, ct);
        pumpModes.AddRange(read.Where(s => s.Id is not { } id || !held.Contains(id)));
    }

    private static List<StateSpan> SuspensionsAt(SpanState spans, DateTime at) =>
        [.. spans[StateSpanCategory.PumpMode].Where(s => PumpModeLines.IsSuspension(s.State)
            && s.StartTimestamp <= at && !(s.EndTimestamp < at) && s.EndTimestamp != s.StartTimestamp)];

    /// <summary>
    /// The expired suspension that ended before <paramref name="suspended"/> said so, and counts it all the same: a
    /// snapshot sent after that one, by <paramref name="through"/>, gave the end by a pump clock that is behind. None when
    /// another suspension started since, or a snapshot said in between that the pump delivers.
    /// </summary>
    private async Task<StateSpan?> ReadExpiredBeforeAsync(
        V4Models.PumpSnapshot suspended, DateTime through, SpanState spans, DateTime? storedBy, CancellationToken ct)
    {
        var at = SaidSuspendedAt(suspended);
        var ends = new HashSet<DateTime>();
        await foreach (var snapshot in SentAfterAsync(suspended, through, storedBy, ct))
        {
            if (snapshot.Suspended != true && TransitionOf(snapshot).At is var end && end < at)
                ends.Add(end);
        }

        if (ends.Count == 0)
            return null;

        await ReadSpansBetweenAsync(spans, ends.Min(), at, ct);
        var last = spans[StateSpanCategory.PumpMode]
            .Where(s => PumpModeLines.IsSuspension(s.State) && s.StartTimestamp <= at && s.EndTimestamp != s.StartTimestamp)
            .MaxBy(s => s.StartTimestamp);
        if (last?.EndTimestamp is not { } expiredAt || !last.EndedByExpiry() || !ends.Contains(expiredAt))
            return null;
        var delivering = await _pumpRepo.GetFirstDeliveringAfterAsync([expiredAt], [], storedBy, ct);
        return delivering.Any(p => p.Timestamp < suspended.Timestamp) ? null : last;
    }

    /// <summary>
    /// <paramref name="folds"/>, where a resume stored before the suspended snapshot it follows has no prior when the end
    /// of an expired suspension counts that snapshot (<see cref="ReadExpiredBeforeAsync"/>): that one then says nothing of
    /// the time up to the resume, as one dated in the suspension does not.
    /// </summary>
    private async Task<List<PumpFold>> WithoutCountedPriorsAsync(
        List<PumpFold> folds, ReportedSuspensions reported, SpanState spans, DateTime? storedBy, CancellationToken ct)
    {
        var opening = folds.Where(f => f.Suspension is PumpTransition.Suspend).Select(f => f.Pump.Id).ToHashSet();
        var kept = new List<PumpFold>(folds.Count);
        foreach (var fold in folds)
        {
            var counted = fold.Suspension is PumpTransition.Resume { Prior: { } prior } resume
                && prior.Clock.ArrivedAt > resume.Clock.ArrivedAt
                && reported.SuspendedBefore(fold.Pump.Timestamp) is { } suspended
                && !opening.Contains(suspended.Id)
                && SuspensionsAt(spans, SaidSuspendedAt(suspended)).Count == 0
                && await ReadExpiredBeforeAsync(suspended, fold.Pump.Timestamp, spans, storedBy, ct) is not null;
            kept.Add(counted ? fold with { Suspension = new PumpTransition.Resume(fold.Suspension!.Clock) } : fold);
        }

        return kept;
    }

    /// <summary>
    /// The first snapshot of each run of the batch (<see cref="ReportedSuspensions.RunOf"/>) that says one of
    /// <paramref name="expired"/> went on (<see cref="PumpTransition.Suspend.ContinuesFrom"/>), with the
    /// end that one has: only where one of the run says suspended at that end or after it, since the others say nothing of
    /// the time past it, and that end does not count it already (<see cref="CountsAsync"/>).
    /// </summary>
    private async Task<List<(V4Models.PumpSnapshot Suspend, DateTime From)>> ContinuationsAsync(
        ReportedSuspensions reported, List<(ReportedSuspensions.LateReport Late, StateSpan Expired)> expired,
        Func<StateSpan, PumpModeSpanClock.Transition?> openerOf, DateTime? storedBy, CancellationToken ct)
    {
        var continuations = new List<(V4Models.PumpSnapshot Suspend, DateTime From)>();
        foreach (var (late, span) in expired)
        {
            if (span.EndTimestamp is not { } end
                || reported.RunOf(late).LastOrDefault(p => SaidSuspendedAt(p) >= end) is not { } newest
                || reported.Expiries.Any(e => e.Status.Id == newest.Id && TransitionOf(e).Ended(span, openerOf(span)))
                || await CountsAsync(end, newest, storedBy, ct))
                continue;
            continuations.Add((late.Next, end));
        }

        return continuations;
    }

    /// <summary>
    /// Whether <paramref name="end"/>, where a suspension expired, counts <paramref name="suspended"/>: a snapshot sent
    /// after that one gave it. The pump clock of that snapshot can be behind, so the end can be before a status it counts.
    /// </summary>
    private async Task<bool> CountsAsync(
        DateTime end, V4Models.PumpSnapshot suspended, DateTime? storedBy, CancellationToken ct)
    {
        await foreach (var snapshot in SentAfterAsync(suspended, suspended.Timestamp + PumpSuspensionFold.Expiry, storedBy, ct))
        {
            if (TransitionOf(snapshot).At == end || (snapshot.Suspended == true && SaidSuspendedAt(snapshot) == end))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The stored snapshots sent after <paramref name="snapshot"/>, through <paramref name="through"/>, oldest first, read
    /// a page at a time.
    /// </summary>
    private async IAsyncEnumerable<V4Models.PumpSnapshot> SentAfterAsync(
        V4Models.PumpSnapshot snapshot, DateTime through, DateTime? storedBy, [EnumeratorCancellation] CancellationToken ct)
    {
        var after = (At: snapshot.Timestamp, snapshot.Id);
        while (true)
        {
            var page = await _pumpRepo.GetPageAfterAsync(after, through, SnapshotsPage, storedBy, ct);
            foreach (var sent in page.Where(p => p.Timestamp > snapshot.Timestamp))
                yield return sent;
            if (page.Count < SnapshotsPage)
                yield break;
            after = (page[^1].Timestamp, page[^1].Id);
        }
    }

    /// <summary>
    /// The transition of the snapshot that opened a pump-mode span, for the spans <paramref name="spans"/> holds
    /// and those the batch opens, whose snapshots are in <paramref name="timeline"/>. <see cref="PumpModeSpanClock"/>
    /// orders it against each transition. A span another source wrote has none.
    /// </summary>
    private async Task<Func<StateSpan, PumpModeSpanClock.Transition?>> OpenersAsync(
        SpanState spans, IReadOnlyList<V4Models.PumpSnapshot> timeline, CancellationToken ct)
    {
        var openers = timeline.DistinctBy(p => p.Id).ToDictionary(p => p.Id);
        var missing = spans[StateSpanCategory.PumpMode].Select(OpenerId).OfType<Guid>()
            .Where(id => !openers.ContainsKey(id)).Distinct().ToList();
        if (missing.Count > 0)
        {
            foreach (var opener in await _pumpRepo.GetByIdsAsync(missing, ct))
                openers[opener.Id] = opener;
        }

        return span => OpenerId(span) is { } id && openers.TryGetValue(id, out var opener) ? TransitionOf(opener) : null;
    }

    private const string SuspendedSpanKey = PumpSuspensionSpanKeys.StatusPrefix;
    private const string ModeSpanKey = PumpModeSpanKeys.Prefix;

    /// <summary>The id of the snapshot whose transition opened <paramref name="span"/>, read off its key.</summary>
    private static Guid? OpenerId(StateSpan span)
    {
        var key = span.OriginalId;
        var id = key?.StartsWith(SuspendedSpanKey, StringComparison.Ordinal) == true ? key[SuspendedSpanKey.Length..]
            : key?.StartsWith(ModeSpanKey, StringComparison.Ordinal) == true ? key[ModeSpanKey.Length..]
            : null;
        return Guid.TryParse(id, out var opener) ? opener : null;
    }

    /// <summary>
    /// Maintains <see cref="StateSpanCategory.PumpMode"/> / <see cref="PumpModeState.Automatic"/> vs
    /// <see cref="PumpModeState.Manual"/> spans on a closed-loop mode transition.
    /// </summary>
    /// <remarks>
    /// <para>No-op unless the snapshot carries a <see cref="V4Models.PumpSnapshot.PumpMode"/> signal —
    /// only connectors that observe the pump's algorithm state (currently CareLink) populate it, so
    /// every other source leaves it null and emits no spans.</para>
    /// <para>On a change (or first observation), closes every open span of another mode on the new mode's
    /// line (<see cref="PumpModeLines"/>), whichever writer opened it, and opens one for the new mode.
    /// Steady-state (equal modes) is a no-op, so the open span spans the whole period rather than
    /// fragmenting per snapshot. An older transition opens nothing inside a span of another mode on its line
    /// that a newer one opened, open or ended.</para>
    /// <para>Independent of <see cref="PumpSuspensionFold"/>: a suspension is on a line of its own, so an
    /// Automatic/Manual span and a Suspended span may legitimately overlap.</para>
    /// <para>Idempotency: the open span carries a deterministic
    /// <c>OriginalId = "pump-mode:{snapshotId}"</c>, and the open-span guard prevents duplicates when
    /// the same device status is re-decomposed.</para>
    /// <para>A span that starts after the transition is judged by <see cref="PumpModeSpanClock"/>.</para>
    /// </remarks>
    /// <returns>The spans the transition opened or changed.</returns>
    private static List<StateSpan> FoldPumpMode(
        V4Models.PumpSnapshot snapshot, V4Models.PumpSnapshot? prior, SpanState spans,
        Func<StateSpan, PumpModeSpanClock.Transition?> openerOf)
    {
        if (ParsePumpMode(snapshot.PumpMode) is not { } mode || ParsePumpMode(prior?.PumpMode) == mode)
            return [];

        var transition = TransitionOf(snapshot);
        var state = mode.ToString();
        bool LineMate(string? other) => PumpModeLines.ModeOf(other) != mode && PumpModeLines.OnOneLine(other, state);
        var pumpModes = spans[StateSpanCategory.PumpMode];

        // A span already keyed to this snapshot was opened by it; upserting it again would reopen it.
        var key = $"{ModeSpanKey}{snapshot.Id}";
        var folded = pumpModes.Any(s => s.OriginalId == key);

        // One read of the line: a span of this mode ended at its own start releases the line-mates it ended,
        // which this transition then ends like any other.
        DateTime? EndOf(StateSpan s) =>
            LineMate(s.State) ? PumpModeSpanClock.EndAt(s, transition, openerOf(s))
            : folded ? null
            : PumpModeSpanClock.OvertakenEnd(s, transition, openerOf(s));
        var line = PumpModeSpanClock.OpenAfterRelease(pumpModes, s => PumpModeLines.OnOneLine(s, state), EndOf);
        var touched = End(line, EndOf, spans);
        if (folded || pumpModes.Any(s => PumpModeLines.ModeOf(s.State) == mode && s.EndTimestamp == null))
            return touched;

        // The store ends a span where the next of its line starts, so this span would end a newer mode. One a
        // later transition ended after this span would start still overlaps it, so a fold run again skips too.
        var opensAt = PumpModeSpanClock.OpensAt(transition, state, pumpModes, openerOf);
        if (pumpModes.Any(s => LineMate(s.State) && PumpModeSpanClock.Inside(s, opensAt, transition, openerOf(s))))
            return touched;

        var opened = PumpModeSpan(state, opensAt, snapshot.Device, key, snapshot.CreatedAt);
        spans.Open(opened);
        touched.Add(opened);
        return touched;
    }

    /// <summary>
    /// Ends each of <paramref name="open"/> that <paramref name="endOf"/> gives an end, and returns those.
    /// </summary>
    private static List<StateSpan> End(List<StateSpan> open, Func<StateSpan, DateTime?> endOf, SpanState spans)
    {
        var ended = new List<StateSpan>();
        foreach (var span in open)
        {
            if (endOf(span) is not { } end)
                continue;
            span.EndTimestamp = end;
            spans.Change(span);
            ended.Add(span);
        }

        return ended;
    }

    /// <summary>
    /// A snapshot's transition: the pump's own clock, else the ingestion timestamp, judged against when the
    /// server stored the snapshot. The ingestion timestamp is the time the source dated the status, which
    /// orders it.
    /// </summary>
    private static PumpModeSpanClock.Transition TransitionOf(V4Models.PumpSnapshot snapshot) =>
        new(ParseTimestampToDateTime(snapshot.Clock) ?? snapshot.Timestamp, snapshot.CreatedAt, snapshot.Timestamp);

    /// <summary>The end of a suspension that expired.</summary>
    private static PumpModeSpanClock.Transition TransitionOf(ReportedSuspensions.Expiry expiry) =>
        TransitionOf(expiry.First) with { SuspendedAt = SaidSuspendedAt(expiry.Status) };

    /// <summary>
    /// When <paramref name="status"/> said that the pump is suspended. A pump clock that ran ahead does not put it later
    /// than it was sent.
    /// </summary>
    private static DateTime SaidSuspendedAt(V4Models.PumpSnapshot status)
    {
        var suspended = TransitionOf(status);
        return TimeBounds.Earlier(suspended.At, suspended.SentAt ?? suspended.At);
    }

    /// <summary>
    /// A pump-mode span whose arrival, until it is stored, is <paramref name="arrivedAt"/>: when the snapshot
    /// that opens it was stored (<see cref="PumpModeSpanClock"/>).
    /// </summary>
    private static StateSpan PumpModeSpan(
        string state, DateTime start, string? source, string originalId, DateTime arrivedAt) => new()
    {
        Category = StateSpanCategory.PumpMode,
        State = state,
        StartTimestamp = start,
        EndTimestamp = null,
        Source = source,
        OriginalId = originalId,
        CreatedAt = arrivedAt,
    };

    #endregion

    #region Mapping Helpers

    /// <summary>
    /// An OpenAPS/AAPS/Trio payload wins over a Loop one; <see langword="null"/> when the device
    /// status carries neither.
    /// </summary>
    internal V4Models.ApsSnapshot? MapToApsSnapshot(
        DeviceStatus ds, string? legacyId, string? source, Guid? correlationId)
    {
        if (ds.OpenAps != null)
            return MapToApsSnapshotFromOpenAps(ds, legacyId, source, correlationId);

        return ds.Loop != null ? MapToApsSnapshotFromLoop(ds, legacyId, source, correlationId) : null;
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
            TargetBg = command?.TargetBG,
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
        snapshot.OverrideJson = ds.Override is null ? null : JsonSerializer.Serialize(ds.Override, JsonOptions);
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
            Clock = ds.Pump.Clock,
            Iob = ds.Pump.Iob?.Iob,
            BolusIob = ds.Pump.Iob?.BolusIob,
            AdditionalProperties = UploadedExtras.OfPump(ds.Pump),
        };
    }

    /// <remarks>
    /// The battery is <c>uploader.battery</c> when the status sends one, else the flattened <c>uploaderBattery</c>,
    /// so a V3 edit of <c>uploader.battery</c> takes effect.
    /// </remarks>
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
            Battery = ds.Uploader?.Battery ?? ds.UploaderBattery,
            BatteryVoltage = ds.Uploader?.BatteryVoltage,
            IsCharging = ds.IsCharging ?? ds.Uploader?.IsCharging,
            Temperature = ds.Uploader?.Temperature,
            Type = ds.Uploader?.Type,
            HasUploaderBlock = ds.HasUploaderKey,
            AdditionalProperties = UploadedExtras.OfUploader(ds.Uploader),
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
        if (ds.Mills > 0)
            return ds.Mills.ToUtcDateTime();

        if (ParseTimestampToDateTime(ds.OpenAps?.Iob?.Time) is { } iobTime)
            return iobTime;

        var command = ds.OpenAps is null ? null : ApsStoredColumns.FreshestCommand(ds.OpenAps);
        if (ParseTimestampToDateTime(command?.Timestamp) is { } commandTime)
            return commandTime;

        if (ParseTimestampToDateTime(ds.Loop?.Timestamp) is { } loopTime)
            return loopTime;

        if (ParseTimestampToDateTime(ds.Pump?.Clock) is { } pumpTime)
            return pumpTime;

        if (ParseTimestampToDateTime(ds.CreatedAt) is { } createdTime)
            return createdTime;

        // predicted.startDate is the latest reading's time, not the cycle's
        if (ParseTimestampToDateTime(ds.Loop?.Predicted?.StartDate) is { } predictedTime)
            return predictedTime;

        return RecordTime.AtMillisecond(_time.GetUtcNow().UtcDateTime);
    }

    /// <summary>
    /// An uploaded time as the store keeps a record time, so a fold compares it exactly with the spans it
    /// reads back.
    /// </summary>
    private static DateTime? ParseTimestampToDateTime(string? timestamp) =>
        UploaderTimestamp.ParseUtcDateTime(timestamp) is { } parsed ? RecordTime.AtMillisecond(parsed) : null;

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
    public async Task<int> DeleteStoredAsync(string storedId, WriteOrigin origin, CancellationToken ct = default)
    {
        if (await LoadStoredGroupAsync(storedId, ct) is not { } group)
            return 0;

        var deleted = 0;
        if (group.Aps?.LegacyId == group.LegacyId || group.Pump?.LegacyId == group.LegacyId
            || group.Uploader?.LegacyId == group.LegacyId)
        {
            deleted += await _apsRepo.DeleteByLegacyIdAsync(group.LegacyId, origin, ct);
            deleted += await _pumpRepo.DeleteByLegacyIdAsync(group.LegacyId, origin, ct);
            deleted += await _uploaderRepo.DeleteByLegacyIdAsync(group.LegacyId, origin, ct);
        }

        deleted += await DeleteUnkeyedAsync(_apsRepo, group.Aps, group.LegacyId, origin, ct);
        deleted += await DeleteUnkeyedAsync(_pumpRepo, group.Pump, group.LegacyId, origin, ct);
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
