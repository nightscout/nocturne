using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nocturne.API.Helpers;
using Nocturne.API.Hubs;
using Nocturne.API.Multitenancy;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Services;
using Nocturne.Infrastructure.Outbound;
using Nocturne.API.Services.Realtime;

namespace Nocturne.API.Services.Connectors;

/// <summary>
/// Domain service for connector configuration management. Stores and retrieves per-tenant connector
/// configuration in the database. Secrets and full addresses are stored encrypted through
/// <see cref="ISecretEncryptionService"/>, apart from the runtime configuration.
/// </summary>
/// <seealso cref="IConnectorConfigurationService"/>
public class ConnectorConfigurationService : IConnectorConfigurationService, IConnectorConfigurationGuard
{
    private readonly IConnectorConfigurationRepository _configurations;
    private readonly ISubjectRepository _subjects;
    private readonly IOAuthGrantRepository _grants;
    private readonly ISecretEncryptionService _encryptionService;
    private readonly ISignalRBroadcastService _broadcastService;
    private readonly IAuditContext _auditContext;
    private readonly ITenantAccessor _tenant;
    private readonly IConfiguration _configuration;
    private readonly IOnlySite _onlySite;
    private readonly PrivateOrigins _privateOrigins;
    private readonly IHostEnvironment _environment;
    private readonly IEnumerable<IConnectorCacheInvalidator> _cacheInvalidators;
    private readonly TimeProvider _time;
    private readonly ILogger<ConnectorConfigurationService> _logger;
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    /// <param name="configurations">The tenant's stored connector configurations, secrets and health.</param>
    /// <param name="subjects">Tells whether the caller is the demo account, and gives the device subject an adopted secret belongs to.</param>
    /// <param name="grants">The stored grants, which a saved Nightscout secret is adopted into.</param>
    /// <param name="encryptionService">Encrypts connector secrets and addresses on save and decrypts them on read.</param>
    /// <param name="broadcastService">Broadcasts each configuration change to connected clients.</param>
    /// <param name="auditContext">Gives the calling subject, which a demo account's write and a secret's adoption are decided on.</param>
    /// <param name="tenant">The tenant of the scope, whose caches a write empties.</param>
    /// <param name="configuration">The application configuration a connector's effective configuration is bound from.</param>
    /// <param name="onlySite">Tells whether the connector starts from <paramref name="configuration"/>.</param>
    /// <param name="privateOrigins">Picks the addresses a platform administrator approves with a save.</param>
    /// <param name="environment">The host environment.</param>
    /// <param name="cacheInvalidators">Each is told the connector and tenant of a written configuration.</param>
    /// <param name="time">The clock an adopted secret's credential is judged live against.</param>
    /// <param name="logger">Logs configuration and secret writes, refusals and unknown connectors.</param>
    public ConnectorConfigurationService(
        IConnectorConfigurationRepository configurations,
        ISubjectRepository subjects,
        IOAuthGrantRepository grants,
        ISecretEncryptionService encryptionService,
        ISignalRBroadcastService broadcastService,
        IAuditContext auditContext,
        ITenantAccessor tenant,
        IConfiguration configuration,
        IOnlySite onlySite,
        PrivateOrigins privateOrigins,
        IHostEnvironment environment,
        IEnumerable<IConnectorCacheInvalidator> cacheInvalidators,
        TimeProvider time,
        ILogger<ConnectorConfigurationService> logger)
    {
        _time = time;
        _configurations = configurations ?? throw new ArgumentNullException(nameof(configurations));
        _subjects = subjects ?? throw new ArgumentNullException(nameof(subjects));
        _grants = grants ?? throw new ArgumentNullException(nameof(grants));
        _encryptionService = encryptionService;
        _broadcastService = broadcastService;
        _auditContext = auditContext;
        _tenant = tenant;
        _configuration = configuration;
        _onlySite = onlySite;
        _privateOrigins = privateOrigins;
        _environment = environment;
        _cacheInvalidators = cacheInvalidators;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<ConnectorConfigurationResponse?> GetConfigurationAsync(
        string connectorName,
        CancellationToken ct = default) =>
        (await GetStoredAsync(connectorName, ct))?.Response;

    /// <inheritdoc />
    public async Task<StoredConnectorConfiguration?> GetStoredAsync(
        string connectorName,
        CancellationToken ct = default)
    {
        var entity = await _configurations.FindAsync(connectorName, ct);

        if (entity == null)
        {
            _logger.LogDebug("No configuration found for connector {ConnectorName}", LogText.Sanitize(connectorName));
            return null;
        }

        return StoredOf(entity);
    }

    private StoredConnectorConfiguration StoredOf(ConnectorConfigurationRecord entity)
    {
        var response = ResponseOf(entity);
        var ciphertexts = response.UnreadableAddresses.Count == 0
            ? new Dictionary<string, string>()
            : SecretMap.Parse(entity.EncryptedAddressesJson);
        return new StoredConnectorConfiguration(
            response,
            response.UnreadableAddresses.Where(ciphertexts.ContainsKey)
                .Select(key => new UnreadableAddress(key, ciphertexts[key])).ToList(),
            entity.HoldsSecrets);
    }

    private ConnectorConfigurationResponse ResponseOf(ConnectorConfigurationRecord entity)
    {
        var addresses = ConnectorAddresses.Of(entity.ConnectorName);
        var configuration = ConnectorAddressStore.Reveal(
            _encryptionService, addresses, entity.ConfigurationJson, entity.EncryptedAddressesJson, out var unreadable);
        return new ConnectorConfigurationResponse
        {
            ConnectorName = entity.ConnectorName,
            Configuration = configuration,
            UnreadableAddresses = unreadable,
            ApprovedOrigins = ApprovedAddresses.Among(entity.VendorStateJson, addresses.Named(configuration).Values),
            SchemaVersion = entity.SchemaVersion,
            IsActive = ConnectorEnabledKey.IsEnabled(entity.ConfigurationJson),
            LastModified = entity.LastModified,
            ModifiedBy = entity.ModifiedBy,
            LastSyncAttempt = entity.LastSyncAttempt,
            LastSuccessfulSync = entity.LastSuccessfulSync,
            LastErrorMessage = entity.LastErrorMessage,
            LastErrorReason = entity.LastErrorReason,
            LastErrorRead = entity.LastErrorRead,
            LastErrorAt = entity.LastErrorAt,
            IsHealthy = entity.IsHealthy
        };
    }

    /// <summary>
    /// Refuses a write from a demo tenant's shared visitor account.
    /// </summary>
    /// <remarks>
    /// Guarded on the asset rather than only on the controllers that reach it. Connector
    /// configuration names a host the server will fetch from, and <c>GET</c> returns it in the
    /// clear to any member — and every demo visitor is the same member. Gating controllers missed
    /// <c>CareLinkConnectController</c>, which writes the visitor's real CareLink username and
    /// country here after a Medtronic sign-in: a real person's health-account identifier, handed
    /// to every later visitor, with their CGM data pulled into the shared tenant. Anything that
    /// writes connector configuration in future is covered without needing to remember an
    /// attribute. Applied to every write method on
    /// <see cref="Nocturne.Core.Contracts.Connectors.IConnectorConfigurationService"/> —
    /// <c>SaveConfigurationAsync</c>, <c>SaveConfigurationUnchangedAsync</c>, <c>SaveConfigurationWithSecretsAsync</c>,
    /// <c>SaveSecretsAsync</c>, <c>SaveRuntimeSecretsAsync</c>, <c>SetActiveAsync</c> and
    /// <c>DeleteConfigurationAsync</c>. Enabling a connector or deleting its configuration are as much a
    /// shared-account concern as writing a URL is.
    /// <para>
    /// The subject comes from <see cref="IAuditContext"/>, which
    /// <c>AuditContextMiddleware</c> populates from the request's auth context. A caller with no
    /// subject (instance key, background work) is not a demo visitor and is left alone.
    /// </para>
    /// </remarks>
    /// <exception cref="UnauthorizedAccessException">The caller is the demo visitor account.</exception>
    private async Task EnsureNotDemoSubjectAsync(string connectorName, CancellationToken ct)
    {
        if (_auditContext.SubjectId is not { } subjectId)
            return;

        if (await _subjects.IsDemoSubjectAsync(subjectId, ct) is not true)
            return;

        _logger.LogWarning(
            "Refusing to write {ConnectorName} configuration: the caller is the shared demo account",
            LogText.Sanitize(connectorName));

        throw new UnauthorizedAccessException(
            "The demo account cannot change connector configuration.");
    }

    /// <inheritdoc />
    public async Task<StoredConnectorConfiguration> SaveConfigurationAsync(
        string connectorName,
        JsonDocument configuration,
        string? modifiedBy = null,
        IReadOnlyCollection<UnreadableAddress>? carried = null,
        IReadOnlyCollection<string>? approvedOrigins = null,
        CancellationToken ct = default) =>
        (await SaveConfigurationAsync(connectorName, configuration, carried, approvedOrigins, modifiedBy, async (name, json, addresses) =>
            await _configurations.SaveConfigurationAsync(name, json, addresses, modifiedBy, ct), ct))!;

    /// <inheritdoc />
    public Task<StoredConnectorConfiguration?> SaveConfigurationUnchangedAsync(
        string connectorName,
        JsonDocument configuration,
        StoredConnectorConfiguration? read,
        string? modifiedBy,
        IReadOnlyCollection<UnreadableAddress>? carried,
        IReadOnlyCollection<string>? approvedOrigins,
        CancellationToken ct) =>
        SaveConfigurationAsync(connectorName, configuration, carried, approvedOrigins, modifiedBy, (name, json, addresses) =>
            _configurations.SaveConfigurationUnchangedAsync(
                name, json, addresses, modifiedBy, read?.Response.LastModified, ct), ct);

    private async Task<StoredConnectorConfiguration?> SaveConfigurationAsync(
        string connectorName,
        JsonDocument configuration,
        IReadOnlyCollection<UnreadableAddress>? carried,
        IReadOnlyCollection<string>? approvedOrigins,
        string? modifiedBy,
        Func<string, string, string?, Task<ConnectorConfigurationRecord?>> save,
        CancellationToken ct)
    {
        await EnsureNotDemoSubjectAsync(connectorName, ct);

        var canonicalName = ConnectorNames.Canonical(connectorName);
        var (configJson, encryptedAddressesJson) =
            ConnectorAddressStore.Seal(_encryptionService, ConnectorAddresses.Of(canonicalName), configuration, carried);

        await StoreReadingAsync(canonicalName, configJson, ct);
        var stored = await WriteDocumentAsync(
            canonicalName, () => save(canonicalName, configJson, encryptedAddressesJson), approvedOrigins);
        if (stored is null)
            return null;

        _logger.LogInformation("Saved configuration for connector {ConnectorName}", LogText.Sanitize(connectorName));
        await AnnounceSavedConfigurationAsync(canonicalName, modifiedBy);
        return stored;
    }

    /// <inheritdoc />
    public async Task SaveConfigurationWithSecretsAsync(
        string connectorName,
        JsonDocument configuration,
        Dictionary<string, string> secrets,
        string? modifiedBy,
        CancellationToken ct = default)
    {
        await EnsureNotDemoSubjectAsync(connectorName, ct);

        var canonicalName = ConnectorNames.Canonical(connectorName);
        var (configJson, encryptedAddressesJson) =
            ConnectorAddressStore.Seal(_encryptionService, ConnectorAddresses.Of(canonicalName), configuration, carried: null);
        var secretsJson = EncryptedJson(secrets);

        await StoreReadingAsync(canonicalName, configJson, ct);
        await WriteDocumentAsync(
            canonicalName,
            async () => await _configurations.SaveConfigurationWithSecretsAsync(
                canonicalName, configJson, encryptedAddressesJson, secretsJson, modifiedBy, ct),
            approvedOrigins: null);
        _logger.LogInformation("Saved configuration and secrets for connector {ConnectorName}", connectorName);
        await AnnounceSavedConfigurationAsync(canonicalName, modifiedBy);
    }

    /// <summary>
    /// Stores how the connector reads its source under the settings that a save is about to replace with
    /// <paramref name="configJson"/>, when that asks for another way and the syncs so far have not stored it
    /// (<see cref="ConnectorVendorStateKeys.ReadMode"/>). Settings that no sync used say nothing about the records: the
    /// first sync judges those.
    /// </summary>
    private async Task StoreReadingAsync(string connectorName, string configJson, CancellationToken ct)
    {
        if (ConnectorMetadataService.GetConfigurationTypeByConnectorId(connectorName) is not { } configType
            || Activator.CreateInstance(configType) is not BaseConnectorConfiguration settings || settings.AskedReading() is null
            || await _configurations.FindAsync(connectorName, ct) is not { } stored
            || stored is { LastSyncAttempt: null, LastSuccessfulSync: null, ResumeStateJson: null }
            || await _configurations.GetVendorStateAsync(connectorName, ConnectorVendorStateKeys.ReadMode, ct) is not null
            || (await BindStoredAsync(stored, configType, connectorName, ct))?.AskedReading() is not { } reading)
            return;

        var next = await BindStoredAsync(stored with { ConfigurationJson = configJson }, configType, connectorName, ct);
        if (!JsonNode.DeepEquals(reading, next?.AskedReading()))
            await _configurations.SetVendorStateAsync(connectorName, ConnectorVendorStateKeys.ReadMode, reading, ct);
    }

    /// <summary>
    /// Runs a person's <paramref name="write"/> of a whole configuration document and, for a platform administrator,
    /// stores the approvals before the caches are told, so the sync they start may already use them.
    /// </summary>
    private async Task<StoredConnectorConfiguration?> WriteDocumentAsync(
        string canonicalName, Func<Task<ConnectorConfigurationRecord?>> write, IReadOnlyCollection<string>? approvedOrigins)
    {
        StoredConnectorConfiguration? stored = null;
        await WriteAsync(canonicalName, write, async written =>
        {
            stored = StoredOf(written);
            if (_auditContext.IsPlatformAdmin)
                await ApproveAddressesAsync(stored.Response, approvedOrigins ?? [], CancellationToken.None);
        });
        return stored;
    }

    private Task AnnounceSavedConfigurationAsync(string canonicalName, string? modifiedBy) =>
        _broadcastService.BroadcastConfigChangeAsync(new ConfigurationChangeEvent
        {
            ConnectorName = canonicalName,
            ChangeType = "updated",
            ModifiedBy = modifiedBy
        });

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetOriginsToApproveAsync(
        string connectorName, JsonDocument configuration, StoredConnectorConfiguration? stored, CancellationToken ct)
    {
        if (!_auditContext.IsPlatformAdmin)
            return [];

        var open = OriginsOf(connectorName, configuration)
            .Except(stored?.Response.ApprovedOrigins ?? [], StringComparer.OrdinalIgnoreCase)
            .ToList();
        return open.Count == 0 || await _onlySite.IsAsync(ct) ? [] : await _privateOrigins.AmongAsync(open, ct);
    }

    private static IEnumerable<string> OriginsOf(string connectorName, JsonDocument configuration) =>
        ApprovedAddresses.Origins(ConnectorAddresses.Of(connectorName).Named(configuration).Values);

    private async Task ApproveAddressesAsync(
        ConnectorConfigurationResponse saved, IReadOnlyCollection<string> approvedOrigins, CancellationToken ct)
    {
        var added = OriginsOf(saved.ConnectorName, saved.Configuration)
            .Except(saved.ApprovedOrigins, StringComparer.OrdinalIgnoreCase)
            .Intersect(ApprovedAddresses.Origins(approvedOrigins), StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> approved = [.. saved.ApprovedOrigins, .. await _privateOrigins.AmongAsync(added, ct)];
        if (await _configurations.SetVendorStateAsync(
                saved.ConnectorName, ConnectorVendorStateKeys.ApprovedAddresses, ApprovedAddresses.ToStore(approved), ct))
            saved.ApprovedOrigins = approved;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetGuardedRefusalsAsync(
        string connectorName,
        JsonDocument configuration,
        StoredConnectorConfiguration? stored,
        CancellationToken ct)
    {
        if (await GuardBaselineAsync(connectorName, ct) is not { } baseline)
            return [DelegatedConfigurationGuard.WholeConfiguration];

        return DelegatedConfigurationGuard.RefusedKeys(
            baseline, stored?.Response.Configuration, configuration, stored?.HoldsStoredSecret ?? false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetGuardedKeysAsync(
        string connectorName, StoredConnectorConfiguration stored, CancellationToken ct)
    {
        if (await GuardBaselineAsync(connectorName, ct) is not { } baseline)
            return [];

        return DelegatedConfigurationGuard.LockedKeys(baseline, stored.Response.Configuration, stored.HoldsStoredSecret);
    }

    /// <inheritdoc />
    public async Task<bool> IsGuardedByTheInstanceAsync(string connectorName, CancellationToken ct) =>
        await GuardBaselineAsync(connectorName, ct) is { } baseline && DelegatedConfigurationGuard.Carries(baseline);

    /// <summary>
    /// What <see cref="DelegatedConfigurationGuard"/> judges a save against, or null for an unknown
    /// connector. The document is bound over <see cref="InstanceBaselineAsync"/>, as the tenant's connector is, so a secret or a record sink the instance turns on counts.
    /// </summary>
    private async Task<BaseConnectorConfiguration?> GuardBaselineAsync(string connectorName, CancellationToken ct) =>
        ConnectorMetadataService.GetConfigurationTypeByConnectorId(connectorName) is { } configType
            ? await InstanceBaselineAsync(configType, connectorName, ct)
            : null;

    /// <inheritdoc />
    public async Task<bool> LeavesOutInstanceSettingsAsync(CancellationToken ct = default) => !await _onlySite.IsAsync(ct);

    /// <inheritdoc />
    public async Task<ConnectorSecretsSaveResult> SaveSecretsAsync(
        string connectorName,
        Dictionary<string, string> secrets,
        string? modifiedBy,
        ConnectorSecretSaver? saver,
        CancellationToken ct = default)
    {
        var canonicalName = ConnectorNames.Canonical(connectorName);
        await EnsureNotDemoSubjectAsync(connectorName, ct);
        var secretsJson = EncryptedJson(secrets);
        await WriteAsync(canonicalName, async () => await _configurations.SaveSecretsAsync(canonicalName, secretsJson, modifiedBy, ct));
        _logger.LogInformation("Saved secrets for connector {ConnectorName}", LogText.Sanitize(connectorName));

        var result = await TryCreateLegacyGrantAsync(connectorName, secrets, saver, ct);

        // Broadcast secrets update (note: doesn't reveal actual secrets)
        await _broadcastService.BroadcastConfigChangeAsync(new ConfigurationChangeEvent
        {
            ConnectorName = canonicalName,
            ChangeType = "secrets_updated",
            ModifiedBy = modifiedBy
        });
        return result;
    }

    /// <inheritdoc />
    public async Task<bool> SaveRuntimeSecretsAsync(
        string connectorName,
        IReadOnlyDictionary<string, string> readSecrets,
        Dictionary<string, string> secrets,
        CancellationToken ct = default)
    {
        await EnsureMayWriteSecretsAsync(connectorName, ct);
        var canonicalName = ConnectorNames.Canonical(connectorName);
        if (await _configurations.FindAsync(canonicalName, ct) is not { } entity)
            return false;

        // Compared as values, since each encryption of one value gives another ciphertext.
        var stored = SecretsOf(entity);
        if (ConnectorSecretExtensions.SameSecrets(stored, secrets))
            return true;

        if (!ConnectorSecretExtensions.SameSecrets(stored, readSecrets)
            || !await _configurations.ReplaceSecretsAsync(
                canonicalName, entity.SecretsJson, EncryptedJson(secrets), IConnectorConfigurationService.RuntimeModifiedBy, ct))
            return false;

        _logger.LogInformation("Saved secrets for connector {ConnectorName}", connectorName);
        return true;
    }

    private async Task EnsureMayWriteSecretsAsync(string connectorName, CancellationToken ct)
    {
        await EnsureNotDemoSubjectAsync(connectorName, ct);

        if (!_encryptionService.IsConfigured)
            throw new SecretEncryptionNotConfiguredException();
    }

    private string EncryptedJson(Dictionary<string, string> secrets) =>
        _encryptionService.IsConfigured
            ? JsonSerializer.Serialize(_encryptionService.EncryptSecrets(secrets), _jsonOptions)
            : throw new SecretEncryptionNotConfiguredException();

    /// <summary>Whether saving secrets on <paramref name="connectorName"/> can adopt one as a working api-secret credential.</summary>
    public static bool AdoptsSecret(string connectorName) =>
        connectorName.Equals("nightscout", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The Nightscout API secret a save would adopt as a working api-secret credential, or null
    /// when it adopts none. The key is the <c>ApiSecret</c> connector property in either casing.
    /// </summary>
    public static string? AdoptedSecret(string connectorName, IReadOnlyDictionary<string, string> secrets)
    {
        if (!AdoptsSecret(connectorName))
            return null;

        if (!secrets.TryGetValue("ApiSecret", out var apiSecret)
            && !secrets.TryGetValue("apiSecret", out apiSecret))
            return null;

        return string.IsNullOrWhiteSpace(apiSecret) ? null : apiSecret;
    }

    /// <summary>
    /// When a Nightscout connector's API secret is saved, creates a DirectGrant with the
    /// SHA-1 hash of the secret so that legacy uploaders authenticated via the old
    /// <c>api-secret</c> header continue to work without reconfiguration. The grant is a device
    /// credential of the saver's maker, and stops when their access ends. A secret a live
    /// credential already holds is not adopted again: that credential governs, and the result says
    /// when it stops. One that has stopped or been revoked no longer holds the secret. A saver who
    /// may not adopt (<see cref="ConnectorSecretSaver.MayAdopt"/>), or who was removed before the
    /// credential was stored (<see cref="MemberAccessChangedException"/>), touches no credential at all.
    /// </summary>
    private async Task<ConnectorSecretsSaveResult> TryCreateLegacyGrantAsync(
        string connectorName,
        Dictionary<string, string> secrets,
        ConnectorSecretSaver? saver,
        CancellationToken ct)
    {
        if (AdoptedSecret(connectorName, secrets) is not { } apiSecret)
            return new ConnectorSecretsSaveResult();

        // Adopting a credential is a person's decision, made by saving it from the connector page;
        // a job that writes the connector's secrets on its own does not hand out a working key.
        if (saver is null)
        {
            _logger.LogWarning("Not adopting the Nightscout API secret: no authenticated subject saved it");
            return new ConnectorSecretsSaveResult();
        }

        if (saver is not { MayAdopt: true, Maker: { } maker })
            return new ConnectorSecretsSaveResult { NotAdopted = true };

        // SHA-1 is required here: the Nightscout `api-secret` protocol hashes the secret
        // with SHA-1, so legacy clients (xDrip, etc.) send that hash and we must match it.
        var sha1Hash = HashUtils.Sha1Hex(apiSecret);

        if (await _grants.FindLiveLegacySecretAsync(sha1Hash, _time.GetUtcNow().UtcDateTime, ct) is { } holder)
        {
            _logger.LogDebug("A live grant already holds the Nightscout API secret, skipping creation");
            return new ConnectorSecretsSaveResult { SecretAlreadyInUse = true, SecretInUseStopsAt = holder.ExpiresAt };
        }

        // A site's secret, not the saver's: see ISubjectRepository.FindDeviceSubjectAsync.
        Guid grantId;
        try
        {
            grantId = await _grants.AdoptMadeCredentialAsync(
                new AdoptedLegacyCredential(
                    await _subjects.EnsureDeviceSubjectAsync(ct),
                    "Nightscout (migrated)",
                    [Scope.HealthReadWrite],
                    LegacySecretHash: sha1Hash),
                maker,
                ct);
        }
        catch (MemberAccessChangedException)
        {
            return new ConnectorSecretsSaveResult { NotAdopted = true };
        }

        _logger.LogInformation("Created legacy DirectGrant {GrantId} for Nightscout migration", grantId);
        return new ConnectorSecretsSaveResult();
    }

    /// <inheritdoc />
    public async Task<Dictionary<string, string>> GetSecretsAsync(
        string connectorName,
        CancellationToken ct = default)
    {
        if (!_encryptionService.IsConfigured)
        {
            _logger.LogWarning("Secret encryption not configured, returning empty secrets for {ConnectorName}", LogText.Sanitize(connectorName));
            return new Dictionary<string, string>();
        }

        var entity = await _configurations.FindAsync(connectorName, ct);

        return entity is null ? new Dictionary<string, string>() : SecretsOf(entity);
    }

    private Dictionary<string, string> SecretsOf(ConnectorConfigurationRecord entity) =>
        entity.HoldsSecrets
            ? _encryptionService.DecryptSecrets(SecretMap.Parse(entity.SecretsJson))
            : new Dictionary<string, string>();

    /// <inheritdoc />
    public Task<JsonDocument> GetSchemaAsync(string connectorName, CancellationToken ct = default)
    {
        var connectorInfo = ConnectorMetadataService.GetByConnectorId(connectorName);
        if (connectorInfo == null)
        {
            _logger.LogWarning("Unknown connector {ConnectorName}, returning empty schema", LogText.Sanitize(connectorName));
            return Task.FromResult(JsonDocument.Parse("{}"));
        }

        // Find the configuration class type
        var configType = ConnectorMetadataService.GetConfigurationTypeByConnectorId(connectorName);
        if (configType == null)
        {
            _logger.LogWarning("Could not find configuration type for connector {ConnectorName}", LogText.Sanitize(connectorName));
            return Task.FromResult(JsonDocument.Parse("{}"));
        }

        var schema = GenerateSchemaFromType(configType);
        return Task.FromResult(schema);
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, Type>?> GetBoundKeysAsync(string connectorName, CancellationToken ct = default)
    {
        var configType = ConnectorMetadataService.GetConfigurationTypeByConnectorId(connectorName);
        return Task.FromResult<IReadOnlyDictionary<string, Type>?>(configType is null ? null : ConnectorConfigurationBinder.BoundKeyTypes(configType));
    }

    private static string[] StoredSecretNames(string? secretsJson) =>
        SecretMap
            .Parse(secretsJson)
            .Where(secret => !string.IsNullOrEmpty(secret.Value))
            .Select(secret => secret.Key)
            .ToArray();

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConnectorStatusInfo>> GetAllConnectorStatusAsync(CancellationToken ct = default)
    {
        var allConnectors = ConnectorMetadataService.GetAll();
        var dbConfigsList = await _configurations.ListAsync(ct);
        var dbConfigs = dbConfigsList.ToDictionary(
            c => c.ConnectorName,
            StringComparer.OrdinalIgnoreCase);

        var result = new List<ConnectorStatusInfo>();

        foreach (var connector in allConnectors)
        {
            var hasDbConfig = dbConfigs.TryGetValue(connector.ConnectorName, out var dbConfig);

            var isEnabled = hasDbConfig && ConnectorEnabledKey.IsEnabled(dbConfig!.ConfigurationJson);

            var status = new ConnectorStatusInfo
            {
                ConnectorName = connector.ConnectorName.ToLowerInvariant(),
                IsEnabled = isEnabled,
                HasDatabaseConfig = hasDbConfig,
                HasSecrets = hasDbConfig && dbConfig!.HoldsSecrets,
                StoredSecrets = hasDbConfig ? StoredSecretNames(dbConfig!.SecretsJson) : [],
                LastModified = hasDbConfig ? dbConfig!.LastModified : null
            };

            result.Add(status);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task SetActiveAsync(
        string connectorName,
        bool isActive,
        string? modifiedBy = null,
        CancellationToken ct = default)
    {
        await EnsureNotDemoSubjectAsync(connectorName, ct);

        var canonicalName = ConnectorNames.Canonical(connectorName);
        await WriteAsync(canonicalName, async () => await _configurations.SetActiveAsync(canonicalName, isActive, modifiedBy, ct));
        _logger.LogInformation("Set connector {ConnectorName} active={IsActive}", LogText.Sanitize(connectorName), isActive);

        // Broadcast enable/disable change
        await _broadcastService.BroadcastConfigChangeAsync(new ConfigurationChangeEvent
        {
            ConnectorName = canonicalName,
            ChangeType = isActive ? "enabled" : "disabled",
            ModifiedBy = modifiedBy
        });
    }

    /// <summary>
    /// Runs a person's <paramref name="write"/> of the connector's configuration, ends the
    /// <see cref="ConnectorSignInHold"/> it answers, marks the notice about it as answered
    /// (<see cref="ConnectorSignInNotices"/>), and does what <paramref name="then"/> adds. The write is stored by then,
    /// so a caller who leaves must not stop any of it. A connector's own write during a run
    /// (<see cref="SaveRuntimeSecretsAsync"/>) does not come here.
    /// </summary>
    private Task WriteAsync(
        string canonicalName,
        Func<Task<ConnectorConfigurationRecord?>> write,
        Func<ConnectorConfigurationRecord, Task>? then = null) =>
        _cacheInvalidators.InvalidateAfterAsync(canonicalName, _tenant.TenantId, async () =>
        {
            if (await write() is not { } written)
                return false;

            if (written.VendorStateJson?.Contains(ConnectorVendorStateKeys.SignInHold, StringComparison.Ordinal) == true)
                await _configurations.RemoveVendorStateAsync(
                    canonicalName, ConnectorVendorStateKeys.SignInHold, CancellationToken.None);
            await AnswerSignInNoticeAsync(written);
            if (then is not null)
                await then(written);
            return true;
        });

    private async Task AnswerSignInNoticeAsync(ConnectorConfigurationRecord written)
    {
        try
        {
            await ConnectorSignInNotices.AnsweredAsync(_configurations, written, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not mark the sign-in notice of {ConnectorName} as answered", written.ConnectorName);
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteConfigurationAsync(string connectorName, CancellationToken ct = default)
    {
        await EnsureNotDemoSubjectAsync(connectorName, ct);

        var canonicalName = ConnectorNames.Canonical(connectorName);
        var entity = await _cacheInvalidators.InvalidateAfterAsync(
            canonicalName, _tenant.TenantId, () => _configurations.DeleteAsync(canonicalName, ct));

        if (entity == null)
        {
            return false;
        }

        _logger.LogInformation("Deleted configuration for connector {ConnectorName}", LogText.Sanitize(connectorName));

        // Broadcast deletion
        await _broadcastService.BroadcastConfigChangeAsync(new ConfigurationChangeEvent
        {
            ConnectorName = canonicalName,
            ChangeType = "deleted"
        });

        return true;
    }

    /// <inheritdoc />
    public async Task<bool> AcceptOtherPersonAsync(string connectorName, string personId, CancellationToken ct = default)
    {
        await EnsureNotDemoSubjectAsync(connectorName, ct);

        var name = ConnectorNames.Canonical(connectorName);
        var kept = FollowedPerson.FromStored(
            await _configurations.GetVendorStateAsync(name, FollowedPerson.VendorStateKey, ct));
        if (kept?.Other is not { } other || other.Id != personId)
            return false;

        await _cacheInvalidators.InvalidateAfterAsync(name, _tenant.TenantId, () => _configurations.SetVendorStateAsync(
            name, FollowedPerson.VendorStateKey, JsonSerializer.SerializeToNode(new FollowedPerson(other, null))!, ct));
        _logger.LogInformation("Connector {ConnectorName} stores the data of the person its account lists now", LogText.Sanitize(name));
        return true;
    }

    /// <inheritdoc />
    public async Task<Dictionary<string, object?>?> GetEffectiveConfigurationAsync(
        string connectorName,
        CancellationToken ct = default)
    {
        var configType = ConnectorMetadataService.GetConfigurationTypeByConnectorId(connectorName);
        if (configType == null)
        {
            _logger.LogWarning("Unknown connector {ConnectorName} for effective config", LogText.Sanitize(connectorName));
            return null;
        }

        if (await InstanceBaselineAsync(configType, connectorName, ct) is not { } config)
        {
            _logger.LogWarning("Could not create configuration for connector {ConnectorName}", LogText.Sanitize(connectorName));
            return null;
        }

        return GetEffectiveConfiguration(config);
    }

    /// <inheritdoc />
    public async Task<ConnectorHistoryReach?> GetHistoryReachAsync(string connectorName, CancellationToken ct = default) =>
        (await StoredConfigurationAsync(connectorName, ct))?.HistoryReach();

    /// <inheritdoc />
    public async Task<bool> NoProfileCameAsync(string connectorName, CancellationToken ct = default) =>
        await _configurations.GetVendorStateAsync(connectorName, ConnectorVendorStateKeys.ProfileCame, ct) is JsonValue stored
        && stored.TryGetValue<bool>(out var came)
        && !came
        && (await StoredConfigurationAsync(connectorName, ct))?.IsDataTypeEnabled(SyncDataType.Profiles) == true;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ConnectorTimelineReader>> GetTimelineReadersAsync(DateTime now, CancellationToken ct = default)
    {
        var readers = new List<ConnectorTimelineReader>();
        foreach (var entity in await _configurations.ListAsync(ct))
        {
            if (ConnectorMetadataService.GetConfigurationTypeByConnectorId(entity.ConnectorName) is not { } configType
                || ConnectorMetadataService.GetRegistrationByConnectorId(entity.ConnectorName) is not { } registration
                || await BindStoredAsync(entity, configType, entity.ConnectorName, ct) is not { Enabled: true } config
                || !registration.SupportedDataTypes.Any(config.IsDataTypeEnabled)
                || config.TimelineReadFrom(now) is not { } from)
                continue;

            readers.Add(new ConnectorTimelineReader(registration.ConnectorId, registration.DisplayName, from));
        }

        return readers;
    }

    /// <summary>
    /// The tenant's stored configuration bound over the instance's settings as a run binds it, with no
    /// secret or address read; null when the tenant stores none or the connector is unknown. A stored
    /// document that is not a JSON object reads as a disabled connector, as the loader stops syncing it.
    /// </summary>
    private async Task<BaseConnectorConfiguration?> StoredConfigurationAsync(string connectorName, CancellationToken ct)
    {
        var configType = ConnectorMetadataService.GetConfigurationTypeByConnectorId(connectorName);
        if (configType is null)
            return null;

        var entity = await _configurations.FindAsync(connectorName, ct);
        if (entity is null || await BindStoredAsync(entity, configType, connectorName, ct) is not { } config)
            return null;

        config.GoOnReading(entity.VendorStateJson is { } state ? JsonNode.Parse(state)?[ConnectorVendorStateKeys.ReadMode] : null);
        return config;
    }

    private async Task<BaseConnectorConfiguration?> BindStoredAsync(
        ConnectorConfigurationRecord entity, Type configType, string connectorName, CancellationToken ct)
    {
        if (await InstanceBaselineAsync(configType, connectorName, ct) is not { } config)
            return null;

        using var stored = JsonDocument.Parse(entity.ConfigurationJson);
        if (stored.RootElement.ValueKind == JsonValueKind.Object)
            ConnectorConfigurationBinder.ApplyJsonToConfig(stored, config);
        else
            config.Enabled = false;

        return config;
    }

    /// <summary>
    /// A new <paramref name="configType"/> bound over the instance's own settings
    /// (<c>CONNECT_{PREFIX}_*</c>), which the connector of the server's only site starts from. With
    /// <see cref="LeavesOutInstanceSettingsAsync"/> only their on/off switch counts. Null when the type cannot be created.
    /// </summary>
    private async Task<BaseConnectorConfiguration?> InstanceBaselineAsync(Type configType, string connectorName, CancellationToken ct)
    {
        if (Activator.CreateInstance(configType) is not BaseConnectorConfiguration baseline)
            return null;

        var bindingName = configType.GetCustomAttribute<ConnectorRegistrationAttribute>()?.ConnectorName ?? connectorName;
        if (await LeavesOutInstanceSettingsAsync(ct))
        {
            baseline.Enabled = _configuration.ConnectorEnabled(bindingName) ?? baseline.Enabled;
            return baseline;
        }

        // The settings it cannot read were logged when the connector was installed at startup.
        _ = _configuration.BindConnectorConfiguration(baseline, bindingName);
        return baseline;
    }

    /// <summary>
    /// Generates a JSON Schema from a configuration type based on attributes.
    /// Includes default values and environment variable names for UI display.
    /// </summary>
    internal static JsonDocument GenerateSchemaFromType(Type configType)
    {
        var properties = new Dictionary<string, object>();
        var required = new List<string>();
        var secrets = new List<string>();

        // A type that cannot be instantiated still has a schema, without defaults.
        object? defaultInstance = null;
        try
        {
            defaultInstance = Activator.CreateInstance(configType);
        }
        catch (TargetInvocationException)
        {
            defaultInstance = null;
        }
        catch (MemberAccessException)
        {
            defaultInstance = null;
        }

        var allProps = configType.GetProperties(BindingFlags.Public | BindingFlags.Instance);

        // Get connector registration for environment variable prefix (used by ConnectorPropertyAttribute)
        var registration = configType.GetCustomAttribute<ConnectorRegistrationAttribute>();
        var envPrefix = registration?.EnvironmentPrefix;
        var supportedDataTypes = registration?.SupportedDataTypes ?? [SyncDataType.Glucose];

        foreach (var property in allProps)
        {
            var connectorPropAttr = property.GetCustomAttribute<ConnectorPropertyAttribute>();
            if (connectorPropAttr == null)
                continue;

            // Skip sync toggle properties for data types this connector doesn't support
            if (ConnectorSyncToggles.ByPropertyKey.TryGetValue(connectorPropAttr.Key, out var gatedDataType)
                && !supportedDataTypes.Contains(gatedDataType))
                continue;

            var propName = ToCamelCase(connectorPropAttr.GetKeyName());

            // Handle secret fields - include in schema and mark as secret
            if (connectorPropAttr.Secret)
            {
                secrets.Add(propName);

                var secretSchema = new Dictionary<string, object>
                {
                    ["type"] = "string",
                    ["x-secret"] = true
                };

                if (connectorPropAttr.Hidden)
                {
                    secretSchema["x-hidden"] = true;
                }

                if (ConnectorSignInHold.SignInKeys.Contains(connectorPropAttr.Key))
                {
                    secretSchema["x-signsIn"] = true;
                }

                if (!string.IsNullOrEmpty(envPrefix))
                {
                    secretSchema["x-envVar"] = connectorPropAttr.GetFullEnvVarName(envPrefix);
                }

                if (connectorPropAttr.Required)
                {
                    required.Add(propName);
                }

                properties[propName] = secretSchema;
                continue;
            }

            // Get default value from instance
            object? defaultValue = null;
            if (defaultInstance != null && !TryGetValue(property, defaultInstance, out defaultValue))
                continue;

            var propertySchema = GeneratePropertySchema(
                property.PropertyType, connectorPropAttr, envPrefix, defaultValue);

            if (DelegatedConfigurationGuard.ChoosesDestination(property))
            {
                propertySchema[ConnectorAddresses.SchemaMarker] = true;
            }

            properties[propName] = propertySchema;

            if (connectorPropAttr.Required)
            {
                required.Add(propName);
            }
        }

        var schema = new Dictionary<string, object>
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["type"] = "object",
            ["properties"] = properties
        };

        if (required.Count > 0)
        {
            schema["required"] = required;
        }

        if (secrets.Count > 0)
        {
            schema["secrets"] = secrets;
        }

        var json = JsonSerializer.Serialize(schema, _jsonOptions);
        return JsonDocument.Parse(json);
    }

    /// <summary>Reads a property whose getter may throw; such a property has no value to show.</summary>
    private static bool TryGetValue(PropertyInfo property, object instance, out object? value)
    {
        try
        {
            value = property.GetValue(instance);
            return true;
        }
        catch (TargetInvocationException)
        {
            value = null;
            return false;
        }
        catch (InvalidOperationException)
        {
            value = null;
            return false;
        }
    }

    internal static Dictionary<string, object?> GetEffectiveConfiguration(IConnectorConfiguration config)
    {
        var result = new Dictionary<string, object?>();
        var configType = config.GetType();
        var registration = configType.GetCustomAttribute<ConnectorRegistrationAttribute>();
        var supportedDataTypes = registration?.SupportedDataTypes ?? [SyncDataType.Glucose];

        foreach (var property in configType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var connectorPropAttr = property.GetCustomAttribute<ConnectorPropertyAttribute>();
            if (connectorPropAttr == null)
                continue;

            if (connectorPropAttr.Secret)
                continue;

            // Skip sync toggle properties for data types this connector doesn't support
            if (ConnectorSyncToggles.ByPropertyKey.TryGetValue(connectorPropAttr.Key, out var gatedDataType)
                && !supportedDataTypes.Contains(gatedDataType))
                continue;

            if (!TryGetValue(property, config, out var value))
                continue;

            if (value != null && property.PropertyType.IsEnum)
            {
                value = value.ToString();
            }
            else if (value is string address && DelegatedConfigurationGuard.ChoosesDestination(property))
            {
                value = ConnectorAddresses.ShownForm(address);
            }

            result[ToCamelCase(connectorPropAttr.GetKeyName())] = value;
        }

        return result;
    }

    /// <summary>
    /// Generates a JSON Schema property definition from a ConnectorPropertyAttribute.
    /// </summary>
    private static Dictionary<string, object> GeneratePropertySchema(
        Type propertyType,
        ConnectorPropertyAttribute connectorAttr,
        string? envPrefix,
        object? defaultValue)
    {
        var schema = new Dictionary<string, object>();

        // Determine JSON Schema type
        var underlyingType = Nullable.GetUnderlyingType(propertyType) ?? propertyType;

        if (underlyingType == typeof(bool))
        {
            schema["type"] = "boolean";
        }
        else if (underlyingType == typeof(int) || underlyingType == typeof(long) ||
                 underlyingType == typeof(short) || underlyingType == typeof(byte))
        {
            schema["type"] = "integer";
        }
        else if (underlyingType == typeof(float) || underlyingType == typeof(double) ||
                 underlyingType == typeof(decimal))
        {
            schema["type"] = "number";
        }
        else if (underlyingType.IsEnum)
        {
            schema["type"] = "string";
            schema["enum"] = Enum.GetNames(underlyingType);
        }
        else
        {
            schema["type"] = "string";
        }

        // Default value: prefer instance default, fall back to attribute DefaultValue
        if (defaultValue != null)
        {
            if (underlyingType.IsEnum)
            {
                schema["default"] = defaultValue.ToString()!;
            }
            else if (!IsDefaultOrEmpty(defaultValue))
            {
                schema["default"] = defaultValue;
            }
        }
        else if (!string.IsNullOrEmpty(connectorAttr.DefaultValue))
        {
            schema["default"] = connectorAttr.DefaultValue;
        }

        // Environment variable name
        if (!string.IsNullOrEmpty(envPrefix))
        {
            schema["x-envVar"] = connectorAttr.GetFullEnvVarName(envPrefix);
        }

        // Constraints
        if (connectorAttr.HasMinValue)
        {
            schema["minimum"] = connectorAttr.MinValue;
        }

        if (connectorAttr.HasMaxValue)
        {
            schema["maximum"] = connectorAttr.MaxValue;
        }

        if (connectorAttr.AllowedValues != null && connectorAttr.AllowedValues.Length > 0)
        {
            schema["enum"] = connectorAttr.AllowedValues;
        }

        if (connectorAttr.AllowedNumbers is { Length: > 0 })
        {
            schema["enum"] = connectorAttr.AllowedNumbers;
        }

        if (!string.IsNullOrEmpty(connectorAttr.Format))
        {
            schema["format"] = connectorAttr.Format;
        }

        if (connectorAttr.Hidden)
        {
            schema["x-hidden"] = true;
        }

        if (!string.IsNullOrEmpty(connectorAttr.NeedsSecret))
        {
            schema["x-needsSecret"] = ToCamelCase(connectorAttr.NeedsSecret);
        }

        if (connectorAttr.SendsRecords)
        {
            schema["x-sendsRecords"] = true;
        }

        if (ConnectorSignInHold.SignInKeys.Contains(connectorAttr.Key))
        {
            schema["x-signsIn"] = true;
        }

        if (connectorAttr.ListsPeople)
        {
            schema["x-listsPeople"] = true;
        }

        return schema;
    }

    /// <summary>
    /// Checks if a value is the default/empty value for its type.
    /// </summary>
    private static bool IsDefaultOrEmpty(object value)
    {
        if (value == null) return true;

        var type = value.GetType();

        // Empty strings
        if (value is string s && string.IsNullOrEmpty(s)) return true;

        // Default numerics (0)
        if (type == typeof(int) && (int)value == 0) return false; // 0 is a valid default
        if (type == typeof(double) && (double)value == 0.0) return false;
        if (type == typeof(float) && (float)value == 0.0f) return false;
        if (type == typeof(long) && (long)value == 0) return false;
        if (type == typeof(decimal) && (decimal)value == 0) return false;

        return false;
    }

    private static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name))
            return name;

        return char.ToLowerInvariant(name[0]) + name.Substring(1);
    }

    /// <inheritdoc />
    public async Task<ConnectorHealthStateDto?> GetHealthStateAsync(
        string connectorName,
        CancellationToken ct = default
    )
    {
        var config = await _configurations.FindAsync(connectorName, ct);

        if (config == null)
            return null;

        return new ConnectorHealthStateDto
        {
            LastSyncAttempt = config.LastSyncAttempt,
            LastSuccessfulSync = config.LastSuccessfulSync,
            LastErrorMessage = config.LastErrorMessage,
            LastErrorReason = config.LastErrorReason,
            LastErrorRead = config.LastErrorRead,
            LastErrorAt = config.LastErrorAt,
            IsHealthy = config.IsHealthy
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// To clear error fields, pass special values:
    /// - Pass string.Empty for lastErrorMessage to clear the error message, and the reason when none is passed
    /// - A healthy write that passes neither a message nor a reason clears both
    /// - Pass DateTime.MinValue for lastErrorAt to clear the error timestamp
    /// </remarks>
    public async Task UpdateHealthStateAsync(
        string connectorName,
        DateTime? lastSyncAttempt = null,
        DateTime? lastSuccessfulSync = null,
        string? lastErrorMessage = null,
        ConnectorSyncReason? lastErrorReason = null,
        ConnectorFailedRead? lastErrorRead = null,
        DateTime? lastErrorAt = null,
        bool? isHealthy = null,
        CancellationToken ct = default
    )
    {
        var clearsError = lastErrorReason is null && isHealthy == true && lastErrorMessage is null;
        var config = await _configurations.RecordHealthAsync(
            connectorName,
            new ConnectorHealthUpdate(
                LastSyncAttempt: lastSyncAttempt,
                LastSuccessfulSync: lastSuccessfulSync,
                LastErrorMessage: lastErrorMessage,
                ClearLastErrorMessage: clearsError || lastErrorMessage == string.Empty,
                LastErrorReason: lastErrorReason,
                LastErrorRead: lastErrorRead,
                ClearLastErrorReason: clearsError || (lastErrorReason is null && lastErrorMessage == string.Empty),
                LastErrorAt: lastErrorAt,
                ClearLastErrorAt: lastErrorAt == DateTime.MinValue,
                IsHealthy: isHealthy),
            ct);

        if (config == null)
        {
            _logger.LogWarning(
                "Cannot update health state for connector {ConnectorName}: configuration not found",
                connectorName
            );
            return;
        }

        _logger.LogDebug(
            "Updated health state for connector {ConnectorName}: IsHealthy={IsHealthy}",
            connectorName,
            config.IsHealthy
        );
    }
}
