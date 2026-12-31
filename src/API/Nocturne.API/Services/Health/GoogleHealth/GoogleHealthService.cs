using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.GoogleHealth.Configurations;
using Nocturne.Connectors.GoogleHealth.Models;
using Nocturne.Connectors.GoogleHealth.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Health;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.Health;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Services.Health.GoogleHealth;

public sealed class GoogleHealthService(
    GoogleHealthCoordinator coordinator,
    GoogleHealthClient google,
    GoogleHealthAuthTokenProvider oauth,
    GoogleHealthSessionStore sessions,
    IConnectorConfigurationService connectorConfigurations,
    IConnectorConfigurationLoader<GoogleHealthConnectorConfiguration> configurationLoader,
    ITenantAccessor tenantAccessor,
    IConnectorStateStore connectorState,
    IPatientRecordRepository patientRecords,
    IGoogleHealthPlatformSettings platformOptions,
    GoogleHealthOAuthState oauthState,
    IGoogleHealthReadingWriter writer,
    TimeProvider time,
    ILogger<GoogleHealthService> logger) : IGoogleHealthService, IConnectorDataPurge
{
    private const string Source = DataSources.GoogleHealthConnector;
    private static readonly TimeSpan FlowLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PreviewWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan PreviewGateTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan UnstoredGrantLookupTimeout = TimeSpan.FromSeconds(5);
    // Dense heart-rate inventories can require minutes of paging even within a seven-day window.
    private static readonly TimeSpan PreviewTimeout = TimeSpan.FromMinutes(3);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private Guid TenantId => tenantAccessor.TenantId;
    private async Task<GoogleHealthConnectorConfiguration?> StoredConfigurationOrNullAsync(CancellationToken ct) =>
        await connectorConfigurations.GetConfigurationAsync(GoogleHealthConnectorService.ConnectorName, ct) is null
            ? null
            : await configurationLoader.LoadForTenantAsync(ct);

    private async Task<GoogleHealthConnectorConfiguration> StoredConfigurationAsync(CancellationToken ct) =>
        await StoredConfigurationOrNullAsync(ct) ?? throw new GoogleHealthException("configure_first");

    private async Task<bool> HasLiveSessionAsync(GoogleHealthConnectorConfiguration configuration, CancellationToken ct) =>
        !string.IsNullOrWhiteSpace(configuration.RefreshToken) && !await sessions.IssuedToAnotherClientAsync(configuration, ct);

    private static GoogleHealthOptions Options(GoogleHealthConnectorConfiguration configuration) => new()
    {
        DataTypes = SelectedTypes(configuration),
        HistoryDays = configuration.HistoryDays,
        ImportFrom = string.IsNullOrWhiteSpace(configuration.ImportFrom)
            ? null
            : DateTimeOffset.Parse(configuration.ImportFrom, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
        PreviewOnly = configuration.PreviewOnly,
        NutritionAsCarbs = configuration.NutritionAsCarbs,
        NutritionToLoops = configuration.NutritionToLoops
    };

    private async Task SaveOptionsAsync(GoogleHealthOptions options, Guid subject, CancellationToken ct)
    {
        var stored = await connectorConfigurations.GetConfigurationAsync(GoogleHealthConnectorService.ConnectorName, ct);
        var configuration = stored?.Configuration.RootElement.Deserialize<JsonObject>(Json) ?? new JsonObject();
        configuration.Remove("callbackUrl");
        configuration["lookbackDays"] = options.HistoryDays;
        configuration["importFrom"] = options.ImportFrom?.ToString("O", CultureInfo.InvariantCulture);
        configuration["previewOnly"] = options.PreviewOnly;
        configuration["syncSteps"] = options.DataTypes.Contains("steps", StringComparer.Ordinal);
        configuration["syncHeartRate"] = options.DataTypes.Contains("heart-rate", StringComparer.Ordinal);
        configuration["syncBodyWeight"] = options.DataTypes.Contains("weight", StringComparer.Ordinal);
        configuration["syncSleep"] = options.DataTypes.Contains("sleep", StringComparer.Ordinal);
        configuration["syncFood"] = options.DataTypes.Contains("nutrition-log", StringComparer.Ordinal);
        configuration["syncHydration"] = options.DataTypes.Contains("hydration-log", StringComparer.Ordinal);
        configuration["nutritionAsCarbs"] = options.NutritionAsCarbs ?? false;
        configuration["nutritionToLoops"] = options.NutritionToLoops ?? false;
        using var document = JsonDocument.Parse(configuration.ToJsonString(Json));
        await connectorConfigurations.SaveConfigurationAsync(
            GoogleHealthConnectorService.ConnectorName, document, subject.ToString(), ct: ct);
        await connectorConfigurations.SetActiveAsync(
            GoogleHealthConnectorService.ConnectorName, true, subject.ToString(), ct);
    }

    public async Task<GoogleHealthStatus> StatusAsync(CancellationToken ct)
    {
        ConnectorConfigurationResponse? stored;
        GoogleHealthConnectorConfiguration configuration;
        GoogleHealthOptions settings;
        try
        {
            stored = await connectorConfigurations.GetConfigurationAsync(GoogleHealthConnectorService.ConnectorName, ct);
            if (stored is null)
                return await WithProgressAsync(new GoogleHealthStatus());

            configuration = await configurationLoader.LoadForTenantAsync(ct);
            settings = Options(configuration);
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            logger.LogWarning(ex,
                "Google Health configuration could not be read for tenant {TenantId}", TenantId);
            return await WithProgressAsync(new GoogleHealthStatus
            {
                Configured = true,
                ErrorCode = "stored_google_configuration_unreadable"
            });
        }

        var clientChanged = await sessions.IssuedToAnotherClientAsync(configuration, ct);
        var session = clientChanged ? null : await sessions.CurrentAsync(configuration);
        var selected = settings.DataTypes
            .Where(type => GoogleHealthClient.SupportedTypes.Contains(type, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var storedReason = stored.LastErrorReason
            ?? (stored.IsHealthy ? null : ConnectorSyncReason.Failed);
        var resume = await connectorState.ResumeAsync(Source, ct);
        var backfillCursor = resume.TryGetValue(GoogleHealthState.BackfillCursor, out var cursor) ? cursor : (DateTime?)null;
        var missingScopes = selected
            .Where(type => session is not null &&
                !session.Scopes.Contains(GoogleHealthClient.ScopeFor(type), StringComparer.Ordinal))
            .ToArray();
        var errorReason = clientChanged
            ? ConnectorSyncReason.GoogleHealthClientChanged
            : selected.Length != settings.DataTypes.Length
                ? ConnectorSyncReason.GoogleHealthUnsupportedType
                : missingScopes.Length > 0 ? ConnectorSyncReason.GoogleHealthPartialConsent : storedReason;
        var errorCode = errorReason is { } reason ? GoogleHealthErrorCode.CodeOf(reason) : null;
        var errorDataTypes = missingScopes.Length > 0 ? missingScopes : await FailedTypesAsync(errorReason, ct);
        string[] lacking = session is null
            ? []
            : [.. GoogleHealthClient.SupportedScopes.Except(session.Scopes, StringComparer.Ordinal)];
        string[] asked = lacking.Length > 0 ? await AskedScopesAsync(ct) : [];

        return await WithProgressAsync(new GoogleHealthStatus
        {
            Configured = true,
            Connected = session is not null,
            AccessMissing = lacking.Except(asked, StringComparer.Ordinal).Any(),
            AccessDeclined = lacking.Length > 0 && !lacking.Except(asked, StringComparer.Ordinal).Any(),
            SelectedTypes = selected,
            Categories = GoogleHealthInventory.Categories(await InventoryAsync(ct), new(
                session?.Scopes ?? [],
                selected,
                settings.PreviewOnly,
                errorCode,
                errorDataTypes,
                await IncludeCycleTrackingAsync(ct))),
            HistoryDays = settings.HistoryDays,
            ImportFrom = settings.ImportFrom,
            NutritionAsCarbs = settings.NutritionAsCarbs ?? false,
            NutritionToLoops = settings.NutritionToLoops ?? false,
            LastAttempt = AsOffset(stored.LastSyncAttempt),
            LastSync = AsOffset(stored.LastSuccessfulSync),
            BackfillSyncedThrough = AsOffset(backfillCursor),
            BackfillComplete = GoogleHealthState.BackfillComplete(
                backfillCursor,
                resume.TryGetValue(GoogleHealthState.BackfillFloor, out var floor) ? floor : null),
            ErrorCode = errorCode,
            ErrorReason = errorReason,
            ErrorDataTypes = errorDataTypes,
            PreviewRequired = settings.PreviewOnly
        });
    }

    public void ValidateOptions(GoogleHealthOptions options)
    {
        if (options.DataTypes is null || options.DataTypes.Length > 32 ||
            options.DataTypes.Distinct().Count() != options.DataTypes.Length ||
            options.DataTypes.Except(GoogleHealthClient.SupportedTypes).Any())
            throw new GoogleHealthException("unsupported_type");
        if (options.HistoryDays is < 1 or > 90 ||
            options.ImportFrom is { } importFrom &&
            (importFrom < new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero) ||
             importFrom > time.GetUtcNow().AddDays(1)))
            throw new GoogleHealthException("invalid_configuration");
    }

    public async Task SaveAsync(GoogleHealthOptions options, Guid subject, CancellationToken ct)
    {
        ValidateOptions(options);
        await using var gate = await coordinator.AcquireAsync(TenantId, ct);
        var configuration = await StoredConfigurationOrNullAsync(ct);
        var prior = configuration is null ? null : Options(configuration);
        await ClearFlowAsync(ct);
        // A change of nutrition form re-reads the history, which stores each log again in the new form.
        // The carb entries go first: a save that then fails leaves the old form saved, and the next sync
        // writes them again, where the reverse would leave carb entries the saved form does not own.
        var asCarbs = options.NutritionAsCarbs ?? prior?.NutritionAsCarbs ?? false;
        options.NutritionAsCarbs = asCarbs;
        var nutritionFormChanged = (prior?.NutritionAsCarbs ?? false) != asCarbs;
        var toLoops = asCarbs && (options.NutritionToLoops ?? prior?.NutritionToLoops ?? false);
        options.NutritionToLoops = toLoops;
        // Leaving carbs deletes every carb entry anyway. Otherwise the served entries are held first, for the
        // same reason as the switch: a save that then fails leaves loops reading them, with the choice that
        // serves them still saved, and saving again holds the rest.
        if (asCarbs && !nutritionFormChanged && (prior?.NutritionToLoops ?? false) && !toLoops)
            await writer.HoldServedNutritionAsync(ct);
        if (nutritionFormChanged)
        {
            // A switch that fails part way has removed some carb entries of the form still saved. Reading
            // the history again writes them back, as the deletes were the system's.
            var switched = false;
            try
            {
                await writer.SwitchNutritionFormAsync(asCarbs, ct);
                switched = true;
            }
            finally
            {
                if (!switched)
                    await ForgetReadHistoryAsync(sinceLastSync: true, CancellationToken.None);
            }
        }
        if (prior is not null && (options.ImportFrom != prior.ImportFrom || options.HistoryDays != prior.HistoryDays ||
                                 nutritionFormChanged ||
                                 !options.DataTypes.Order(StringComparer.Ordinal).SequenceEqual(prior.DataTypes.Order(StringComparer.Ordinal))))
            await ForgetReadHistoryAsync(
                sinceLastSync: nutritionFormChanged ||
                    !options.DataTypes.Order(StringComparer.Ordinal).SequenceEqual(prior.DataTypes.Order(StringComparer.Ordinal)),
                ct);
        await SaveOptionsAsync(options, subject, ct);
        // A sync in another process may have written in the old form after the removal above and before the
        // save. One that writes after the save reads the form again when it ends and removes what it wrote.
        if ((!asCarbs && (prior?.NutritionAsCarbs ?? false)) || (asCarbs && (prior?.NutritionToLoops ?? false) && !toLoops))
            await writer.EnforceNutritionFormAsync(asCarbs, toLoops, ct);
    }

    /// <summary>
    /// Makes the next syncs read the history again; with <paramref name="sinceLastSync"/>, the days since
    /// the last live sync too.
    /// </summary>
    private async Task ForgetReadHistoryAsync(bool sinceLastSync, CancellationToken ct)
    {
        var forgotten = new Dictionary<string, DateTime?>
        {
            [GoogleHealthState.BackfillCursor] = null,
            [GoogleHealthState.BackfillFloor] = null
        };
        if (sinceLastSync)
            forgotten[GoogleHealthState.LastSyncedTo] = null;
        await connectorState.SetResumeAsync(Source, forgotten, ct);
        await connectorState.SetVendorAsync(Source, GoogleHealthState.BackfillChunkDays, null, ct);
    }

    public async Task<GoogleHealthAuthorize> StartAsync(Guid subject, string? tenantSlug, CancellationToken ct)
    {
        var platform = await platformOptions.GetAsync(ct);
        if (!platform.IsConfigured)
            throw new GoogleHealthException("platform_not_configured");
        await using var gate = await coordinator.AcquireAsync(TenantId, ct);
        var configuration = await StoredConfigurationAsync(ct);
        if (await sessions.IssuedToAnotherClientAsync(configuration, ct))
            await sessions.ClearAsync(removeAccount: false, subject, revoke: true, ct);
        else if (!string.IsNullOrWhiteSpace(configuration.RefreshToken) &&
                 !GoogleHealthClient.SupportedScopes.Except(configuration.ParsedGrantedScopes(), StringComparer.Ordinal).Any())
            throw new GoogleHealthException("disconnect_first");
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
        var expires = time.GetUtcNow().Add(FlowLifetime);
        var state = oauthState.Protect(tenantSlug, expires);
        var flow = new GoogleHealthCoordinator.Flow(state, verifier, subject, expires, platform.ClientId, platform.RedirectUri);
        var secrets = await connectorConfigurations.GetSecretsAsync(GoogleHealthConnectorService.ConnectorName, ct);
        secrets["oauthFlow"] = JsonSerializer.Serialize(flow, Json);
        await connectorConfigurations.SaveSecretsAsync(GoogleHealthConnectorService.ConnectorName, secrets, subject.ToString(), saver: null, ct);
        var parameters = new Dictionary<string, string?>
        {
            ["client_id"] = platform.ClientId,
            ["redirect_uri"] = platform.RedirectUri,
            ["response_type"] = "code",
            ["access_type"] = "offline",
            ["include_granted_scopes"] = "true",
            ["prompt"] = "consent select_account",
            ["scope"] = "openid " + string.Join(' ', GoogleHealthClient.SupportedTypes
                .Select(GoogleHealthClient.ScopeFor).Distinct()),
            ["state"] = state,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = PkceValidator.ComputeCodeChallenge(verifier)
        };
        return new GoogleHealthAuthorize
        {
            Url = QueryHelpers.AddQueryString(
                "https://accounts.google.com/o/oauth2/v2/auth", parameters)
        };
    }

    public async Task CompleteAsync(GoogleHealthCallback callback, Guid subject, CancellationToken ct)
    {
        await using var gate = await coordinator.AcquireAsync(TenantId, ct);
        try
        {
            var flowSecrets = await connectorConfigurations.GetSecretsAsync(GoogleHealthConnectorService.ConnectorName, ct);
            var flowJson = flowSecrets.GetValueOrDefault("oauthFlow");
            var flow = flowJson is null ? null : JsonSerializer.Deserialize<GoogleHealthCoordinator.Flow>(flowJson, Json);
            if (flow is null ||
                flow.Expires <= time.GetUtcNow() || flow.SubjectId != subject ||
                string.IsNullOrEmpty(callback.State) ||
                !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(flow.State), Encoding.UTF8.GetBytes(callback.State)))
                throw new GoogleHealthException("expired_signin");

            await ClearFlowAsync(ct);
            // The code was issued to the client and callback the sign-in started with; an
            // administrator who changed either since makes the exchange fail at Google.
            var platform = await platformOptions.GetAsync(ct);
            if (flow.ClientId != platform.ClientId || flow.RedirectUri != platform.RedirectUri)
                throw new GoogleHealthException("expired_signin");
            var requestedScopes = GoogleHealthClient.SupportedScopes.Append("openid").ToArray();
            // A sign-in over a stored grant adds access to it: Google returns the grant combined with the
            // stored one, so revoking it would revoke the stored grant too.
            var configuration = await StoredConfigurationAsync(ct);
            var adding = await HasLiveSessionAsync(configuration, ct);
            var priorScopes = configuration.ParsedGrantedScopes();
            var token = await oauth.ExchangeAuthorizationCodeAsync(
                callback.Code, flow.Verifier, requestedScopes, ct);
            var stored = false;
            string? account = null;
            string? priorAccount = null;
            try
            {
                account = await oauth.AccountKeyAsync(token.AccessToken!, ct);
                priorAccount = await sessions.AccountKeyAsync(ct);
                if (priorAccount is not null && priorAccount != account)
                    throw new GoogleHealthException("account_mismatch");

                await sessions.StoreAsync(token, account, subject, ct);
                stored = true;
            }
            finally
            {
                // A new grant the tenant does not rely on would stay live at Google unrevoked. One that
                // added access to the stored grant, or whose account is not known, may be that grant.
                if (!stored)
                    await DiscardUnstoredGrantAsync(token, account,
                        revoke: !adding || (account is not null && priorAccount is not null && account != priorAccount));
            }
            await connectorState.SetVendorAsync(
                Source, GoogleHealthState.AskedScopes, JsonSerializer.SerializeToNode(requestedScopes, Json), ct);
            // The types the added access opened are read from the import start date; those read before
            // are read again and kept as they are.
            if (adding && token.Scopes.Except(priorScopes, StringComparer.Ordinal).Any())
                await ForgetReadHistoryAsync(sinceLastSync: true, ct);
            await ActivateAsync(token, subject, ct);
        }
        catch (Exception ex) when (ex is GoogleHealthException or HttpRequestException or JsonException or TaskCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            var error = ex as GoogleHealthException ?? new GoogleHealthException(
                ex is JsonException ? "invalid_google_response" : "google_unavailable",
                stage: ex is JsonException ? "token_response" : "network");
            LogFailure(ex, error);
            await RecordFailureAsync(error, CancellationToken.None);
            throw error;
        }
    }

    /// <summary>
    /// The work after the grant is stored. The tenant already syncs on the grant alone, so a
    /// failure here is a warning and never a reason to revoke it.
    /// </summary>
    private async Task ActivateAsync(GoogleHealthTokenSession token, Guid subject, CancellationToken ct)
    {
        try
        {
            await connectorConfigurations.SetActiveAsync(
                GoogleHealthConnectorService.ConnectorName, true, subject.ToString(), ct);
            await sessions.CacheAsync(token);
            await ForgetInventoryAsync(ct);
            await connectorConfigurations.UpdateHealthStateAsync(
                GoogleHealthConnectorService.ConnectorName,
                lastErrorMessage: string.Empty,
                lastErrorAt: DateTime.MinValue,
                isHealthy: true,
                ct: ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            logger.LogWarning(ex, "Google Health could not finish activating the stored grant of tenant {TenantId}", TenantId);
            await connectorConfigurations.UpdateHealthStateAsync(
                GoogleHealthConnectorService.ConnectorName,
                lastErrorMessage: GoogleHealthErrorCode.Detail("activation_failed"),
                lastErrorReason: ConnectorSyncReason.GoogleHealthActivationFailed,
                lastErrorAt: time.GetUtcNow().UtcDateTime,
                isHealthy: false,
                ct: CancellationToken.None);
        }
    }

    /// <remarks>
    /// A request cancelled during the account lookup leaves <paramref name="account"/> unknown, and
    /// <see cref="GoogleHealthSessionStore.RevokeAsync"/> keeps a grant whose account it cannot
    /// name, so the lookup is repeated here without the request's cancellation.
    /// </remarks>
    private async Task DiscardUnstoredGrantAsync(GoogleHealthTokenSession token, string? account, bool revoke)
    {
        try
        {
            await sessions.ReleaseUnstoredAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ConnectorStoreFailure.IsRawOrTranslated(ex))
        {
            logger.LogWarning(ex, "Google Health could not release the hold of tenant {TenantId} on an unstored grant", TenantId);
        }
        catch (GoogleHealthGrantHolderNotRecordedException ex)
        {
            // The unstored grant is revoked below whatever happens to the hold, and the sign-in keeps its own refusal.
            logger.LogWarning(ex, "Google Health could not release the hold of tenant {TenantId} on an unstored grant", TenantId);
        }
        if (!revoke) return;
        account ??= await AccountOfUnstoredGrantAsync(token.AccessToken!);
        if (await sessions.RevokeAsync(token.RefreshToken, account, CancellationToken.None) == GoogleHealthRevocation.Failed)
            logger.LogWarning("Google Health could not revoke an unstored grant for tenant {TenantId}", TenantId);
    }

    private async Task<string?> AccountOfUnstoredGrantAsync(string accessToken)
    {
        try
        {
            using var timeout = new CancellationTokenSource(UnstoredGrantLookupTimeout, time);
            return await oauth.AccountKeyAsync(accessToken, timeout.Token);
        }
        catch (Exception ex) when (ex is GoogleHealthException or HttpRequestException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }


    public async Task DisconnectAsync(Guid subject, CancellationToken ct)
    {
        var request = await coordinator.RequestDisconnectAsync(TenantId, subject, ct);
        await ResumeDisconnectAsync(subject, request);
    }

    public async Task ResumeDisconnectAsync(Guid subject, Guid request)
    {
        // Once accepted, refreshing the browser must not cancel local disconnection.
        await using var gate = await coordinator.AcquireAsync(TenantId, CancellationToken.None);
        if ((await coordinator.DisconnectRequestAsync(TenantId, CancellationToken.None))?.RequestId != request) return;
        await coordinator.CompleteAsync(TenantId);
        var refreshToken = (await configurationLoader.LoadForTenantAsync(CancellationToken.None)).RefreshToken;
        var account = await sessions.AccountKeyAsync(CancellationToken.None);
        await ClearFlowAsync(CancellationToken.None);
        await sessions.ClearAsync(removeAccount: false, subject, revoke: false, CancellationToken.None);
        await ForgetInventoryAsync(CancellationToken.None);
        await connectorState.SetVendorAsync(Source, GoogleHealthState.AskedScopes, null, CancellationToken.None);
        // Only a grant no other tenant holds is worth revoking in Google by hand. An undetermined
        // grant may be another tenant's, which that advice would cut off.
        var revokeFailed = !string.IsNullOrWhiteSpace(refreshToken) &&
            await sessions.RevokeAsync(refreshToken, account, CancellationToken.None) == GoogleHealthRevocation.Failed;
        await connectorConfigurations.UpdateHealthStateAsync(
            GoogleHealthConnectorService.ConnectorName,
            lastErrorMessage: revokeFailed ? GoogleHealthErrorCode.Detail("revoke_in_google") : string.Empty,
            lastErrorReason: revokeFailed ? ConnectorSyncReason.GoogleHealthRevokeInGoogle : null,
            lastErrorAt: revokeFailed ? time.GetUtcNow().UtcDateTime : DateTime.MinValue,
            isHealthy: !revokeFailed,
            ct: CancellationToken.None);
        await coordinator.FinishDisconnectAsync(TenantId, request);
    }

    public async Task PurgeAsync(Guid subject, CancellationToken ct)
    {
        await using var gate = await coordinator.AcquireAsync(TenantId, ct);
        if (await HasLiveSessionAsync(await configurationLoader.LoadForTenantAsync(ct), ct))
            throw new GoogleHealthException("disconnect_first");
        await ClearFlowAsync(ct);
        await coordinator.CompleteAsync(TenantId);
        await writer.PurgeAsync(ct);
        await connectorState.ClearAsync(Source, ConnectorStateSlots.Resume | ConnectorStateSlots.Vendor, ct);
        await sessions.ClearAsync(removeAccount: true, subject, revoke: false, ct);
    }

    public string ConnectorName => GoogleHealthConnectorService.ConnectorName;

    async Task<IReadOnlyList<ConnectorRecordStats>> IConnectorDataPurge.DescribeAsync(
        DateTime? since, DateTime last24Hours, CancellationToken ct)
    {
        var stats = new List<ConnectorRecordStats>();
        if (await writer.DescribeSleepAsync(since, last24Hours, ct) is { } sleep)
            stats.Add(new(nameof(SyncDataType.Sleep), sleep.Count, sleep.CountLast24Hours, sleep.Latest, sleep.Oldest));
        if (await writer.DescribeNutritionAsync(since, last24Hours, ct) is { } food)
            stats.Add(new(nameof(SyncDataType.Food), food.Count, food.CountLast24Hours, food.Latest, food.Oldest));
        return stats;
    }

    /// <remarks>
    /// The caller holds the tenant's sync gate (<see cref="GoogleHealthPurgeGuard"/>), so this does
    /// not take it. Heart rate, steps, body weight, fluid intake and the carb intakes of nutrition carry
    /// the data source id and go with the source purge; sleep and the food entries are left to this.
    /// The caller also clears the connector's state slots, as for every connector.
    /// </remarks>
    async Task<IReadOnlyDictionary<string, long>> IConnectorDataPurge.PurgeAsync(
        bool allowReimport, IAuditContext auditContext, DateTime? from, CancellationToken ct)
    {
        if (from is not null)
            throw new NotSupportedException("This connector's records are deleted whole.");

        var deleted = new Dictionary<string, long>();
        var sleep = await writer.DeleteSleepAsync(allowReimport, auditContext, ct);
        if (sleep > 0) deleted[nameof(SyncDataType.Sleep)] = sleep;
        var food = await writer.DeleteNutritionAsync(allowReimport, ct);
        if (food > 0) deleted[nameof(SyncDataType.Food)] = food;
        return deleted;
    }

    public async Task<GoogleHealthStatus> PreviewAsync(Guid subject, CancellationToken ct)
    {
        if (!(await platformOptions.GetAsync(ct)).IsConfigured)
            throw new GoogleHealthException("platform_not_configured", stage: "preview");
        await using var reader = await coordinator.WatchReadsAsync(TenantId, ct);
        ct = reader.Token;
        await using var gate = await coordinator.AcquireAsync(TenantId, ct, PreviewGateTimeout);
        if (gate is null)
            throw new GoogleHealthException("already_running", stage: "preview");
        try
        {
            using var deadline = new CancellationTokenSource(PreviewTimeout, time);
            using var previewCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            var previewCt = previewCancellation.Token;
            GoogleHealthConnectorConfiguration configuration;
            try
            {
                configuration = await StoredConfigurationAsync(ct);
            }
            catch (Exception ex) when (ex is JsonException or FormatException)
            {
                throw new GoogleHealthException("stored_google_configuration_unreadable", stage: "preview");
            }

            if (string.IsNullOrWhiteSpace(configuration.RefreshToken))
                throw new GoogleHealthException("configure_first");
            var session = await sessions.RefreshAsync(configuration, force: false, previewCt);
            var to = time.GetUtcNow();
            var inventory = await sessions.WithAccessTokenAsync(configuration, session.AccessToken!,
                token => ReadInventoryAsync(token, configuration.ParsedGrantedScopes(), to - PreviewWindow, to, previewCt),
                previewCt);
            await connectorState.SetVendorAsync(Source, GoogleHealthState.Inventory, JsonSerializer.SerializeToNode(inventory, Json), ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GoogleHealthException("google_unavailable", stage: "preview_timeout");
        }
        catch (GoogleHealthException ex) when (ex.RequiresReconnect)
        {
            await sessions.ClearAsync(removeAccount: false, subject, revoke: ex.Code == "client_changed", ct);
            await RecordFailureAsync(ex, ct);
            throw;
        }
        return await StatusAsync(ct);
    }

    private async Task<GoogleHealthInventoryItem[]> ReadInventoryAsync(
        string accessToken, string[] grantedScopes, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        await Task.WhenAll(GoogleHealthClient.SupportedTypes.Select(async type =>
        {
            if (!grantedScopes.Contains(GoogleHealthClient.ScopeFor(type), StringComparer.Ordinal))
                return new GoogleHealthInventoryItem(type, 0, null);
            try
            {
                return new GoogleHealthInventoryItem(type, await google.CountAsync(accessToken, type, from, to, ct), null);
            }
            catch (GoogleHealthException ex) when (ex.Code != "access_token_rejected")
            {
                return new GoogleHealthInventoryItem(type, 0, ex.Code);
            }
        }));

    public async Task QueueSyncAsync(CancellationToken ct)
    {
        if (!(await platformOptions.GetAsync(ct)).IsConfigured)
            throw new GoogleHealthException("platform_not_configured", stage: "sync_queue");
        try
        {
            if (await coordinator.DisconnectRequestAsync(TenantId, ct) is not null)
                throw new GoogleHealthException("disconnect_first");
            var configuration = await StoredConfigurationAsync(ct);
            if (!await HasLiveSessionAsync(configuration, ct))
                throw new GoogleHealthException("configure_first");
            var settings = Options(configuration);
            if (settings.PreviewOnly) throw new GoogleHealthException("preview_required");
            if (settings.DataTypes.Length == 0) throw new GoogleHealthException("no_types_selected");
            if (!await coordinator.QueueAsync(TenantId, settings.DataTypes.Length, ct))
                throw new GoogleHealthException("already_running", stage: "sync_queue");
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            throw new GoogleHealthException("stored_google_configuration_unreadable", stage: "sync_queue");
        }
    }

    private async Task<GoogleHealthStatus> WithProgressAsync(GoogleHealthStatus status)
    {
        status.Available = (await platformOptions.GetAsync()).IsConfigured;
        status.IsDisconnecting = await coordinator.DisconnectRequestAsync(TenantId, CancellationToken.None) is not null;
        var progress = await coordinator.ProgressAsync(TenantId, CancellationToken.None);
        status.ConnectionState = ConnectionState(status, progress is not null);
        if (progress is null) return status;
        status.IsSyncing = true;
        status.SyncPhase = progress.Phase;
        status.SyncDataType = progress.DataType;
        status.SyncCompletedDataTypes = progress.CompletedDataTypes;
        status.SyncTotalDataTypes = progress.TotalDataTypes;
        status.SyncPagesRead = progress.PagesRead;
        status.SyncProgressPercent = progress.Phase switch
        {
            _ when progress.TotalDataTypes > 0 =>
                Math.Min(99, (progress.CompletedDataTypes * 100 +
                    (progress.Phase == GoogleHealthSyncPhase.Integrating ? 90 : 0)) / progress.TotalDataTypes),
            _ => null
        };
        return status;
    }

    internal static GoogleHealthConnectionState ConnectionState(GoogleHealthStatus status, bool syncing) => status switch
    {
        { Available: false } => GoogleHealthConnectionState.Unavailable,
        { Connected: false } => GoogleHealthConnectionState.Disconnected,
        { PreviewRequired: true } => GoogleHealthConnectionState.ReviewRequired,
        { SelectedTypes.Length: 0 } => GoogleHealthConnectionState.NothingSelected,
        _ when syncing => GoogleHealthConnectionState.Syncing,
        _ => GoogleHealthConnectionState.Active
    };

    private async Task<bool> IncludeCycleTrackingAsync(CancellationToken ct) =>
        (await patientRecords.GetAsync(ct))?.Sex != BiologicalSex.Male;

    private async Task RecordFailureAsync(GoogleHealthException error, CancellationToken ct)
    {
        var reason = GoogleHealthErrorCode.ReasonOf(error.Code) ?? ConnectorSyncReason.Failed;
        string[] types = error.DataType is null ? [] : [error.DataType];
        await connectorConfigurations.UpdateHealthStateAsync(
            GoogleHealthConnectorService.ConnectorName,
            lastErrorMessage: GoogleHealthErrorCode.Detail(error.Code, types),
            lastErrorReason: reason,
            lastErrorAt: time.GetUtcNow().UtcDateTime,
            isHealthy: false,
            ct: ct);
        try
        {
            await connectorState.SetVendorAsync(
                Source, GoogleHealthState.FailedTypes, GoogleHealthFailedTypes.Of(reason, types), ct);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, ct))
        {
            // The caller is about to raise the failure itself, which this one must not replace.
            logger.LogWarning(ex, "Could not keep the data types a Google Health failure names for tenant {TenantId}", TenantId);
        }
    }

    private async Task<string[]> FailedTypesAsync(ConnectorSyncReason? reason, CancellationToken ct) =>
        reason is null
            ? []
            : GoogleHealthFailedTypes.Read(
                await connectorState.VendorAsync(Source, GoogleHealthState.FailedTypes, ct), reason);

    /// <summary>A scan belongs to the session that ran it; a new or ended session has none.</summary>
    private Task ForgetInventoryAsync(CancellationToken ct) =>
        connectorState.SetVendorAsync(Source, GoogleHealthState.Inventory, null, ct);

    /// <summary>The scopes the last sign-in asked for; one of them the grant lacks, the person declined.</summary>
    private async Task<string[]> AskedScopesAsync(CancellationToken ct)
    {
        var asked = await connectorState.VendorAsync(Source, GoogleHealthState.AskedScopes, ct);
        try { return asked?.Deserialize<string[]>(Json) ?? []; }
        catch (JsonException) { return []; }
    }

    private async Task<GoogleHealthInventoryItem[]?> InventoryAsync(CancellationToken ct)
    {
        var inventory = await connectorState.VendorAsync(Source, GoogleHealthState.Inventory, ct);
        try { return inventory?.Deserialize<GoogleHealthInventoryItem[]>(Json); }
        catch (JsonException) { return null; }
    }

    private async Task ClearFlowAsync(CancellationToken ct)
    {
        var secrets = await connectorConfigurations.GetSecretsAsync(GoogleHealthConnectorService.ConnectorName, ct);
        if (!secrets.Remove("oauthFlow")) return;
        await connectorConfigurations.SaveSecretsAsync(GoogleHealthConnectorService.ConnectorName, secrets, modifiedBy: null, saver: null, ct);
    }

    private void LogFailure(Exception ex, GoogleHealthException error) => logger.LogError(ex,
        "Google Health request failed for tenant {TenantId} with code {Code} at stage {Stage} for data type {DataType}; provider status {ProviderStatus}, provider reason {ProviderReason}",
        TenantId, error.Code, error.Stage, error.DataType,
        error.ProviderStatus, error.ProviderReason);

    private static DateTimeOffset? AsOffset(DateTime? value) => value is null
        ? null
        : new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc));

    private static string[] SelectedTypes(GoogleHealthConnectorConfiguration configuration)
    {
        var types = new List<string>();
        if (configuration.SyncSteps) types.Add("steps");
        if (configuration.SyncHeartRate) types.Add("heart-rate");
        if (configuration.SyncBodyWeight) types.Add("weight");
        if (configuration.SyncSleep) types.Add("sleep");
        if (configuration.SyncFood) types.Add("nutrition-log");
        if (configuration.SyncHydration) types.Add("hydration-log");
        return types.ToArray();
    }
}
