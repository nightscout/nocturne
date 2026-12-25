using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Twiist.Configurations;
using Nocturne.Connectors.Twiist.Mappers;
using Nocturne.Connectors.Twiist.Models;
using Nocturne.Connectors.Twiist.Utilities;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Twiist.Services;

/// <summary>
/// Connector service for Twiist Insight follower API.
/// Fetches glucose (from binary blobs), insulin doses, and meals.
/// </summary>
public class TwiistConnectorService
    : TokenConnectorService<TwiistConnectorConfiguration, TwiistAuthTokenProvider>
{
    private readonly IConnectorConfigurationService _configService;
    private readonly TwiistGlucoseMapper _glucoseMapper;
    private readonly TwiistInsulinMapper _insulinMapper;
    private readonly TwiistMealMapper _mealMapper;
    private readonly TwiistTempBasalMapper _tempBasalMapper;

    public TwiistConnectorService(
        HttpClient httpClient,
        IConnectorServerResolver<TwiistConnectorConfiguration> serverResolver,
        ILogger<TwiistConnectorService> logger,
        IRetryDelayStrategy retryDelayStrategy,
        TwiistAuthTokenProvider tokenProvider,
        [FromKeyedServices(ConnectorServiceKeys.Configuration)] IConnectorConfigurationService configService,
        TimeProvider timeProvider,
        IConnectorPublisher? publisher = null)
        : base(httpClient, serverResolver, logger, retryDelayStrategy, tokenProvider, timeProvider, publisher)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _glucoseMapper = new TwiistGlucoseMapper(logger);
        _insulinMapper = new TwiistInsulinMapper(logger);
        _mealMapper = new TwiistMealMapper(logger);
        _tempBasalMapper = new TwiistTempBasalMapper(logger);
    }

    public override string ServiceName => "Twiist Insight";

    /// <summary>
    ///     Stores the refresh token the sign-in ended with beside the username it was issued for, or
    ///     clears a stored one when the sign-in ended with none.
    /// </summary>
    protected override async Task<bool> CompleteSignInAsync(
        TwiistConnectorConfiguration config, TokenSession session, CancellationToken cancellationToken)
    {
        var signedInWith = (await TokenProvider.GetCachedSessionAsync())?.Metadata?.GetValueOrDefault("RefreshToken");
        var stored = AccountBoundRefreshToken.For(config.Username, config.RefreshToken, config.RefreshTokenUsername);
        var unchanged = string.IsNullOrEmpty(signedInWith)
            ? string.IsNullOrEmpty(config.RefreshToken)
            : signedInWith == stored;
        if (unchanged)
            return true;

        var saved = await _configService.TryPersistSecretsAsync(
            ConnectorRegistrationAttribute.NameFor(typeof(TwiistConnectorConfiguration)),
            AccountBoundRefreshToken.Updates(
                TwiistConnectorConfiguration.RefreshTokenSecretKey, signedInWith, config.Username),
            _logger,
            cancellationToken);
        if (saved && string.IsNullOrEmpty(signedInWith))
            _logger.LogInformation("[{Source}] Cleared the stored Twiist refresh token", ConnectorSource);
        else if (saved)
            _logger.LogInformation("[{Source}] Stored the Twiist refresh token from this sign-in", ConnectorSource);

        return true;
    }

    protected override async Task<SyncResult> SyncWithTokenAsync(
        SyncRequest request,
        TwiistConnectorConfiguration config,
        TokenSession session,
        CancellationToken cancellationToken)
    {
        var result = new SyncResult { Success = true };
        var activeTypes = ResolveActiveTypes(request, config);

        try
        {
            var (pwdId, reason, resolveError) = await ResolvePatientIdAsync(config, session, cancellationToken);
            if (pwdId == null)
            {
                result.Success = false;
                result.Reason = reason;
                result.Errors.Add(resolveError!);
                return result;
            }

            var package = await FetchPackageAsync(pwdId, config, session, cancellationToken);
            if (package?.Status == null)
            {
                _logger.LogWarning("[{Source}] Twiist returned empty package for PWD {PwdId}",
                    ConnectorSource, pwdId);
                RecordFetchFailure(
                    result,
                    "Connected to Twiist, but no data was returned for the followed patient. " +
                    "If this persists, confirm the Twiist app is set up and sharing data.",
                    package is null ? RequestFailure : ConnectorSyncReason.FetchFailed);
                return result;
            }

            var status = package.Status;
            // A null can be any record that is stored.
            var namesEveryDose = status.InsulinHistory?.Contains(null!) != true;
            var namesEveryMeal = status.MealHistory?.Contains(null!) != true;
            status.InsulinHistory = [.. ConnectorFaults.NonNullRecords(
                status.InsulinHistory, _logger, ConnectorSource, "Twiist insulin dose")];
            status.MealHistory = [.. ConnectorFaults.NonNullRecords(
                status.MealHistory, _logger, ConnectorSource, "Twiist meal")];

            (SyncDataType Type, Func<Task> Sync)[] parts =
            [
                (SyncDataType.Glucose, () => SyncGlucoseAsync(status, result, activeTypes, config, cancellationToken)),
                (SyncDataType.Boluses, () => SyncBolusesAsync(status, namesEveryDose, result, activeTypes, config, cancellationToken)),
                (SyncDataType.CarbIntake, () => SyncCarbIntakeAsync(status, namesEveryMeal, result, activeTypes, config, cancellationToken)),
                (SyncDataType.TempBasals, () => SyncTempBasalsAsync(status, result, activeTypes, config, cancellationToken)),
            ];
            foreach (var (type, sync) in parts.Where(part => activeTypes.Contains(part.Type)))
            {
                try
                {
                    await sync();
                }
                catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
                {
                    RecordTypeSyncError(result, type.ToString(), ex);
                }
            }
        }
        catch (OperationCanceledException ex) when (!CallerCancellation.IsTimeout(ex, cancellationToken))
        {
            _logger.LogInformation("Twiist sync was canceled");
            throw;
        }
        catch (Exception ex)
        {
            RecordSyncError(result, ex);
        }

        return result;
    }

    private async Task SyncGlucoseAsync(
        TwiistStatus status, SyncResult result, HashSet<SyncDataType> activeTypes,
        TwiistConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var glucoseRecords = TwiistBlobDecoder.ParseGlucoseRecords(status.GlucoseHistory?.Data);
        if (glucoseRecords.Count == 0)
        {
            _logger.LogDebug("[{Source}] No glucose records in package", ConnectorSource);
            return;
        }

        await PublishRecordTypeAsync(result, activeTypes,
            _glucoseMapper.MapGlucoseRecords(glucoseRecords, status.Summary).ToList(), config, cancellationToken);
    }

    private async Task SyncBolusesAsync(
        TwiistStatus status, bool namesEveryDose, SyncResult result, HashSet<SyncDataType> activeTypes,
        TwiistConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var boluses = _insulinMapper.MapBoluses(status.InsulinHistory).ToList();
        var removed = namesEveryDose && _insulinMapper.AnswerOf(status.InsulinHistory) is { } answer
            ? await RemovedAsync(answer, [], publisher => publisher.GetStoredBolusesAsync(
                ConnectorSource, answer.After, answer.Before, cancellationToken))
            : [];
        var landed = await PublishRecordTypeAsync(result, activeTypes, boluses, config, cancellationToken);
        await DeleteBolusesOfNothingAsync(_insulinMapper.BolusesOfNothing(status.InsulinHistory), cancellationToken);
        if (landed || boluses.Count == 0)
            await DeleteRemovedAsync(removed, cancellationToken);
    }

    private async Task SyncCarbIntakeAsync(
        TwiistStatus status, bool namesEveryMeal, SyncResult result, HashSet<SyncDataType> activeTypes,
        TwiistConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var ids = _mealMapper.StoredIds(status.MealHistory);
        var stored = ids.Count > 0 && Publisher is { IsAvailable: true } publisher
            ? await publisher.Treatments.GetStoredCarbIntakesAsync(ids, cancellationToken)
            : null;
        var meals = _mealMapper.MapMeals(status.MealHistory, stored).ToList();
        var removed = namesEveryMeal && _mealMapper.AnswerOf(status.MealHistory, meals) is { } answer
            ? await RemovedAsync(answer, stored?.Values ?? [], publisher => publisher.GetStoredCarbIntakesAsync(
                ConnectorSource, answer.After, answer.Before, cancellationToken))
            : [];
        var landed = await PublishRecordTypeAsync(result, activeTypes, meals, config, cancellationToken);
        if (landed || meals.Count == 0)
            await DeleteRemovedAsync(removed, cancellationToken);
    }

    /// <summary>The stored records that twiist removed, read before the publish, which stores what the answer names.</summary>
    /// <param name="answer">What the package says.</param>
    /// <param name="named">Stored records read by the ids of the package, which can lie before the range of the answer.</param>
    /// <param name="read">Reads the stored records of the range.</param>
    private async Task<IReadOnlyList<T>> RemovedAsync<T>(
        SourceAnswer answer, IEnumerable<T> named, Func<ITreatmentPublisher, Task<IReadOnlyList<T>>> read) where T : IV4Record, IPersonEditable
    {
        if (Publisher is not { IsAvailable: true } publisher)
            return [];

        var stored = await read(publisher.Treatments);
        return answer.Knows([.. named, .. stored]) ? answer.Removed(stored) : [];
    }

    private async Task SyncTempBasalsAsync(
        TwiistStatus status, SyncResult result, HashSet<SyncDataType> activeTypes,
        TwiistConnectorConfiguration config, CancellationToken cancellationToken)
    {
        var scheduledRate = _tempBasalMapper.ParseScheduledRate(status.Details?.BasalRateUnitsPerHour);
        var suspensions = _tempBasalMapper.MapSuspensions(status.InsulinHistory);
        var resumedAt = _tempBasalMapper.LoneResume(status.InsulinHistory);
        List<TempBasal> tempBasals;
        try
        {
            tempBasals = [.. _tempBasalMapper.MapTempBasals(status.InsulinDelivery?.Data, scheduledRate), .. suspensions];
        }
        catch (InvalidDataException ex)
        {
            RecordTypeSyncError(result, nameof(SyncDataType.TempBasals), ex);
            tempBasals = [.. suspensions];
            // A resume ends a stored suspension only when no delivery lies between the two, which is not known here.
            resumedAt = null;
            if (tempBasals.Count == 0)
                return;
        }

        var positionOf = _tempBasalMapper.PositionReader(status.InsulinHistory);

        // Every package holds the last hours again, so an interval first read without a scheduled rate can still get
        // its rate, and a suspension first read while it ran its end.
        await PublishRecordTypeAsync(result, activeTypes, tempBasals, config, cancellationToken,
            publish: async (publisher, spans, source, origin, token) =>
            {
                var completed = await publisher.Treatments.CompleteTempBasalsAsync(
                    spans, source, origin, token, resumedAt);
                return await publisher.Treatments.PublishTempBasalsAsync(
                    spans, source, origin, token, positionOf: positionOf, scheduleAsRead: true) && completed;
            });
    }

    /// <summary>
    /// Resolves the PWD id to follow. Uses the configured id when present (advanced override),
    /// otherwise auto-discovers it from the follower overviews endpoint. When no
    /// single patient can be determined, returns the reason the web app words and the detail for the log.
    /// </summary>
    private async Task<(string? PwdId, ConnectorSyncReason? Reason, string? Error)> ResolvePatientIdAsync(
        TwiistConnectorConfiguration config, TokenSession session, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(config.PatientId))
            return (config.PatientId, null, null);

        var overviews = await FetchOverviewsAsync(config, session, cancellationToken);

        if (overviews == null)
            return (null, RequestFailure,
                "Could not reach Twiist. Nocturne will try again at the next sync.");

        if (overviews.Count == 0)
            return (null, ConnectorSyncReason.TwiistFollowsNobody,
                "Connected to Twiist, but this account is not following anyone. In the Twiist app, " +
                "share data with this account (or sign in with the account the data is shared with), then sync again.");

        var withId = overviews.Where(o => !string.IsNullOrWhiteSpace(o.PwdId)).ToList();

        if (withId.Count == 1)
        {
            _logger.LogInformation("[{Source}] Auto-discovered Twiist patient from overviews", ConnectorSource);
            return (withId[0].PwdId, null, null);
        }

        if (withId.Count == 0)
            return (null, ConnectorSyncReason.FetchFailed,
                "Connected to Twiist, but no shared patient id was returned. Confirm data sharing is active in the Twiist app, then sync again.");

        // More than one followed patient: we can't pick automatically.
        var names = string.Join(", ", withId.Select(o => o.PwdNickname ?? o.PwdId));
        return (null, ConnectorSyncReason.TwiistFollowsSeveral,
            $"This Twiist account follows multiple people ({names}). Following more than one person isn't supported yet.");
    }

    private async Task<List<TwiistOverview>?> FetchOverviewsAsync(
        TwiistConnectorConfiguration config, TokenSession session, CancellationToken cancellationToken)
    {
        return await ExecuteWithRetryAsync(
            async () => await FetchOverviewsCoreAsync(session.Token, cancellationToken),
            session.ReauthenticateAsync,
            maxRetries: config.MaxRetryAttempts,
            operationName: "FetchTwiistOverviews",
            cancellationToken: cancellationToken);
    }

    private async Task<List<TwiistOverview>?> FetchOverviewsCoreAsync(
        string accessToken, CancellationToken cancellationToken)
    {
        var url = $"{TwiistConstants.FollowerServiceBaseUrl}{TwiistConstants.OverviewsPath}";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        request.Headers.Add("User-Agent", TwiistConstants.UserAgent);

        var response = await _httpClient.SendAsync(request, cancellationToken);

        await response.EnsureSuccessWithBodyAsync(cancellationToken);

        return
        [
            .. ConnectorFaults.NonNullRecords(
                await DeserializeResponseAsync<List<TwiistOverview>>(response), _logger, ConnectorSource, "Twiist overview"),
        ];
    }

    private async Task<TwiistPackage?> FetchPackageAsync(
        string pwdId, TwiistConnectorConfiguration config, TokenSession session, CancellationToken cancellationToken)
    {
        var result = await ExecuteWithRetryAsync(
            async () => await FetchPackageCoreAsync(session.Token, pwdId, cancellationToken),
            session.ReauthenticateAsync,
            maxRetries: config.MaxRetryAttempts,
            operationName: "FetchTwiistPackage",
            cancellationToken: cancellationToken);

        return result;
    }

    private async Task<TwiistPackage?> FetchPackageCoreAsync(
        string accessToken, string pwdId, CancellationToken cancellationToken)
    {
        var url = $"{TwiistConstants.FollowerServiceBaseUrl}/pwd/{pwdId.ToLowerInvariant()}/package";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        request.Headers.Add("User-Agent", TwiistConstants.UserAgent);

        var response = await _httpClient.SendAsync(request, cancellationToken);

        await response.EnsureSuccessWithBodyAsync(cancellationToken);

        return await DeserializeResponseAsync<TwiistPackage>(response);
    }
}
