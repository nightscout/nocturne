using Nocturne.Core.Contracts.Treatments;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.Profiles;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Domain service for querying and managing the data sources (connectors and direct Nightscout uploads)
/// connected to a Nocturne tenant. Aggregates connector metadata, last-seen timestamps from entries
/// and treatments, and enabled/disabled state for display in the admin UI.
/// </summary>
/// <seealso cref="IDataSourceService"/>
public class DataSourceService : IDataSourceService
{
    /// <summary>
    /// How far back discovery counts records. Published on every <see cref="DataSourceInfo"/> as its
    /// <see cref="DataSourceInfo.TotalEntriesWindowDays"/>.
    /// </summary>
    internal const int DiscoveryWindowDays = 30;

    private readonly ISourceOwnedDataReader _sourceData;
    private readonly ISourceOwnedDataPurge _sourcePurge;
    private readonly IDemoDataPurge _demoPurge;
    private readonly ITreatmentService _treatments;
    private readonly IConnectorConfigurationRepository _configurations;
    private readonly ISensorGlucoseRepository _sensorGlucose;
    private readonly IMeterGlucoseRepository _meterGlucose;
    private readonly ICalibrationRepository _calibrations;
    private readonly ITherapySettingsRepository _therapySettings;
    private readonly IRemoteControlRegistrationPurge _remoteControl;
    private readonly IAuditContext _auditContext;
    private readonly IConnectorConfigurationService _connectorConfiguration;
    private readonly ProfileActivationWriter _profileActivationWriter;
    private readonly IEnumerable<IConnectorPurgeGuard> _purgeGuards;
    private readonly IEnumerable<IConnectorDataPurge> _dataPurges;
    private readonly TenantRunGuard _runGuard;
    private readonly ITenantAccessor _tenant;
    private readonly TimeProvider _time;
    private readonly ILogger<DataSourceService> _logger;

    public DataSourceService(
        ISourceOwnedDataReader sourceData,
        ISourceOwnedDataPurge sourcePurge,
        IDemoDataPurge demoPurge,
        ITreatmentService treatments,
        IConnectorConfigurationRepository configurations,
        ISensorGlucoseRepository sensorGlucose,
        IMeterGlucoseRepository meterGlucose,
        ICalibrationRepository calibrations,
        ITherapySettingsRepository therapySettings,
        IRemoteControlRegistrationPurge remoteControl,
        IAuditContext auditContext,
        IConnectorConfigurationService connectorConfiguration,
        ProfileActivationWriter profileActivationWriter,
        IEnumerable<IConnectorPurgeGuard> purgeGuards,
        IEnumerable<IConnectorDataPurge> dataPurges,
        TenantRunGuard runGuard,
        ITenantAccessor tenant,
        TimeProvider time,
        ILogger<DataSourceService> logger
    )
    {
        _sourceData = sourceData ?? throw new ArgumentNullException(nameof(sourceData));
        _sourcePurge = sourcePurge ?? throw new ArgumentNullException(nameof(sourcePurge));
        _treatments = treatments ?? throw new ArgumentNullException(nameof(treatments));
        _demoPurge = demoPurge ?? throw new ArgumentNullException(nameof(demoPurge));
        _configurations = configurations ?? throw new ArgumentNullException(nameof(configurations));
        _profileActivationWriter = profileActivationWriter;
        _sensorGlucose = sensorGlucose;
        _meterGlucose = meterGlucose;
        _calibrations = calibrations;
        _therapySettings = therapySettings;
        _remoteControl = remoteControl;
        _auditContext = auditContext;
        _connectorConfiguration = connectorConfiguration;
        _purgeGuards = purgeGuards;
        _dataPurges = dataPurges;
        _runGuard = runGuard;
        _tenant = tenant;
        _time = time;
        _logger = logger;
    }

    /// <remarks>
    /// <paramref name="Handle"/> is which handle the bucket's key names, or <see langword="null"/>
    /// when no contributing table could tell.
    /// </remarks>
    private record TableStats(long Count, int CountLast24H, DateTime? Latest, DateTime? Oldest, SourceHandle? Handle);

    private static void ApplyStatus(DataSourceInfo info, DateTimeOffset now, int activeMinutes, int staleMinutes)
    {
        var minutesSinceLast = info.LastSeen.HasValue
            ? (int)(now - info.LastSeen.Value).TotalMinutes
            : int.MaxValue;
        info.MinutesSinceLastData = minutesSinceLast;
        info.Status = minutesSinceLast switch
        {
            _ when minutesSinceLast < activeMinutes => "active",
            _ when minutesSinceLast < staleMinutes => "stale",
            _ => "inactive",
        };
    }

    private (int activeMinutes, int staleMinutes) ResolveThresholds(
        string? connectorDataSourceId,
        Dictionary<string, (int active, int stale)>? configOverrides)
    {
        const int defaultActive = 15;
        const int defaultStale = 60;

        if (connectorDataSourceId == null)
            return (defaultActive, defaultStale);

        if (configOverrides != null &&
            configOverrides.TryGetValue(connectorDataSourceId, out var overrides))
        {
            var active = overrides.active > 0 ? overrides.active : 0;
            var stale = overrides.stale > 0 ? overrides.stale : 0;

            if (active > 0 || stale > 0)
            {
                var meta = ConnectorMetadataService.GetByDataSourceId(connectorDataSourceId);
                return (
                    active > 0 ? active : meta?.DefaultActiveThresholdMinutes ?? defaultActive,
                    stale > 0 ? stale : meta?.DefaultStaleThresholdMinutes ?? defaultStale);
            }
        }

        var connectorMeta = ConnectorMetadataService.GetByDataSourceId(connectorDataSourceId);
        if (connectorMeta != null)
            return (connectorMeta.DefaultActiveThresholdMinutes, connectorMeta.DefaultStaleThresholdMinutes);

        return (defaultActive, defaultStale);
    }

    private static Dictionary<string, (int active, int stale)> LoadThresholdOverrides(
        IReadOnlyList<ConnectorConfigurationRecord> configs)
    {
        var result = new Dictionary<string, (int active, int stale)>(StringComparer.OrdinalIgnoreCase);

        foreach (var config in configs)
        {
            var meta = ConnectorMetadataService.GetByConnectorId(config.ConnectorName);
            if (meta == null || string.IsNullOrEmpty(meta.DataSourceId)) continue;

            try
            {
                using var doc = JsonDocument.Parse(config.ConfigurationJson);
                var root = doc.RootElement;

                var active = root.TryGetProperty("activeThresholdMinutes", out var aProp) && aProp.TryGetInt32(out var a) ? a : 0;
                var stale = root.TryGetProperty("staleThresholdMinutes", out var sProp) && sProp.TryGetInt32(out var s) ? s : 0;

                result[meta.DataSourceId] = (active, stale);
            }
            catch
            {
                // Invalid JSON — skip
            }
        }

        return result;
    }

    /// <summary>
    /// Aggregates every non-glucose table a source can produce rows in, bucketed by the source
    /// identifier the row carries. The bucket key is <c>DataSource ?? Device</c>, the same key the
    /// discovery merge resolves an entry under, and each bucket records which handle produced it
    /// (<see cref="SourceHandle"/>) so an entry surfaced from a bucket alone can say so — or records
    /// that no contributing table could tell. A state span holds a long device name cut
    /// (<see cref="StateSpan.StoredSource"/>), so its bucket is keyed by the one of <paramref name="devices"/>
    /// and the other tables' keys that is stored so, the shortest of several.
    /// </summary>
    private async Task<Dictionary<string, TableStats>> GetNonGlucoseStatsAsync(
        DateTime windowStart, DateTime last24HoursDate, IEnumerable<string> devices, CancellationToken ct)
    {
        var buckets = await _sourceData.BucketsAsync(windowStart, last24HoursDate, ct);
        var nameBySpanSource = devices
            .Concat(buckets.Where(b => b.DataType != SourceDataTypes.StateSpans).Select(b => b.Key).OfType<string>())
            .GroupBy(d => StateSpan.StoredSource(d), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.MinBy(d => d.Length)!, StringComparer.Ordinal);
        var result = new Dictionary<string, TableStats>(StringComparer.OrdinalIgnoreCase);

        // A table that stores the two handles in separate columns can say which one the key came
        // from; one that stores a single undifferentiated origin cannot, and contributes null so the
        // bucket keeps whatever evidence the other tables carry. Only a row bearing an actual
        // DataSource column value proves the key is a data source, so that answer wins over Device.
        static SourceHandle? CombineHandles(SourceHandle? left, SourceHandle? right) =>
            left == SourceHandle.DataSource || right == SourceHandle.DataSource
                ? SourceHandle.DataSource
                : left ?? right;

        void Merge(string? key, TableStats add)
        {
            if (string.IsNullOrEmpty(key) || add.Count == 0) return;
            if (result.TryGetValue(key, out var existing))
            {
                result[key] = new TableStats(
                    existing.Count + add.Count,
                    existing.CountLast24H + add.CountLast24H,
                    TimeBounds.Later(add.Latest, existing.Latest),
                    add.Oldest.HasValue && (!existing.Oldest.HasValue || add.Oldest.Value < existing.Oldest.Value)
                        ? add.Oldest : existing.Oldest,
                    CombineHandles(existing.Handle, add.Handle));
            }
            else
            {
                result[key] = add;
            }
        }

        foreach (var bucket in buckets)
            Merge(KeyOf(bucket), new TableStats(
                bucket.Count, bucket.CountLast24Hours, bucket.Latest, bucket.Oldest, bucket.Handle));

        foreach (var purge in _dataPurges)
        {
            if (ConnectorMetadataService.GetByConnectorId(purge.ConnectorName) is not { } owner) continue;

            foreach (var stats in await purge.DescribeAsync(windowStart, last24HoursDate, ct))
                Merge(owner.DataSourceId, new TableStats(
                    stats.Count, stats.CountLast24Hours, stats.Latest, stats.Oldest, SourceHandle.DataSource));
        }

        return result;

        string? KeyOf(SourceBucket bucket) =>
            bucket is { DataType: SourceDataTypes.StateSpans, Key: { } source }
                ? nameBySpanSource.GetValueOrDefault(source, source)
                : bucket.Key;
    }

    /// <inheritdoc />
    public async Task<List<DataSourceInfo>> GetActiveDataSourcesAsync(
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug("Getting active data sources");

        var now = _time.GetUtcNow();
        var last24Hours = now.AddHours(-24);
        var windowStart = now.AddDays(-DiscoveryWindowDays).UtcDateTime;
        var last24HoursDate = last24Hours.UtcDateTime;

        // Sibling devices sharing a data source both resolve to its single non-glucose bucket, and only
        // the first of them claims it. The reader returns them in device order, so which one that is
        // is the same on every refresh instead of whatever the grouping happened to return. A device
        // with no glucose in the last 24 hours goes after the live ones, so a retired sensor cannot
        // hold a bucket whose live counts would then show on hardware nobody uses.
        var entryDevices = (await _sourceData.GlucoseDevicesAsync(windowStart, last24HoursDate, cancellationToken))
            .OrderByDescending(d => d.CountLast24Hours > 0)
            .ToList();

        // Also check APS snapshots for devices that might not have entries. Discovery keys on Device,
        // not DataSource: an entry's identity here is the uploader string that CreateDataSourceInfo
        // parses for name, category and icon, so a connector-imported snapshot still lists its rig.
        // The connector keeps its own entry via GetNonGlucoseStatsAsync, which keys on DataSource.
        var deviceStatusDevices = (await _sourceData.ApsSnapshotDevicesAsync(windowStart, cancellationToken))
            .Select(d => new { d.Device, d.DataSource, d.AidAlgorithm, LastMills = d.Latest.ToMills() })
            .ToList();

        // Batch-aggregate non-glucose tables
        var nonGlucoseStats = await GetNonGlucoseStatsAsync(
            windowStart, last24HoursDate,
            [.. entryDevices.Select(d => d.Device), .. deviceStatusDevices.Select(d => d.Device)],
            cancellationToken);

        // Load user threshold overrides and connector configs for LastSuccessfulSync
        var connectorConfigs = await _configurations.ListAsync(cancellationToken);
        var thresholdOverrides = LoadThresholdOverrides(connectorConfigs);

        var dataSources = new List<DataSourceInfo>();
        var processedNonGlucoseKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // A bucket is consumed by exactly one entry, or by none and surfaced as its own entry below.
        // An entry claims the bucket its own key names first; the Device-field fallback may then take
        // only a bucket no entry claims that way, which is the same entry the leftover loop would
        // have built for it. Without that exclusivity a bucket reachable from two entries is added
        // to both and any consumer summing the list double-counts it.
        var primaryKeys = new HashSet<string>(
            entryDevices.Select(d => d.DataSource ?? d.Device), StringComparer.OrdinalIgnoreCase);

        TableStats? Claim(string key) =>
            nonGlucoseStats.TryGetValue(key, out var stats) && processedNonGlucoseKeys.Add(key)
                ? stats
                : null;

        static void MergeStats(DataSourceInfo info, TableStats stats)
        {
            info.TotalEntries += stats.Count;
            info.EntriesLast24Hours += stats.CountLast24H;

            if (stats.Latest is { } last && new DateTimeOffset(last, TimeSpan.Zero) is var latest && latest > info.LastSeen)
                info.LastSeen = latest;

            if (stats.Oldest.HasValue)
            {
                var oldest = new DateTimeOffset(stats.Oldest.Value, TimeSpan.Zero);
                if (!info.FirstSeen.HasValue || oldest < info.FirstSeen)
                    info.FirstSeen = oldest;
            }
        }

        void ApplyConnectorAndStatus(DataSourceInfo info, string key)
        {
            var connectorMeta = ConnectorMetadataService.GetByDataSourceId(key);
            if (connectorMeta != null)
            {
                info.ConnectorId = connectorMeta.ConnectorId;
                var connConfig = connectorConfigs.FirstOrDefault(c =>
                    c.ConnectorName.Equals(connectorMeta.ConnectorName, StringComparison.OrdinalIgnoreCase));
                if (connConfig?.LastSuccessfulSync != null)
                    info.LastSuccessfulSync = new DateTimeOffset(connConfig.LastSuccessfulSync.Value, TimeSpan.Zero);
            }

            var (activeMinutes, staleMinutes) = ResolveThresholds(key, thresholdOverrides);
            ApplyStatus(info, now, activeMinutes, staleMinutes);
        }

        var described = entryDevices
            .Select(device => (device, info: CreateDataSourceInfo(device.Device, device.DataSource, SourceHandle.Device)))
            .ToList();
        await NameByTokenAsync(
            [.. described.Where(d => NamesNoApp(d.device)).Select(d => d.info)], windowStart, cancellationToken);

        foreach (var (device, info) in described)
        {
            info.LastSeen = new DateTimeOffset(device.Latest, TimeSpan.Zero);
            info.FirstSeen = new DateTimeOffset(device.Oldest, TimeSpan.Zero);
            info.TotalEntries = device.Count;
            info.EntriesLast24Hours = device.CountLast24Hours;

            // Check if there's device status data
            var dsDevice = deviceStatusDevices.FirstOrDefault(d => d.Device == device.Device);
            var lastSeenMills = device.Latest.ToMills();
            if (dsDevice != null && dsDevice.LastMills > lastSeenMills)
            {
                info.LastSeen = DateTimeOffset.FromUnixTimeMilliseconds(dsDevice.LastMills);
            }

            // Merge non-glucose stats
            var mergeKey = device.DataSource ?? device.Device;
            if (Claim(mergeKey) is { } ngStats)
                MergeStats(info, ngStats);

            // Also try matching by Device field
            if (mergeKey != device.Device
                && !primaryKeys.Contains(device.Device)
                && Claim(device.Device) is { } ngDeviceStats)
                MergeStats(info, ngDeviceStats);

            ApplyConnectorAndStatus(info, mergeKey);

            dataSources.Add(info);
        }

        // Add any device status only devices
        foreach (var dsDevice in deviceStatusDevices)
        {
            if (!dataSources.Any(d => d.DeviceId == dsDevice.Device))
            {
                var info = CreateDataSourceInfo(dsDevice.Device, dsDevice.DataSource, SourceHandle.Device);
                if (IsAndroidAps(dsDevice.AidAlgorithm))
                    DescribeAsAndroidAps(info);
                info.LastSeen = DateTimeOffset.FromUnixTimeMilliseconds(dsDevice.LastMills);
                info.FirstSeen = info.LastSeen;
                info.TotalEntries = 0;
                info.EntriesLast24Hours = 0;

                // Merge non-glucose stats if available
                if (Claim(dsDevice.Device) is { } ngStats)
                    MergeStats(info, ngStats);

                ApplyConnectorAndStatus(info, dsDevice.DataSource ?? dsDevice.Device);

                dataSources.Add(info);
            }
        }

        // Add data sources found only in non-glucose tables
        foreach (var (key, stats) in nonGlucoseStats)
        {
            if (processedNonGlucoseKeys.Contains(key)) continue;

            var info = CreateDataSourceInfo(key, key, stats.Handle ?? SourceHandle.Unknown);
            info.LastSeen = stats.Latest is { } last ? new DateTimeOffset(last, TimeSpan.Zero) : null;
            info.FirstSeen = stats.Oldest.HasValue ? new DateTimeOffset(stats.Oldest.Value, TimeSpan.Zero) : info.LastSeen;
            info.TotalEntries = stats.Count;
            info.EntriesLast24Hours = stats.CountLast24H;

            ApplyConnectorAndStatus(info, key);

            dataSources.Add(info);
        }

        return dataSources.OrderByDescending(d => d.LastSeen).ToList();
    }

    /// <inheritdoc />
    public async Task<DataSourceInfo?> GetDataSourceInfoAsync(
        string deviceId,
        CancellationToken cancellationToken = default
    )
    {
        var sources = await GetActiveDataSourcesAsync(cancellationToken);
        return sources.FirstOrDefault(s => s.DeviceId == ColumnText.DeviceOrApp(deviceId) || s.Id == deviceId);
    }

    /// <inheritdoc />
    public async Task<List<AvailableConnector>> GetAvailableConnectorsAsync(
        CancellationToken cancellationToken = default
    )
    {
        var connectors = ConnectorMetadataService.GetAll()
            .Select(connector => new AvailableConnector
            {
                Id = connector.ConnectorId,
                Name = connector.DisplayName,
                Category = connector.Category.ToString().ToLowerInvariant(),
                Description = connector.Description,
                Icon = connector.Icon,
                Available = true,
                RequiresServerConfig = true,
                DataSourceId = connector.DataSourceId,
                DocumentationUrl = connector.DocumentationUrl,
                ConfigFields = null,
            })
            .OrderBy(connector => connector.Name)
            .ToList();

        // Check which connectors have actual saved configuration in the database
        var configuredSet = new HashSet<string>(
            (await _configurations.ListAsync(cancellationToken)).Select(c => c.ConnectorName),
            StringComparer.OrdinalIgnoreCase);

        foreach (var connector in connectors)
        {
            connector.IsConfigured = configuredSet.Contains(connector.Id ?? "");
        }

        return connectors;
    }

    /// <inheritdoc />
    public async Task<ConnectorCapabilities?> GetConnectorCapabilitiesAsync(
        string connectorId, bool readsConfiguration, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectorId))
        {
            return null;
        }

        var registration = ConnectorMetadataService.GetRegistrationByConnectorId(connectorId);
        if (registration == null)
        {
            return null;
        }

        return new ConnectorCapabilities
        {
            SupportedDataTypes = registration.SupportedDataTypes
                ?.Select(type => type.ToString())
                .Distinct()
                .ToList()
                ?? new List<string>(),
            SupportsHistoricalSync = registration.SupportsHistoricalSync,
            HistoryReach = (readsConfiguration
                    ? await _connectorConfiguration.GetHistoryReachAsync(connectorId, cancellationToken)
                    : null)
                ?? registration.HistoryReach,
            SupportsManualSync = registration.SupportsManualSync,
            NoProfileCame = readsConfiguration
                && await _connectorConfiguration.NoProfileCameAsync(connectorId, cancellationToken)
                && !(await _therapySettings.GetAsync(null, null, null, null, limit: 1, ct: cancellationToken)).Any()
        };
    }

    /// <inheritdoc />
    public List<UploaderApp> GetUploaderApps() => UploaderApps();

    /// <summary>The uploader setup list, each app named by its <see cref="DataSourceNames.Brands"/> entry.</summary>
    internal static List<UploaderApp> UploaderApps() =>
    [
        Uploader(DataSources.XDrip, UploaderPlatform.Android, UploaderCategory.Cgm, "xdrip",
            "https://github.com/NightscoutFoundation/xDrip"),
        Uploader(DataSources.Loop, UploaderPlatform.iOS, UploaderCategory.AidSystem, "loop",
            "https://loopkit.github.io/loopdocs/"),
        Uploader(DataSources.AndroidAps, UploaderPlatform.Android, UploaderCategory.AidSystem, "aaps",
            "https://wiki.aaps.app"),
        Uploader(DataSources.Trio, UploaderPlatform.iOS, UploaderCategory.AidSystem, "trio", "https://triodocs.org"),
        Uploader(DataSources.IAps, UploaderPlatform.iOS, UploaderCategory.AidSystem, "iaps",
            "https://iaps.readthedocs.io"),
        Uploader(DataSources.Rockit, UploaderPlatform.Mobile, UploaderCategory.AidSystem, "device"),
        Uploader(DataSources.NightscoutUploader, UploaderPlatform.Android, UploaderCategory.Uploader, "nightscout",
            "https://github.com/nightscout/android-uploader"),
        Uploader(DataSources.XDrip4iOS, UploaderPlatform.iOS, UploaderCategory.Cgm, "xdrip4ios",
            "https://github.com/JohanDegraeve/xdripswift"),
        Uploader(DataSources.Zukka, UploaderPlatform.iOS, UploaderCategory.Cgm, "zukka",
            "https://apps.apple.com/app/zukka/id6743448282"),
        Uploader(DataSources.Juggluco, UploaderPlatform.Android, UploaderCategory.Cgm, "juggluco",
            "https://juggluco.nl"),
        Uploader(DataSources.Spike, UploaderPlatform.iOS, UploaderCategory.Cgm, "spike", "https://spike-app.com"),
        Uploader(DataSources.GlucoTracker, UploaderPlatform.Android, UploaderCategory.Cgm, "glucotracker",
            "https://glucotracker.app"),
        Uploader(DataSources.Prelude, UploaderPlatform.Android, UploaderCategory.Uploader, "prelude"),
    ];

    private static UploaderApp Uploader(
        string id,
        UploaderPlatform platform,
        UploaderCategory category,
        string icon,
        string? url = null
    ) => new()
    {
        Id = id,
        Name = DataSourceNames.Brands.GetValueOrDefault(id, string.Empty),
        Platform = platform,
        Category = category,
        Icon = icon,
        Url = url,
    };

    /// <inheritdoc />
    public async Task<ServicesOverview> GetServicesOverviewAsync(
        string baseUrl,
        bool isAuthenticated,
        CancellationToken cancellationToken = default
    )
    {
        var dataSources = await GetActiveDataSourcesAsync(cancellationToken);

        return new ServicesOverview
        {
            ActiveDataSources = dataSources,
            AvailableConnectors = await GetAvailableConnectorsAsync(cancellationToken),
            UploaderApps = GetUploaderApps(),
            ApiEndpoint = new ApiEndpointInfo
            {
                BaseUrl = baseUrl,
                RequiresApiSecret = true,
                IsAuthenticated = isAuthenticated,
                EntriesEndpoint = "/api/v1/entries",
                TreatmentsEndpoint = "/api/v1/treatments",
                DeviceStatusEndpoint = "/api/v1/devicestatus",
            },
        };
    }

    /// <summary>
    /// A data source recognized by its device string. <see cref="SourceId"/> is the id whose catalogue
    /// entry (<see cref="ConnectorMetadataService.GetDataSourceLabels"/>) names it, so the source reads
    /// the same here as wherever the web names that id.
    /// </summary>
    internal sealed record RecognizedSource(
        string SourceId,
        string SourceType,
        string Category,
        string Icon,
        Func<string, string?, bool> Matches,
        Func<string, string> Describe);

    private static readonly RecognizedSource AndroidApsSource = new(
        DataSources.AndroidAps, "aaps", "aid-system", "aaps",
        (device, _) => device.Contains("aaps") || device.Contains("androidaps"),
        _ => "AndroidAPS AID System");

    /// <summary>The sources a device string names, the first match winning.</summary>
    internal static readonly IReadOnlyList<RecognizedSource> RecognizedSources =
    [
        new(DataSources.XDrip4iOS, "xdrip4ios", "cgm", "xdrip4ios",
            (device, _) => DataSourceNames.AppSignatures[DataSources.XDrip4iOS].Any(device.Contains),
            id => ExtractDeviceDescription(id, "xDrip4iOS on")),
        new(DataSources.Zukka, "zukka", "cgm", "zukka",
            (device, _) => device.Contains("zukka"),
            id => ExtractDeviceDescription(id, "Zukka on")),
        new(DataSources.XDrip, "xdrip", "cgm", "xdrip",
            (device, _) => device.Contains("xdrip"),
            id => ExtractDeviceDescription(id, "xDrip+ on")),
        new(DataSources.Juggluco, "juggluco", "cgm", "juggluco",
            (device, _) => device.Contains("juggluco"),
            id => ExtractDeviceDescription(id, "Juggluco on")),
        new(DataSources.GlucoTracker, "glucotracker", "cgm", "glucotracker",
            (device, _) => device.Contains("glucotracker"),
            id => ExtractDeviceDescription(id, "GlucoTracker on")),
        new(DataSources.Spike, "spike", "cgm", "spike",
            (device, _) => device.Contains("spike"),
            id => ExtractDeviceDescription(id, "Spike")),
        new(DataSources.Loop, "loop", "aid-system", "loop",
            (device, _) => device.Contains("loop") && !device.Contains("openaps"),
            _ => "Loop iOS AID System"),
        AndroidApsSource,
        new(DataSources.OpenAps, "openaps", "aid-system", "openaps",
            (device, _) => device.Contains("openaps") || device.Contains("oref"),
            _ => "OpenAPS AID System"),
        new(DataSources.Trio, "trio", "aid-system", "trio",
            (device, _) => device.Contains("trio"),
            _ => "Trio iOS AID System"),
        new(DataSources.IAps, "iaps", "aid-system", "iaps",
            (device, _) => device.Contains("iaps"),
            _ => "iAPS iOS AID System"),
        new(DataSources.Rockit, "rockit", "aid-system", "device",
            (device, _) => device.Contains("rockit"),
            _ => "Rockit AID System"),
        new(DataSources.DexcomConnector, "dexcom", "cgm", "dexcom",
            (device, _) => device.Contains("dexcom"),
            id => ExtractDeviceDescription(id, "Dexcom CGM")),
        new(DataSources.LibreConnector, "libre", "cgm", "libre",
            (device, _) => device.Contains("libre") || device.Contains("freestyle"),
            _ => "FreeStyle Libre CGM"),
        new(DataSources.CareLinkConnector, "medtronic", "pump", "medtronic",
            (device, dataSource) =>
                (device.Contains("medtronic") || device.Contains("minimed") || device.Contains("carelink"))
                && ConnectorMetadataService.GetByDataSourceId(dataSource) != null,
            _ => "Medtronic Pump/CGM"),
        new(DataSources.Omnipod, "omnipod", "pump", "omnipod",
            (device, _) => device.Contains("omnipod"),
            _ => "Omnipod Pump"),
        new(DataSources.TConnectSyncConnector, "tandem", "pump", "tandem",
            (device, _) => device.Contains("tandem") || device.Contains("t:slim"),
            _ => "Tandem Pump"),
    ];

    /// <summary>
    /// The brand of <paramref name="sourceId"/>: its connector's registered display name, else its app's
    /// <see cref="DataSourceNames.Brands"/> entry.
    /// </summary>
    internal static string? BrandOf(string sourceId) =>
        ConnectorMetadataService.GetByDataSourceId(sourceId)?.DisplayName
        ?? DataSourceNames.Brands.GetValueOrDefault(sourceId);

    internal static DataSourceInfo CreateDataSourceInfo(string deviceId, string? dataSource, SourceHandle handle)
    {
        var info = new DataSourceInfo
        {
            Id = GenerateId(deviceId),
            DeviceId = deviceId,
            DeviceIdHandle = handle,
            TotalEntriesWindowDays = DiscoveryWindowDays,
        };

        var lowerDevice = deviceId.ToLowerInvariant();

        if (RecognizedSources.FirstOrDefault(s => s.Matches(lowerDevice, dataSource)) is { } recognized)
        {
            Describe(info, recognized);
        }
        else if (ConnectorMetadataService.GetByDataSourceId(dataSource) is { } connectorInfo)
        {
            info.Name = connectorInfo.DisplayName;
            info.SourceType = connectorInfo.DataSourceId;
            info.Category = "connector";
            info.Icon = connectorInfo.Icon;
            info.Description = connectorInfo.Description;
        }
        else
        {
            info.Name = CleanDeviceName(deviceId);
            info.SourceType = "unknown";
            info.Category = "unknown";
            info.Icon = "device";
            info.Description = deviceId;

            if (dataSource is not null && DataSourceNames.Kinds.TryGetValue(dataSource, out var kind))
            {
                info.Kind = kind;
                if (kind == DataSourceKind.Demo)
                {
                    info.SourceType = "demo";
                    info.Category = "demo";
                    info.Icon = "demo";
                    info.Description = "Simulated demo data";
                }
            }
        }

        return info;
    }

    /// <summary>
    /// Whether neither the device string nor the data source of the readings says what sent them. The name
    /// of a transmitter can have the name of its maker in it, as "DEXCOM1A" has.
    /// </summary>
    private static bool NamesNoApp(GlucoseDeviceStats device)
    {
        if (ConnectorMetadataService.GetByDataSourceId(device.DataSource) is not null) return false;
        var name = device.Device.ToLowerInvariant();
        return RecognizedSources.FirstOrDefault(s => s.Matches(name, device.DataSource)) is not { } source
            || !DataSourceNames.Brands.ContainsKey(source.SourceId);
    }

    /// <summary>
    /// Names each source whose device string says only which transmitter or sensor it is, as xDrip4iOS, Zukka,
    /// Spike and Juggluco send it, by the app its token is for. A token made in the setup of an app has the
    /// brand of the app as its label; any other label names nothing here.
    /// </summary>
    private async Task NameByTokenAsync(
        IReadOnlyCollection<DataSourceInfo> unnamed, DateTime windowStart, CancellationToken ct)
    {
        if (unnamed.Count == 0) return;

        var labels = await _sourceData.GlucoseTokenLabelsAsync([.. unnamed.Select(i => i.DeviceId)], windowStart, ct);
        foreach (var info in unnamed)
        {
            if (labels.FirstOrDefault(l => l.Device == info.DeviceId)?.Label.Trim() is not { } label) continue;
            if (RecognizedSources.FirstOrDefault(s => string.Equals(
                    DataSourceNames.Brands.GetValueOrDefault(s.SourceId), label, StringComparison.OrdinalIgnoreCase))
                is not { } app) continue;

            Describe(info, app);
            info.Description = info.DeviceId;
        }
    }

    private static void Describe(DataSourceInfo info, RecognizedSource source)
    {
        info.Name = BrandOf(source.SourceId)
            ?? throw new InvalidOperationException($"No catalogue entry names {source.SourceId}");
        info.Kind = null;
        info.SourceType = source.SourceType;
        info.Category = source.Category;
        info.Icon = source.Icon;
        info.Description = source.Describe(info.DeviceId);
    }

    /// <summary>
    /// Whether an APS snapshot's stored algorithm is AndroidAPS. AndroidAPS uploads its loop status as
    /// <c>openaps://&lt;phone model&gt;</c>, the device string an OpenAPS rig uses too, so for those rows
    /// only the snapshot's attribution tells the two apart.
    /// </summary>
    internal static bool IsAndroidAps(string? aidAlgorithm) =>
        aidAlgorithm == nameof(Core.Models.V4.AidAlgorithm.AndroidAps);

    /// <summary>
    /// What a stream of records sharing <paramref name="dataSource"/> and <paramref name="device"/> is, as the
    /// connections list names it: AndroidAPS when <paramref name="androidApsDevices"/> holds the device
    /// (<see cref="IsAndroidAps"/>).
    /// </summary>
    internal static DataSourceInfo DescribeStream(string? dataSource, string? device, IReadOnlySet<string> androidApsDevices)
    {
        var described = CreateDataSourceInfo(device ?? dataSource ?? string.Empty, dataSource, SourceHandle.Unknown);
        if (device is not null && androidApsDevices.Contains(device))
            DescribeAsAndroidAps(described);
        return described;
    }

    internal static void DescribeAsAndroidAps(DataSourceInfo info) => Describe(info, AndroidApsSource);

    /// <inheritdoc />
    public async Task<bool> ConnectorHoldsDataAsync(string connectorId, CancellationToken cancellationToken = default)
    {
        if (ConnectorMetadataService.GetByConnectorId(connectorId) is not { } metadata)
            return false;

        if (await _sourceData.HoldsRowsByDataSourceAsync(metadata.DataSourceId, cancellationToken))
            return true;

        var last24Hours = _time.GetUtcNow().UtcDateTime.AddHours(-24);
        foreach (var purge in PurgesOf(metadata))
        {
            if ((await purge.DescribeAsync(null, last24Hours, cancellationToken)).Count > 0)
                return true;
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> ConnectorsWithRecordsSinceAsync(
        DateTime since, CancellationToken cancellationToken = default)
    {
        var sources = await _sourceData.SourcesSinceAsync(since, cancellationToken);
        var connectors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var connector in ConnectorMetadataService.GetAll())
        {
            if (sources.Contains(connector.DataSourceId))
            {
                connectors.Add(connector.DataSourceId);
                continue;
            }

            foreach (var purge in PurgesOf(connector))
            {
                if ((await purge.DescribeAsync(since, since, cancellationToken)).Any(stats => stats.Count > 0))
                    connectors.Add(connector.DataSourceId);
            }
        }

        return connectors;
    }

    /// <inheritdoc />
    public async Task<ConnectorDataSummary> GetConnectorDataSummaryAsync(
        string connectorId,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug("Getting data summary for connector: {ConnectorId}", connectorId);

        // Resolve the connector metadata to find the correct data source ID
        var metadata = ConnectorMetadataService.GetByConnectorId(connectorId);
        if (metadata == null)
        {
            return new ConnectorDataSummary { ConnectorId = connectorId };
        }

        var counts = new Dictionary<string, long>(
            await _sourceData.CountsBySourceAsync(metadata.DataSourceId, cancellationToken));

        foreach (var purge in PurgesOf(metadata))
        foreach (var stats in await purge.DescribeAsync(null, _time.GetUtcNow().UtcDateTime.AddHours(-24), cancellationToken))
            counts[stats.DataType] = counts.GetValueOrDefault(stats.DataType) + stats.Count;

        return new ConnectorDataSummary
        {
            ConnectorId = connectorId,
            RecordCounts = counts,
        };
    }

    /// <inheritdoc />
    public Task<DataSourceDeleteResult> DeleteConnectorDataAsync(
        string connectorId,
        bool allowReimport = false,
        CancellationToken cancellationToken = default
    ) => DeleteConnectorDataAsync(connectorId, allowReimport, part: null, cancellationToken);

    /// <inheritdoc />
    public async Task<DataSourceDeleteResult> DeleteConnectorPartAsync(
        string connectorId, SourcePart part, ConnectorStateSlots clears, Func<Task> starting, Func<Task> releasing,
        Func<Task> deleted, CancellationToken cancellationToken = default)
    {
        using var sync = _runGuard.TryAcquire(_tenant.TenantId, connectorId);
        return sync is null
            ? DataSourceDeleteResult.Failed(
                connectorId, DataSourceDeleteError.SyncRunning, $"A sync of connector {connectorId} is running")
            : await DeleteConnectorDataAsync(
                connectorId, allowReimport: true, new PartDelete(part, clears, starting, releasing, deleted), cancellationToken);
    }

    /// <summary>A delete of a part of a connector's records (<see cref="DeleteConnectorPartAsync"/>).</summary>
    private sealed record PartDelete(
        SourcePart Part, ConnectorStateSlots Clears, Func<Task> Starting, Func<Task> Releasing, Func<Task> Deleted);

    private async Task<DataSourceDeleteResult> DeleteConnectorDataAsync(
        string connectorId, bool allowReimport, PartDelete? part, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Deleting data for connector: {ConnectorId}", connectorId);

        try
        {
            // Resolve the connector metadata to find the correct data source ID
            var metadata = ConnectorMetadataService.GetByConnectorId(connectorId);
            if (metadata == null)
            {
                return DataSourceDeleteResult.Failed(
                    connectorId,
                    DataSourceDeleteError.NotFound,
                    $"Connector not found: {connectorId}");
            }

            _logger.LogInformation(
                "Resolved connector {ConnectorId} to device ID {DeviceId}",
                connectorId,
                metadata.DataSourceId
            );

            return await PurgeConnectorDataAsync(metadata, connectorId, allowReimport, cancellationToken, part);
        }
        catch (Exception ex) when (ConnectorStoreFailure.IsRawOrTranslated(ex))
        {
            _logger.LogError(ex, "Error deleting data for connector: {ConnectorId}", connectorId);
            return DataSourceDeleteResult.Failed(
                connectorId,
                DataSourceDeleteError.DeleteFailed,
                "Failed to delete connector data");
        }
    }

    /// <summary>
    /// The one purge of a connector's data: holds its syncs off (its purge guard, else the persisted
    /// active flag), deletes everything attributable to its data source, then what it wrote to tables
    /// the source filter cannot reach (<see cref="IConnectorDataPurge"/>).
    /// </summary>
    private async Task<DataSourceDeleteResult> PurgeConnectorDataAsync(
        ConnectorMetadataService.ConnectorDisplayInfo metadata,
        string configurationName,
        bool allowReimport,
        CancellationToken cancellationToken,
        PartDelete? part = null
    )
    {
        // One at a time: the first of two would enable the connector while the second still deletes.
        using var lease = _runGuard.TryAcquire(_tenant.TenantId, PurgeRun(metadata.ConnectorName));
        if (lease is null)
        {
            return DataSourceDeleteResult.Failed(
                configurationName,
                DataSourceDeleteError.SyncRunning,
                $"A delete of the data of connector {configurationName} is running");
        }

        var deviceId = metadata.DataSourceId;
        Dictionary<string, long> deletedCounts;
        var guard = _purgeGuards.FirstOrDefault(g =>
            g.ConnectorName.Equals(metadata.ConnectorName, StringComparison.OrdinalIgnoreCase));
        if (guard is not null)
        {
            await using var paused = await guard.PauseSyncsAsync(cancellationToken);
            if (paused is null)
            {
                return DataSourceDeleteResult.Failed(
                    configurationName,
                    DataSourceDeleteError.SyncRunning,
                    $"A sync of connector {configurationName} is running");
            }

            deletedCounts = await DeleteConnectorSourceDataAsync(metadata, allowReimport, part);
        }
        else
        {
            var reEnable = allowReimport
                && (await _connectorConfiguration.GetConfigurationAsync(configurationName, cancellationToken))?.IsActive == true;

            // Disable the connector before purging so a scheduled or in-flight sync cannot
            // re-import the data we are about to delete.
            await _connectorConfiguration.SetActiveAsync(
                configurationName, isActive: false, _auditContext.SubjectName, cancellationToken);

            try
            {
                deletedCounts = await DeleteConnectorSourceDataAsync(metadata, allowReimport, part);
            }
            catch when (part is not null && reEnable)
            {
                // The connector still reads its source as it did, so its data goes on, and what is deleted comes again.
                try
                {
                    await part.Releasing();
                    await _sourcePurge.AllowReimportAsync(
                        RecordSelector.ForSource(metadata.DataSourceId, part.Part), CancellationToken.None);
                }
                catch (Exception ex) when (ConnectorStoreFailure.IsRawOrTranslated(ex))
                {
                    _logger.LogWarning(ex, "Deleted records of connector {ConnectorId} stay out until the delete runs again", metadata.ConnectorName);
                }

                await _connectorConfiguration.SetActiveAsync(
                    configurationName, isActive: true, _auditContext.SubjectName, CancellationToken.None);
                throw;
            }

            // With nothing of the source left stored, the connector's next sync imports its history
            // from the start. After a purge that failed partway it would resume at the newest record
            // that is left, so the connector stays off.
            if (reEnable)
                await _connectorConfiguration.SetActiveAsync(
                    configurationName, isActive: true, _auditContext.SubjectName, CancellationToken.None);
        }

        _logger.LogInformation(
            "Deleted data for connector {ConnectorId} (device {DeviceId}): {DeletedCounts}",
            configurationName,
            deviceId,
            string.Join(", ", deletedCounts.Select(kv => $"{kv.Value} {kv.Key}"))
        );

        return new DataSourceDeleteResult
        {
            Success = true,
            DataSource = deviceId,
            DeletedCounts = deletedCounts,
        };
    }

    /// <remarks>
    /// The connector's resume state goes with its data: a resume point it kept would answer the next
    /// sync's re-import with only what arrived since, and report that as a success. It is cleared
    /// first, so a purge that fails partway costs a full crawl rather than a narrowed re-import. A
    /// purge that allows re-import clears the vendor state too, for the same reason: a vendor cursor
    /// or a fingerprint of what was published (Glooko's SSV2 positions, Tandem's profiles) would
    /// answer the re-import with only what changed since. A purge that keeps the data out clears
    /// what the connector's registration declares
    /// (<see cref="ConnectorRegistrationAttribute.KeptOutPurgeClears"/>). A purge that allows re-import forgets last how the
    /// connector reads its source (<see cref="ConnectorVendorStateKeys.ReadMode"/>), since records of that way may be left
    /// until then; one of a part clears what it names.
    /// <para>
    /// It takes no cancellation token, so that a request that ends does not leave the data half deleted.
    /// </para>
    /// </remarks>
    private async Task<Dictionary<string, long>> DeleteConnectorSourceDataAsync(
        ConnectorMetadataService.ConnectorDisplayInfo metadata,
        bool allowReimport,
        PartDelete? part
    )
    {
        if (part is not null)
            await part.Starting();
        var stamps = (await _configurations.GetResumeStateAsync(metadata.ConnectorName, CancellationToken.None))
            .Where(stamp => stamp.Key is ConnectorReimport.FromStamp or ConnectorReimport.KeptOutFromStamp)
            .ToDictionary(stamp => stamp.Key, stamp => (DateTime?)stamp.Value);
        await _configurations.ClearStateAsync(
            metadata.ConnectorName, part?.Clears ?? PurgeClears(metadata, allowReimport), CancellationToken.None);
        if (stamps.Count > 0)
            await _configurations.SetResumeStateAsync(metadata.ConnectorName, stamps, CancellationToken.None);

        var deletedCounts = await DeleteAllAsync(
            RecordSelector.ForSource(metadata.DataSourceId, part?.Part), allowReimport, CancellationToken.None, part?.Releasing);
        foreach (var purge in PurgesOf(metadata).Where(_ => part?.Part.Kinds.ContainsKey(typeof(ConnectorFoodEntry)) ?? true))
        {
            foreach (var (type, count) in await purge.PurgeAsync(allowReimport, _auditContext, part?.Part.From, CancellationToken.None))
                deletedCounts[type] = deletedCounts.GetValueOrDefault(type) + count;
        }

        if (part is not null)
            await part.Deleted();
        else if (allowReimport && await _configurations.GetVendorStateAsync(
            metadata.ConnectorName, ConnectorVendorStateKeys.ReadMode, CancellationToken.None) is not null)
            await _configurations.RemoveVendorStateAsync(
                metadata.ConnectorName, ConnectorVendorStateKeys.ReadMode, CancellationToken.None);

        return deletedCounts;
    }

    /// <summary>The run a purge of the connector's data holds.</summary>
    internal static string PurgeRun(string connectorName) => $"purge:{connectorName}";

    internal static ConnectorStateSlots PurgeClears(ConnectorMetadataService.ConnectorDisplayInfo metadata, bool allowReimport) =>
        allowReimport ? ConnectorStateSlots.Resume | ConnectorStateSlots.Vendor : metadata.KeptOutPurgeClears;

    private IEnumerable<IConnectorDataPurge> PurgesOf(ConnectorMetadataService.ConnectorDisplayInfo metadata) =>
        _dataPurges.Where(p => p.ConnectorName.Equals(metadata.ConnectorName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Deletes every data type <paramref name="selector"/> names: glucose through its V4 repositories,
    /// everything else through <see cref="ISourceOwnedDataPurge"/>, whose remarks give the path each
    /// table takes, and the source's remote-control registration, which is not a record and is not
    /// counted (its delete is announced as a change of the profile it was served on). Returns the per-type
    /// deleted counts (non-zero only).
    /// </summary>
    /// <remarks>
    /// With <paramref name="allowReimport"/>, every user tombstone the selector names is released after
    /// the delete, including those of earlier deletes, so their sender can send the records again.
    /// </remarks>
    private async Task<Dictionary<string, long>> DeleteAllAsync(
        RecordSelector selector,
        bool allowReimport,
        CancellationToken cancellationToken,
        Func<Task>? releasing = null
    )
    {
        var sensorGlucoseDeleted = await _sensorGlucose.DeleteAsync(selector, WriteOrigin.Live, cancellationToken);
        var meterGlucoseDeleted = await _meterGlucose.DeleteAsync(selector, WriteOrigin.Live, cancellationToken);
        var calibrationsDeleted = await _calibrations.DeleteAsync(selector, WriteOrigin.Live, cancellationToken);

        var deletedCounts = new Dictionary<string, long>();
        void Add(string type, long deleted)
        {
            if (deleted > 0) deletedCounts[type] = deletedCounts.GetValueOrDefault(type) + deleted;
        }

        Add(nameof(SyncDataType.Glucose), sensorGlucoseDeleted);
        Add(nameof(SyncDataType.ManualBG), meterGlucoseDeleted);
        Add(nameof(SyncDataType.Calibrations), calibrationsDeleted);
        var purged = await _treatments.AnnouncingPurgeAsync(
            _time.GetUtcNow().UtcDateTime,
            (since, now) => _sourcePurge.CurrentTreatmentRowsAsync(selector, since, now, cancellationToken),
            () => _sourcePurge.SoftDeleteAsync(selector, cancellationToken),
            result => _sourceData.TreatmentDataTypes.Append(SourceDataTypes.StateSpans).Sum(type => result.DeletedCounts.GetValueOrDefault(type)),
            cancellationToken);
        foreach (var (type, deleted) in purged.DeletedCounts)
            Add(type, deleted);
        if (selector is not RecordSelector.BySource { Part: not null })
            await _remoteControl.PurgeAsync(selector, cancellationToken);
        await _profileActivationWriter.AfterBulkRemovalAsync(cancellationToken);

        if (releasing is not null)
            await releasing();
        if (allowReimport)
            await _sourcePurge.AllowReimportAsync(selector, cancellationToken);

        return deletedCounts;
    }

    /// <summary>
    /// The source <paramref name="key"/> names under either origin handle, however long ago it last
    /// wrote: the connections list drops a source after the discovery window but keeps its records. A
    /// source whose only data is its remote-control registration is found too, so it can be deleted.
    /// </summary>
    private async Task<DataSourceInfo?> FindStoredSourceAsync(string key, CancellationToken ct) =>
        await _sourceData.HoldsRowsAsync(key, ct) || await _remoteControl.HoldsAsync(key, ct)
            ? CreateDataSourceInfo(key, key, SourceHandle.Unknown)
            : null;

    internal static string GenerateId(string deviceId) => $"ds-{HashUtils.Sha256Hex(deviceId)[..8]}";

    internal static string CleanDeviceName(string deviceId)
    {
        var name = deviceId.Replace("-", " ").Replace("_", " ").Trim();

        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name.ToLowerInvariant());
    }

    private static string ExtractDeviceDescription(string deviceId, string prefix)
    {
        var parts = deviceId.Split(new[] { '-', '_', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1)
        {
            return $"{prefix} ({string.Join(" ", parts.Skip(1))})";
        }
        return prefix;
    }

    /// <inheritdoc />
    public async Task<DataSourceDeleteResult> DeleteDataSourceDataAsync(
        string dataSourceId,
        bool allowReimport = false,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogInformation("Deleting data for data source: {DataSourceId}", dataSourceId);

        try
        {
            var owner = ConnectorMetadataService.GetByDataSourceId(dataSourceId);
            if (owner is not null)
                return await PurgeConnectorDataAsync(owner, owner.ConnectorName, allowReimport, cancellationToken);

            var sources = await GetActiveDataSourcesAsync(cancellationToken);
            var source = sources.FirstOrDefault(s =>
                s.Id == dataSourceId || s.DeviceId == ColumnText.DeviceOrApp(dataSourceId)
            );

            source ??= await FindStoredSourceAsync(dataSourceId, cancellationToken);

            if (source == null)
            {
                _logger.LogWarning("Data source not found: {DataSourceId}", dataSourceId);
                return DataSourceDeleteResult.Failed(
                    dataSourceId,
                    DataSourceDeleteError.NotFound,
                    $"Data source not found: {dataSourceId}");
            }

            var deviceId = source.DeviceId;

            var connector = ConnectorMetadataService.GetByDataSourceId(deviceId);
            if (connector is not null)
                return await PurgeConnectorDataAsync(connector, connector.ConnectorName, allowReimport, cancellationToken);

            var deletedCounts = await DeleteAllAsync(RecordSelector.ForSource(deviceId), allowReimport, cancellationToken);

            _logger.LogInformation(
                "Deleted data for {DeviceId}: {DeletedCounts}",
                deviceId,
                string.Join(", ", deletedCounts.Select(kv => $"{kv.Value} {kv.Key}"))
            );

            return new DataSourceDeleteResult
            {
                Success = true,
                DataSource = deviceId,
                DeletedCounts = deletedCounts,
            };
        }
        catch (Exception ex) when (ConnectorStoreFailure.IsRawOrTranslated(ex))
        {
            _logger.LogError(
                ex,
                "Error deleting data for data source: {DataSourceId}",
                dataSourceId
            );
            return DataSourceDeleteResult.Failed(
                dataSourceId,
                DataSourceDeleteError.DeleteFailed,
                "Failed to delete data source data");
        }
    }

    /// <inheritdoc />
    public async Task<DataSourceDeleteResult> DeleteWrittenDataAsync(
        IReadOnlyCollection<Guid> grantIds,
        bool allowReimport = false,
        CancellationToken cancellationToken = default
    )
    {
        var selector = RecordSelector.ForWriters(grantIds);
        var deletedCounts = await DeleteAllAsync(selector, allowReimport, cancellationToken);

        _logger.LogInformation(
            "Deleted data for {Scope}: {DeletedCounts}",
            selector.Scope,
            string.Join(", ", deletedCounts.Select(kv => $"{kv.Value} {kv.Key}"))
        );

        return new DataSourceDeleteResult
        {
            Success = true,
            DataSource = selector.Scope,
            DeletedCounts = deletedCounts,
        };
    }

    /// <inheritdoc />
    public async Task<DataSourceDeleteResult> DeleteDemoDataAsync(
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogInformation("Deleting all demo data");

        try
        {
            var (glucoseDeleted, treatmentsDeleted, deviceStatusDeleted) = await _demoPurge.PurgeAsync(cancellationToken);

            var deletedCounts = new Dictionary<string, long>();
            if (glucoseDeleted > 0) deletedCounts[nameof(SyncDataType.Glucose)] = glucoseDeleted;
            if (treatmentsDeleted > 0) deletedCounts["Treatments"] = treatmentsDeleted;
            if (deviceStatusDeleted > 0) deletedCounts[nameof(SyncDataType.DeviceStatus)] = deviceStatusDeleted;

            _logger.LogInformation(
                "Deleted demo data: {DeletedCounts}",
                string.Join(", ", deletedCounts.Select(kv => $"{kv.Value} {kv.Key}"))
            );

            return new DataSourceDeleteResult
            {
                Success = true,
                DataSource = DataSources.DemoService,
                DeletedCounts = deletedCounts,
            };
        }
        catch (Exception ex) when (ConnectorStoreFailure.IsRawOrTranslated(ex))
        {
            _logger.LogError(ex, "Error deleting demo data");
            return DataSourceDeleteResult.Failed(
                DataSources.DemoService,
                DataSourceDeleteError.DeleteFailed,
                "Failed to delete demo data");
        }
    }

    /// <inheritdoc />
    public Task<bool> HoldsDemoDataAsync(CancellationToken cancellationToken = default) =>
        _demoPurge.HoldsDataAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>The connectors page asks for every connector there is, and a tenant has rows from a few of them.</remarks>
    public async Task<IReadOnlyDictionary<string, DataSourceStats>> GetDataSourceStatsAsync(
        IReadOnlyCollection<string> dataSources,
        CancellationToken cancellationToken = default
    )
    {
        var withRows = await _sourceData.SourcesWithStatsAsync(dataSources, cancellationToken);
        var stats = new Dictionary<string, DataSourceStats>();
        foreach (var dataSource in dataSources.Distinct())
        {
            stats[dataSource] = withRows.Contains(dataSource)
                ? await GetDataSourceStatsAsync(dataSource, cancellationToken)
                : await WithSourcelessRecordsAsync(DataSourceStats.Empty(dataSource), cancellationToken);
        }

        return stats;
    }

    /// <summary>
    /// <paramref name="stats"/> with the records of the source's connector that carry no data source id. A type
    /// the stats already count is left as it is: the food entries of a connector are in both reads.
    /// </summary>
    private async Task<DataSourceStats> WithSourcelessRecordsAsync(DataSourceStats stats, CancellationToken ct)
    {
        var last24Hours = _time.GetUtcNow().UtcDateTime.AddHours(-24);
        foreach (var connector in ConnectorMetadataService.GetAll().Where(c => c.DataSourceId == stats.DataSource))
        foreach (var purge in PurgesOf(connector))
        foreach (var type in await purge.DescribeAsync(null, last24Hours, ct))
        {
            if (type.Count == 0 || !stats.TypeBreakdown.TryAdd(type.DataType, type.Count))
                continue;

            stats.TypeBreakdownLast24Hours[type.DataType] = type.CountLast24Hours;
            stats = stats with { LastOtherTime = Later(stats.LastOtherTime, type.Latest) };
        }

        return stats;
    }

    private static DateTime? Later(DateTime? one, DateTime? other) => one > other || other is null ? one : other;

    /// <summary>The statistics of one data source, aggregated across all tables.</summary>
    public async Task<DataSourceStats> GetDataSourceStatsAsync(
        string dataSource,
        CancellationToken cancellationToken = default
    )
    {
        var oneDayAgoDate = _time.GetUtcNow().AddHours(-24).UtcDateTime;

        var stats = await _sourceData.StatsBySourceAsync(dataSource, oneDayAgoDate, cancellationToken);
        SourceTypeStats Of(string type) => stats.First(s => s.DataType == type);

        var typeBreakdown = new Dictionary<string, long>();
        var typeBreakdown24h = new Dictionary<string, int>();
        foreach (var type in stats.Where(s => s.Count > 0))
        {
            typeBreakdown[type.DataType] = type.Count;
            typeBreakdown24h[type.DataType] = type.CountLast24Hours;
        }

        var sgStats = Of(SourceDataTypes.Glucose);
        var stateSpanStats = Of(SourceDataTypes.StateSpans);
        var treatments = _sourceData.TreatmentDataTypes.Select(Of).ToList();
        var totalTreatments = treatments.Sum(t => t.Count);
        var firstTreatmentTime = totalTreatments > 0
            ? await GetOldestTreatmentTimestampBySourceAsync(dataSource, cancellationToken)
            : null;

        var held = new DataSourceStats(
            dataSource,
            sgStats.Count,
            sgStats.CountLast24Hours,
            sgStats.Latest,
            sgStats.Oldest,
            totalTreatments,
            treatments.Sum(t => t.CountLast24Hours),
            treatments.Max(t => t.Latest),
            firstTreatmentTime,
            stateSpanStats.Count,
            stateSpanStats.CountLast24Hours,
            stateSpanStats.Latest,
            stateSpanStats.Oldest,
            typeBreakdown,
            typeBreakdown24h,
            stats.Except([sgStats, stateSpanStats, .. treatments]).Max(t => t.Latest)
        );
        return await WithSourcelessRecordsAsync(held, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<DateTime?> GetLatestGlucoseTimestampBySourceAsync(
        string dataSource,
        CancellationToken cancellationToken = default
    )
    {
        var notAfter = DeviceClockSkew.LatestCredible(_time.GetUtcNow().UtcDateTime);
        var sgTimestamp = await _sensorGlucose.GetLatestTimestampAsync(dataSource, notAfter, cancellationToken);
        var mgTimestamp = await _meterGlucose.GetLatestTimestampAsync(dataSource, notAfter, cancellationToken);
        var calTimestamp = await _calibrations.GetLatestTimestampAsync(dataSource, notAfter, cancellationToken);

        return new[] { sgTimestamp, mgTimestamp, calTimestamp }
            .Where(t => t.HasValue)
            .Select(t => t!.Value)
            .DefaultIfEmpty()
            .Max() is var max && max == default ? null : max;
    }

    /// <inheritdoc />
    public async Task<DateTime?> GetOldestGlucoseTimestampBySourceAsync(
        string dataSource,
        CancellationToken cancellationToken = default
    )
    {
        var sgTimestamp = await _sensorGlucose.GetOldestTimestampAsync(dataSource, cancellationToken);
        var mgTimestamp = await _meterGlucose.GetOldestTimestampAsync(dataSource, cancellationToken);
        var calTimestamp = await _calibrations.GetOldestTimestampAsync(dataSource, cancellationToken);

        return new[] { sgTimestamp, mgTimestamp, calTimestamp }
            .Where(t => t.HasValue)
            .Select(t => t!.Value)
            .DefaultIfEmpty()
            .Min() is var min && min == default ? null : min;
    }

    /// <inheritdoc />
    public Task<DateTime?> GetLatestTreatmentTimestampBySourceAsync(
        string dataSource, CancellationToken cancellationToken = default) =>
        _sourceData.LatestTreatmentTimestampAsync(dataSource, cancellationToken);

    /// <inheritdoc />
    public Task<DateTime?> GetOldestTreatmentTimestampBySourceAsync(
        string dataSource, CancellationToken cancellationToken = default) =>
        _sourceData.OldestTreatmentTimestampAsync(dataSource, cancellationToken);
}
