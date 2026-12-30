using System.Collections.Frozen;
using System.Text.Json;
using Nocturne.API.Configuration;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Platform;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.DeviceStatuses;

/// <summary>
/// Reassembles legacy <see cref="DeviceStatus"/> documents from the V4 snapshot tables
/// (APS, pump, uploader, state-span overrides, and extras). This is the read-side complement
/// to <see cref="V4.DeviceStatusDecomposer"/>, which breaks them apart on write.
/// </summary>
/// <remarks>
/// Which rows make up one status, and which of them places it, is
/// <see cref="IDeviceStatusGroupRepository"/>'s rule; every list, count and history read here goes
/// through it.
/// </remarks>
/// <seealso cref="V4.DeviceStatusDecomposer"/>
/// <seealso cref="DeviceStatus"/>
internal class DeviceStatusProjectionService : IDeviceStatusStore
{
    private readonly IDeviceStatusGroupRepository _groupRepo;
    private readonly IApsSnapshotRepository _apsRepo;
    private readonly IPumpSnapshotRepository _pumpRepo;
    private readonly IUploaderSnapshotRepository _uploaderRepo;
    private readonly IStateSpanRepository _stateSpanRepo;
    private readonly IDeviceStatusExtrasRepository _extrasRepo;
    private readonly TimeProvider _time;
    private readonly ILogger<DeviceStatusProjectionService> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly FrozenSet<string> TypedPropertyNames = NightscoutJsonOptions
        .Create()
        .GetTypeInfo(typeof(DeviceStatus))
        .Properties
        .Select(property => property.Name)
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public DeviceStatusProjectionService(
        IDeviceStatusGroupRepository groupRepo,
        IApsSnapshotRepository apsRepo,
        IPumpSnapshotRepository pumpRepo,
        IUploaderSnapshotRepository uploaderRepo,
        IStateSpanRepository stateSpanRepo,
        IDeviceStatusExtrasRepository extrasRepo,
        TimeProvider timeProvider,
        ILogger<DeviceStatusProjectionService> logger)
    {
        _groupRepo = groupRepo;
        _apsRepo = apsRepo;
        _pumpRepo = pumpRepo;
        _uploaderRepo = uploaderRepo;
        _stateSpanRepo = stateSpanRepo;
        _extrasRepo = extrasRepo;
        _time = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Most statuses projected into memory for one find whose conditions only the projected document
    /// can answer: the merged-read budget <see cref="LegacyReadLimits.MaxMergedCount"/> documents.
    /// </summary>
    internal int MaxFilterFetch { get; set; } = LegacyReadLimits.MaxMergedCount;

    /// <summary>The statuses one page of a count whose conditions only the projected document can answer reads.</summary>
    internal int CountPageSize { get; set; } = FindFilteredFetch.CountPageSize;

    private async Task<IReadOnlyList<DeviceStatus>> GetModifiedAfterAsync(
        FindQuery find, int count, int skip, long after, ReadSortField sort, bool descending, CancellationToken ct)
    {
        var live = await ModifiedSearch.CollectAsync(
            async (cursor, limit, token) =>
            {
                var page = (await GetModifiedSinceAsync(cursor, limit, token)).ToList();
                return new ModifiedSearch.Page<DeviceStatus>(page, page.Count == 0 ? null : page[^1].SrvModified, page.Count < limit);
            },
            status => status.IsValid == false || !find.Matches(status),
            status => status.Id,
            after,
            ModifiedSearch.ArrivesInOrder(sort, descending) ? (long)count + skip : null,
            ModifiedSearch.MaxRead,
            ct);

        Func<DeviceStatus, long> key = sort == ReadSortField.SrvModified
            ? status => status.SrvModified ?? status.Mills
            : status => status.Mills;

        return (descending ? live.OrderByDescending(key) : live.OrderBy(key)).Skip(skip).Take(count).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DeviceStatus>> GetMatchingAsync(
        FindQuery find, int count, int skip, CancellationToken ct,
        bool descending = true, ReadSortField sort = ReadSortField.Time)
    {
        find = find.WithStoredDevice();
        if (ModifiedSearch.CursorFor(find, sort, descending) is { } after)
            return await GetModifiedAfterAsync(find, count, skip, after, sort, descending, ct);

        if (!find.TryGetTimeWindow(out var from, out var to, UpperBoundPadding))
            return [];

        if (FindById.NamedIds(find) is { } ids)
        {
            var named = await FindById.ResolveAsync(find, ids, GetByIdAsync, status => status.Id, ct);
            return (descending ? named.OrderByDescending(status => status.Mills) : named.OrderBy(status => status.Mills))
                .Skip(skip).Take(count).ToList();
        }

        var device = StoreDevice(find);
        if (!HasResidual(find, device))
        {
            var page = await _groupRepo.GetAsync(from, to, device, count, skip, descending, ct);
            return (await ProjectAsync(page, ct)).Until(ct).Where(find.Matches).ToList();
        }

        var (matching, truncated) = await FindFilteredFetch.MatchAsync<DeviceStatus>(
            async (limit, offset) => await ReadWindowAsync(from, to, device, limit, offset, descending, find.ReadsDeleted, ct),
            find.Matches, status => status.Id, (long)count + skip, MaxFilterFetch, ct);

        if (truncated)
            _logger.LogWarning(
                "Find-filtered device status query hit the {MaxFetch}-row window; older matches are not returned",
                MaxFilterFetch);

        if (find.HasAbandonedRegex)
            _logger.LogWarning("A find $regex ran out of its time budget; device status matches may be incomplete");

        return matching.Skip(skip).Take(count).ToList();
    }

    /// <summary>
    /// The statuses of one window. With <paramref name="includeDeleted"/> it reads the statuses stored
    /// deleted as well, each served with <c>isValid: false</c> (<see cref="FindQuery.ReadsDeleted"/>).
    /// </summary>
    private async Task<IReadOnlyList<DeviceStatus>> ReadWindowAsync(
        DateTime? from, DateTime? to, string? device, int limit, int offset, bool descending, bool includeDeleted,
        CancellationToken ct) =>
        includeDeleted
            ? await ProjectAsync(await _groupRepo.GetIncludingDeletedAsync(from, to, device, limit, offset, descending, ct), ct)
            : await ProjectAsync(await _groupRepo.GetAsync(from, to, device, limit, offset, descending, ct), ct);

    /// <inheritdoc />
    public async Task<long> CountMatchingAsync(FindQuery find, CancellationToken ct)
    {
        find = find.WithStoredDevice();
        if (!find.TryGetTimeWindow(out var from, out var to, UpperBoundPadding))
            return 0;

        var device = StoreDevice(find);
        if (FindById.NamedIds(find) is not null)
            return (await GetMatchingAsync(find, int.MaxValue, 0, ct)).Count;

        if (!HasResidual(find, device))
            return await _groupRepo.CountAsync(from, to, device, ct);

        var count = await FindFilteredFetch.CountAsync(
            (bound, limit) => ReadWindowAsync(from, bound, device, limit, 0, descending: true, find.ReadsDeleted, ct),
            status => status.Mills, find.Matches, to, CountPageSize);

        if (find.HasAbandonedRegex)
            _logger.LogWarning("A find $regex ran out of its time budget; the device status count may be too low");

        return count;
    }

    /// <summary>
    /// The device equality the store applies. Only a condition named <c>device</c> exactly is one, as
    /// MongoDB field names are case-sensitive. An empty one is left to the projected document, where a
    /// status stored without a device reads as an empty one.
    /// </summary>
    private static string? StoreDevice(FindQuery find) =>
        find.GetPushableEquality("device", StringComparison.Ordinal) is { Length: > 0 } device ? device : null;

    private static bool HasResidual(FindQuery find, string? storeDevice) =>
        find.HasFieldFiltersExcept(storeDevice is null ? null : "device", StringComparison.Ordinal);

    /// <summary>Carries the upper end as <see cref="FindFilteredFetch.LastInstantOf"/> does.</summary>
    private static readonly TimeSpan UpperBoundPadding = FindFilteredFetch.MillisecondRest;

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredTombstone>> GetTombstonesAsync(string id, CancellationToken ct) =>
    [
        .. await _apsRepo.GetTombstonesAsync(id, ct),
        .. await _pumpRepo.GetTombstonesAsync(id, ct),
        .. await _uploaderRepo.GetTombstonesAsync(id, ct),
        .. await _extrasRepo.GetTombstonesAsync(id, ct),
    ];

    /// <inheritdoc />
    public Task<DeviceStatus?> GetByIdAsync(string id, CancellationToken ct) =>
        GetByKeysAsync(LegacyRecordKey.For(id), ct);

    /// <inheritdoc />
    public Task<DeviceStatus?> GetByUploadedIdAsync(string id, CancellationToken ct) =>
        GetByKeysAsync(LegacyRecordKey.For(id).Where(key => key is not LegacyRecordKey.LegacyIdHash), ct);

    private async Task<DeviceStatus?> GetByKeysAsync(IEnumerable<LegacyRecordKey> keys, CancellationToken ct)
    {
        ApsSnapshot? aps = null;
        PumpSnapshot? pump = null;
        UploaderSnapshot? uploader = null;
        DeviceStatusExtras? extras = null;

        foreach (var key in keys)
        {
            aps = await key.FindInAsync(_apsRepo, ct);
            if (aps == null)
                pump = await key.FindInAsync(_pumpRepo, ct);
            if (aps == null && pump == null)
                uploader = await key.FindInAsync(_uploaderRepo, ct);
            if (aps == null && pump == null && uploader == null)
                extras = key switch
                {
                    LegacyRecordKey.RecordId k => await _extrasRepo.GetByIdAsync(k.Id, ct),
                    LegacyRecordKey.RecordIdPrefix k => await _extrasRepo.GetByGuidRangeAsync(k.Low, k.High, ct),
                    // An ObjectId is asked for by the prefix that follows.
                    LegacyRecordKey.LegacyId k when !MongoObjectId.IsObjectId(k.Id)
                        && MongoObjectId.TryGetUploadedIdRange(k.Id, out var low, out var high) =>
                        await _extrasRepo.GetByGuidRangeAsync(low, high, ct),
                    _ => null,
                };
            if (aps != null || pump != null || uploader != null || extras != null)
                break;
        }

        if (aps == null && pump == null && uploader == null && extras == null)
            return null;

        // Load correlated records if we found an anchor
        var correlationId = aps?.CorrelationId ?? pump?.CorrelationId ?? uploader?.CorrelationId ?? extras?.CorrelationId;

        if (correlationId.HasValue)
        {
            var correlationIds = new[] { correlationId.Value };

            if (aps == null)
            {
                var apsRecords = await _apsRepo.GetByCorrelationIdsAsync(correlationIds, ct);
                aps = apsRecords.FirstOrDefault();
            }
            if (pump == null)
            {
                var pumpRecords = await _pumpRepo.GetByCorrelationIdsAsync(correlationIds, ct);
                pump = pumpRecords.FirstOrDefault();
            }
            if (uploader == null)
            {
                var uploaderRecords = await _uploaderRepo.GetByCorrelationIdsAsync(correlationIds, ct);
                uploader = uploaderRecords.FirstOrDefault();
            }

            extras ??= (await _extrasRepo.GetByCorrelationIdsAsync(correlationIds, ct)).FirstOrDefault();
            var timestamp = aps?.Timestamp ?? pump?.Timestamp ?? uploader?.Timestamp ?? extras?.Timestamp ?? _time.GetUtcNow().UtcDateTime;
            var overrides = await _stateSpanRepo.GetByCategory(
                StateSpanCategory.Override,
                from: timestamp.AddMinutes(-1),
                to: timestamp.AddMinutes(1),
                cancellationToken: ct);
            var overrideSpan = FindOverrideForTimestamp(
                overrides.ToList(), timestamp, aps?.Device ?? pump?.Device ?? uploader?.Device);

            return ProjectFromSnapshots(aps, pump, uploader, overrideSpan, extras, _logger);
        }

        return ProjectFromSnapshots(aps, pump, uploader, null, null, _logger);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<DeviceStatus>> GetModifiedSinceAsync(
        long lastModified, int limit, CancellationToken ct)
    {
        var page = await _groupRepo.GetModifiedSinceAsync(lastModified, limit, ct);
        return await ProjectAsync(page, ct);
    }

    /// <summary>Projects each status as the overload over groups does, a deleted one served with <c>isValid: false</c>.</summary>
    private async Task<List<DeviceStatus>> ProjectAsync(
        IReadOnlyList<HistoryRecord<DeviceStatusGroup>> rows, CancellationToken ct)
    {
        var statuses = await ProjectAsync(rows.Select(r => r.Record).ToList(), ct);
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Deleted)
                statuses[i].IsValid = false;
        }

        return statuses;
    }

    /// <summary>
    /// Projects each group, giving a status with an APS snapshot the override active at its time.
    /// <c>srvModified</c> is the group's <see cref="DeviceStatusGroup.ModifiedAt"/>, the stamp the
    /// history pages on, so a client's cursor never passes a status it has not seen.
    /// </summary>
    private async Task<List<DeviceStatus>> ProjectAsync(IReadOnlyList<DeviceStatusGroup> groups, CancellationToken ct)
    {
        var overrides = await LoadOverridesForSnapshots(groups.Select(g => g.Aps).OfType<ApsSnapshot>().ToList(), ct);

        return groups
            .Select(g =>
            {
                var status = ProjectFromSnapshots(
                    g.Aps,
                    g.Pump,
                    g.Uploader,
                    g.Aps is { } aps ? FindOverrideForTimestamp(overrides, aps.Timestamp, aps.Device) : null,
                    g.Extras,
                    _logger);
                status.SrvModified = g.ModifiedAt.ToMills();
                return status;
            })
            .ToList();
    }

    #region Projection Logic

    /// <summary>
    /// Projects V4 snapshots into a legacy <see cref="DeviceStatus"/> document, identified by the first
    /// of <paramref name="aps"/>, <paramref name="pump"/>, <paramref name="uploader"/> and
    /// <paramref name="extras"/> present. At least one must be. Its <c>srvModified</c> is the newest change to
    /// any of them, as a group's <see cref="DeviceStatusGroup.ModifiedAt"/> is.
    /// </summary>
    internal static DeviceStatus ProjectFromSnapshots(
        ApsSnapshot? aps,
        PumpSnapshot? pump,
        UploaderSnapshot? uploader,
        StateSpan? overrideSpan,
        DeviceStatusExtras? extras,
        ILogger? logger = null)
    {
        var anchor = (IV4Record?)aps ?? (IV4Record?)pump ?? uploader;
        var ds = anchor is not null
            ? NewStatus(anchor.Id, anchor.LegacyId ?? anchor.Id.ToString(), anchor.Timestamp, anchor.CreatedAt,
                anchor.UtcOffset, anchor.Device)
            : extras is not null
                ? NewStatus(extras.Id, extras.Id.ToString(), extras.Timestamp, extras.CreatedAt,
                    extras.UtcOffset, extras.Device)
                : throw new ArgumentException("At least one snapshot must be non-null");

        ds.SrvModified = new[] { aps?.ModifiedAt, pump?.ModifiedAt, uploader?.ModifiedAt, extras?.ModifiedAt }.Max()!.Value.ToMills();

        // Project APS data
        if (aps != null)
        {
            if (aps.AidAlgorithm == AidAlgorithm.Loop)
            {
                ProjectLoopData(ds, aps, logger);
            }
            else
            {
                ProjectOpenApsData(ds, aps, logger);
            }

            if (!string.IsNullOrEmpty(aps.OverrideJson))
                ds.Override = DeserializeOrNull<OverrideStatus>(aps.OverrideJson, logger);
        }

        // Project pump data
        if (pump != null)
        {
            ProjectPumpData(ds, pump);
        }

        // Project uploader data
        if (uploader != null)
        {
            ProjectUploaderData(ds, uploader);
        }

        // A status stored before its override object was kept has only the span to rebuild it from.
        if (ds.Override is null && overrideSpan != null)
        {
            ProjectOverrideData(ds, overrideSpan);
        }

        // Splat extras onto the document
        if (extras?.Extras is { Count: > 0 })
        {
            SplatExtras(ds, extras.Extras, logger);
        }

        return ds;
    }

    private static DeviceStatus NewStatus(
        Guid anchorId, string id, DateTime timestamp, DateTime createdAt, int? utcOffset, string? device)
    {
        var mills = timestamp.ToMills();
        return new DeviceStatus
        {
            Id = id,
            AnchorId = anchorId,
            Mills = mills,
            Date = mills,
            SrvCreated = createdAt.ToMills(),
            // Nightscout clients place a status on the timeline by created_at, so it is the event
            // time; the server clock is srvCreated.
            CreatedAt = IsoTimestamp.Format(timestamp),
            UtcOffset = utcOffset,
            Device = device ?? string.Empty,
        };
    }

    private static void ProjectLoopData(DeviceStatus ds, ApsSnapshot aps, ILogger? logger = null)
    {
        if (!string.IsNullOrEmpty(aps.LoopJson))
        {
            ds.Loop = ApsSnapshotCurves.RestoreLoop(
                JsonSerializer.Deserialize<LoopStatus>(aps.LoopJson, JsonOptions), aps);
        }
        else
        {
            // LoopJson should always be present for Loop records; falling back to partial
            // reconstruction from structured fields indicates unexpected data.
            logger?.LogWarning(
                "APS snapshot {Id} has AidAlgorithm=Loop but no LoopJson; reconstructing from structured fields",
                aps.Id);

            ds.Loop = new LoopStatus
            {
                Iob = aps.Iob.HasValue ? new LoopIob { Iob = aps.Iob, BasalIob = aps.BasalIob } : null,
                Cob = aps.Cob.HasValue ? new LoopCob { Cob = aps.Cob } : null,
                RecommendedBolus = aps.RecommendedBolus,
            };
        }
    }

    private static void ProjectOpenApsData(DeviceStatus ds, ApsSnapshot aps, ILogger? logger = null)
    {
        ds.OpenAps = new OpenApsStatus
        {
            Suggested = DeserializeOrNull<OpenApsSuggested>(ApsSnapshotCurves.RestoreCommand(aps.SuggestedJson, aps), logger),
            Enacted = DeserializeOrNull<OpenApsEnacted>(ApsSnapshotCurves.RestoreCommand(aps.EnactedJson, aps), logger),
            Version = aps.AidVersion,
        };

        // Reconstruct IOB sub-object from structured fields
        if (aps.Iob.HasValue || aps.BasalIob.HasValue || aps.BolusIob.HasValue)
        {
            ds.OpenAps.Iob = new OpenApsIobData
            {
                Iob = aps.Iob,
                BasalIob = aps.BasalIob,
                BolusIob = aps.BolusIob,
            };
        }

        // COB on the OpenAps status level
        ds.OpenAps.Cob = aps.Cob;
        UploadedExtras.RestoreOpenAps(ds.OpenAps, aps.AdditionalProperties);
    }

    private static void ProjectPumpData(DeviceStatus ds, PumpSnapshot pump)
    {
        ds.Pump = new PumpStatus
        {
            Manufacturer = pump.Manufacturer,
            Model = pump.Model,
            Reservoir = pump.Reservoir,
            ReservoirDisplayOverride = pump.ReservoirDisplay,
            Clock = pump.Clock,
            PumpMode = pump.PumpMode,
            Battery = (pump.BatteryPercent.HasValue || pump.BatteryVoltage.HasValue)
                ? new PumpBattery { Percent = pump.BatteryPercent, Voltage = pump.BatteryVoltage }
                : null,
            Status = (pump.PumpStatus != null || pump.Bolusing.HasValue || pump.Suspended.HasValue)
                ? new PumpStatusDetails { Status = pump.PumpStatus, Bolusing = pump.Bolusing, Suspended = pump.Suspended }
                : null,
            Iob = (pump.Iob.HasValue || pump.BolusIob.HasValue)
                ? new PumpIob { Iob = pump.Iob, BolusIob = pump.BolusIob }
                : null,
        };
        UploadedExtras.RestorePump(ds.Pump, pump.AdditionalProperties);
    }

    private static void ProjectUploaderData(DeviceStatus ds, UploaderSnapshot uploaderSnapshot)
    {
        ds.IsCharging = uploaderSnapshot.IsCharging;
        if (!uploaderSnapshot.HasUploaderBlock)
        {
            ds.UploaderBattery = uploaderSnapshot.Battery;
            return;
        }

        ds.Uploader = new UploaderStatus
        {
            Battery = uploaderSnapshot.Battery,
            BatteryVoltage = uploaderSnapshot.BatteryVoltage,
            Temperature = uploaderSnapshot.Temperature,
            Name = uploaderSnapshot.Name,
            Type = uploaderSnapshot.Type,
            IsCharging = uploaderSnapshot.IsCharging,
        };
        UploadedExtras.RestoreUploader(ds, uploaderSnapshot.AdditionalProperties);
    }

    internal static void ProjectOverrideData(DeviceStatus ds, StateSpan overrideSpan)
    {
        ds.Override = new OverrideStatus
        {
            // The span contains the status time. IsActive would say whether it has ended since.
            Active = true,
            Timestamp = IsoTimestamp.Format(overrideSpan.StartTimestamp),
        };

        if (overrideSpan.Metadata != null)
        {
            if (overrideSpan.Metadata.TryGetValue("name", out var name))
                ds.Override.Name = name.ToString();

            if (overrideSpan.Metadata.TryReadDouble("multiplier") is { } multiplier)
                ds.Override.Multiplier = multiplier;

            if (overrideSpan.Metadata.TryReadDouble("currentCorrectionRange.minValue") is { } min &&
                overrideSpan.Metadata.TryReadDouble("currentCorrectionRange.maxValue") is { } max)
            {
                ds.Override.CurrentCorrectionRange = new CorrectionRange
                {
                    MinValue = min,
                    MaxValue = max,
                };
            }
        }

        if (overrideSpan.EndTimestamp.HasValue)
        {
            ds.Override.Duration = (overrideSpan.EndTimestamp.Value - overrideSpan.StartTimestamp).TotalSeconds;
        }
    }

    private static void SplatExtras(DeviceStatus ds, Dictionary<string, object?> extras, ILogger? logger = null)
    {
        ds.ExtensionData ??= new Dictionary<string, JsonElement>();

        foreach (var (key, value) in extras)
        {
            if (value is null)
                continue;

            // Try to match known typed properties first
            switch (key)
            {
                case "xdripjs":
                    ds.XDripJs = DeserializeValue<XDripJsStatus>(value, logger);
                    break;
                case "radioAdapter":
                    ds.RadioAdapter = DeserializeValue<RadioAdapterStatus>(value, logger);
                    break;
                case "connect":
                    ds.Connect = value;
                    break;
                case "cgm":
                    ds.Cgm = DeserializeValue<CgmStatus>(value, logger);
                    break;
                case "meter":
                    ds.Meter = DeserializeValue<MeterStatus>(value, logger);
                    break;
                case "insulinPen":
                    ds.InsulinPen = DeserializeValue<InsulinPenStatus>(value, logger);
                    break;
                case "mmtune":
                    ds.MmTune = DeserializeValue<OpenApsMmTune>(value, logger);
                    break;
                // A re-send can store an uploader beside the extras of the first upload, and then its snapshot answers.
                case "isCharging" when ds is { Uploader: null, UploaderBattery: null, IsCharging: null }:
                    ds.IsCharging = JsonSerializer.SerializeToElement(value).ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => null,
                    };
                    break;
                // An NS v3 uploader sends its own identifier and it is stored verbatim.
                // DeviceStatus has no member to absorb it, so re-emitting it would put a
                // client-supplied value where every reader takes the record's identity from —
                // including the id of its delete event (see StorageDeleteEvent).
                case "identifier":
                    break;
                // The typed value always wins, and a second key of the same name would serialize twice.
                case var typed when TypedPropertyNames.Contains(typed):
                    break;
                default:
                    // Unknown keys go into ExtensionData
                    var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
                    var element = JsonSerializer.Deserialize<JsonElement>(jsonBytes, JsonOptions);
                    ds.ExtensionData[key] = element;
                    break;
            }
        }
    }

    #endregion

    #region Helpers

    private async Task<List<StateSpan>> LoadOverridesForSnapshots(
        List<ApsSnapshot> snapshots, CancellationToken ct)
    {
        if (snapshots.Count == 0)
            return new List<StateSpan>();

        var earliest = snapshots.Min(a => a.Timestamp);
        var latest = snapshots.Max(a => a.Timestamp);

        var overrides = await _stateSpanRepo.GetByCategory(
            StateSpanCategory.Override,
            from: earliest.AddMinutes(-1),
            to: latest.AddMinutes(1),
            cancellationToken: ct);

        return overrides.ToList();
    }

    /// <remarks>
    /// Only an override a device status reported is part of one. An override entered as a treatment is read
    /// with the treatments, under their scope.
    /// </remarks>
    private static StateSpan? FindOverrideForTimestamp(List<StateSpan> overrides, DateTime timestamp, string? device)
    {
        return overrides.FirstOrDefault(o =>
            IsReportedOverride(o, device) &&
            o.StartTimestamp <= timestamp &&
            (!o.EndTimestamp.HasValue || o.EndTimestamp.Value > timestamp));
    }

    /// <summary>
    /// A span stored before <see cref="StateSpanMetadataExtensions.CollectionKey"/> was kept counts as
    /// reported when its source is the device.
    /// </summary>
    private static bool IsReportedOverride(StateSpan span, string? device) =>
        span.Metadata.IsFromDeviceStatus()
        || (span.Metadata?.ContainsKey(StateSpanMetadataExtensions.CollectionKey) != true
            && !string.IsNullOrEmpty(device)
            && span.Source == StateSpan.StoredSource(device));

    internal static T? DeserializeOrNull<T>(string? json, ILogger? logger = null) where T : class
    {
        if (string.IsNullOrEmpty(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex, "Failed to deserialize {Type} from JSON", typeof(T).Name);
            return null;
        }
    }

    private static T? DeserializeValue<T>(object value, ILogger? logger = null) where T : class
    {
        try
        {
            var json = value is JsonElement element
                ? element.GetRawText()
                : JsonSerializer.Serialize(value, JsonOptions);
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            logger?.LogWarning(ex, "Failed to deserialize {Type} from value", typeof(T).Name);
            return null;
        }
    }

    #endregion
}
