using System.Reflection;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Services;

namespace Nocturne.Connectors.Core.Services;

/// <summary>
///     Provides connector display metadata from ConnectorRegistration attributes.
/// </summary>
public static class ConnectorMetadataService
{
    private static readonly Dictionary<string, ConnectorDisplayInfo> ConnectorsByDataSourceId = new();
    private static readonly Dictionary<string, ConnectorRegistrationAttribute> RegistrationsByConnectorId = new();
    private static readonly Dictionary<string, Type> ConfigurationTypesByConnectorId = new();
    private static readonly Dictionary<string, string> ManufacturersByDataSourceId = new(StringComparer.OrdinalIgnoreCase);
    private static bool _initialized;
    private static readonly Lock Lock = new();

    /// <summary>
    ///     Gets connector display info by DataSource ID (e.g., "dexcom-connector").
    ///     Returns null if the dataSourceId is not from a known connector.
    /// </summary>
    public static ConnectorDisplayInfo? GetByDataSourceId(string? dataSourceId)
    {
        if (string.IsNullOrEmpty(dataSourceId))
            return null;

        EnsureInitialized();

        ConnectorsByDataSourceId.TryGetValue(dataSourceId, out var info);
        return info;
    }

    /// <summary>
    ///     Gets connector display info by Connector ID (name) (e.g., "dexcom").
    ///     Returns null if the connectorId is not found.
    /// </summary>
    public static ConnectorDisplayInfo? GetByConnectorId(string? connectorId)
    {
        if (string.IsNullOrEmpty(connectorId))
            return null;

        EnsureInitialized();

        return ConnectorsByDataSourceId.Values.FirstOrDefault(c =>
            ConnectorNames.Canonical(c.ConnectorName) == ConnectorNames.Canonical(connectorId)
        );
    }

    /// <summary>
    ///     Gets connector registration info by Connector ID (name) (e.g., "dexcom").
    /// </summary>
    public static ConnectorRegistrationAttribute? GetRegistrationByConnectorId(string? connectorId)
    {
        if (string.IsNullOrEmpty(connectorId))
            return null;

        EnsureInitialized();

        RegistrationsByConnectorId.TryGetValue(ConnectorNames.Canonical(connectorId), out var registration);
        return registration;
    }

    /// <summary>
    ///     Gets the configuration type that declares the registration of a connector by Connector ID
    ///     (name) (e.g., "dexcom"). Returns null if the connectorId is not found.
    /// </summary>
    public static Type? GetConfigurationTypeByConnectorId(string? connectorId)
    {
        if (string.IsNullOrEmpty(connectorId))
            return null;

        EnsureInitialized();

        ConfigurationTypesByConnectorId.TryGetValue(ConnectorNames.Canonical(connectorId), out var type);
        return type;
    }

    /// <summary>
    ///     Gets all registered connector display info.
    /// </summary>
    public static IReadOnlyCollection<ConnectorDisplayInfo> GetAll()
    {
        EnsureInitialized();
        return ConnectorsByDataSourceId.Values.ToList().AsReadOnly();
    }

    /// <summary>
    ///     Gets all connectors as AvailableService objects for UI consumption.
    /// </summary>
    public static List<AvailableService> GetAvailableServices()
    {
        EnsureInitialized();
        return ConnectorsByDataSourceId.Values
            .Select(c => c.ToAvailableService())
            .ToList();
    }

    /// <summary>
    ///     How every data source id is named: each registered connector's display name under its
    ///     <see cref="ConnectorRegistrationAttribute.DataSourceId"/> and every
    ///     <see cref="ConnectorRegistrationAttribute.LegacyDataSourceIds"/>, the app brands of
    ///     <see cref="DataSourceNames.Brands"/>, and the kinds of <see cref="DataSourceNames.Kinds"/>.
    ///     Ids are lower case. A connector whose display name is blank is left out, so no id is served with an empty brand.
    /// </summary>
    public static IReadOnlyList<DataSourceLabel> GetDataSourceLabels()
    {
        EnsureInitialized();

        var labels = new Dictionary<string, DataSourceLabel>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in ConnectorsByDataSourceId.Values)
        {
            if (string.IsNullOrWhiteSpace(info.DisplayName))
                continue;

            var legacyIds = RegistrationsByConnectorId[info.ConnectorId].LegacyDataSourceIds;
            foreach (string id in (string[])[info.DataSourceId, .. legacyIds])
                labels[id] = new DataSourceLabel { Id = id.ToLowerInvariant(), BrandName = info.DisplayName };
        }

        foreach (var (id, brand) in DataSourceNames.Brands)
        {
            labels[id] = new DataSourceLabel
            {
                Id = id.ToLowerInvariant(),
                BrandName = brand,
                AppSignatures = DataSourceNames.AppSignatures.GetValueOrDefault(id) ?? [],
            };
        }

        foreach (var (id, kind) in DataSourceNames.Kinds)
            labels[id] = new DataSourceLabel { Id = id.ToLowerInvariant(), Kind = kind };

        return labels.Values.OrderBy(l => l.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    ///     Checks if a dataSourceId is from a connector (vs uploader, manual entry, etc.)
    /// </summary>
    public static bool IsConnectorDataSource(string? dataSourceId)
    {
        if (string.IsNullOrEmpty(dataSourceId))
            return false;

        EnsureInitialized();
        return ConnectorsByDataSourceId.ContainsKey(dataSourceId);
    }

    /// <summary>
    ///     The manufacturer a connector declares for the records it writes under
    ///     <paramref name="dataSourceId"/>, current or legacy
    ///     (<see cref="ConnectorRegistrationAttribute.LegacyDataSourceIds"/>), compared without case.
    ///     Null when the source is not a connector, or its connector carries any manufacturer's data.
    /// </summary>
    public static string? ManufacturerOfDataSource(string? dataSourceId)
    {
        if (string.IsNullOrEmpty(dataSourceId))
            return null;

        EnsureInitialized();
        return ManufacturersByDataSourceId.GetValueOrDefault(dataSourceId);
    }

    private static void EnsureInitialized()
    {
        if (_initialized)
            return;

        lock (Lock)
        {
            if (_initialized)
                return;

            foreach (var assembly in ConnectorAssemblies.Load())
                foreach (var type in assembly.LoadableTypes())
                {
                    var attr = type.GetCustomAttribute<ConnectorRegistrationAttribute>();
                    if (attr == null || string.IsNullOrEmpty(attr.DataSourceId)) continue;
                    var info = new ConnectorDisplayInfo
                    {
                        ConnectorName = attr.ConnectorName,
                        ConnectorId = attr.ConnectorId,
                        DisplayName = attr.DisplayName,
                        DataSourceId = attr.DataSourceId,
                        Icon = attr.Icon,
                        Category = attr.Category,
                        Description = attr.Description,
                        ServiceName = attr.ServiceName,
                        DefaultActiveThresholdMinutes = attr.DefaultActiveThresholdMinutes,
                        DefaultStaleThresholdMinutes = attr.DefaultStaleThresholdMinutes,
                        DocumentationUrl = attr.DocumentationUrl,
                        IsImport = attr.IsImport,
                        KeptOutPurgeClears = attr.KeptOutPurgeClears,
                    };

                    ConnectorsByDataSourceId[attr.DataSourceId] = info;

                    if (attr.Manufacturer is not null)
                        foreach (var id in attr.LegacyDataSourceIds.Prepend(attr.DataSourceId))
                            ManufacturersByDataSourceId[id] = attr.Manufacturer;

                    RegistrationsByConnectorId[attr.ConnectorId] = attr;
                    ConfigurationTypesByConnectorId[attr.ConnectorId] = type;
                }

            _initialized = true;
        }
    }

    /// <summary>
    ///     Connector display information extracted from ConnectorRegistration attribute.
    /// </summary>
    public class ConnectorDisplayInfo
    {
        public string ConnectorName { get; init; } = string.Empty;

        /// <inheritdoc cref="ConnectorRegistrationAttribute.ConnectorId"/>
        public string ConnectorId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string DataSourceId { get; init; } = string.Empty;
        public string Icon { get; init; } = string.Empty;
        public ConnectorCategory Category { get; init; } = ConnectorCategory.Other;
        public string Description { get; init; } = string.Empty;
        public string ServiceName { get; set; } = string.Empty;
        public int DefaultActiveThresholdMinutes { get; init; } = 15;
        public int DefaultStaleThresholdMinutes { get; init; } = 60;

        /// <inheritdoc cref="ConnectorRegistrationAttribute.DocumentationUrl"/>
        public string? DocumentationUrl { get; init; }

        /// <inheritdoc cref="ConnectorRegistrationAttribute.IsImport"/>
        public bool IsImport { get; init; }

        /// <inheritdoc cref="ConnectorRegistrationAttribute.KeptOutPurgeClears"/>
        public ConnectorStateSlots KeptOutPurgeClears { get; init; } = ConnectorStateSlots.Resume;

        /// <summary>
        ///     Converts this connector info to an AvailableService for UI consumption.
        /// </summary>
        public AvailableService ToAvailableService()
        {
            return new AvailableService
            {
                Id = ConnectorName,
                Name = DisplayName,
                Type = Category.ToString().ToLowerInvariant(),
                Description = Description,
                Icon = Icon
            };
        }
    }
}
