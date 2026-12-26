using System.Globalization;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Eversense.Configurations;
using Nocturne.Connectors.Eversense.Mappers;
using Nocturne.Connectors.Eversense.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Eversense.Services;

/// <summary>
///     Connector service for Eversense Now data source.
///     Writes SensorGlucose records from the Eversense care API the Eversense NOW follower app reads:
///     the followed patient's latest reading from the following-patient list, plus the glucose history
///     since the last stored reading from the user-event feed.
/// </summary>
public class EversenseConnectorService
    : TokenConnectorService<EversenseConnectorConfiguration, EversenseAuthTokenProvider>
{
    private readonly EversenseSensorGlucoseMapper _mapper;

    public EversenseConnectorService(
        HttpClient httpClient,
        IConnectorServerResolver<EversenseConnectorConfiguration> serverResolver,
        ILogger<EversenseConnectorService> logger,
        IRetryDelayStrategy retryDelayStrategy,
        EversenseAuthTokenProvider tokenProvider,
        TimeProvider timeProvider,
        IConnectorPublisher? publisher = null
    )
        : base(httpClient, serverResolver, logger, retryDelayStrategy, tokenProvider, timeProvider, publisher)
    {
        _mapper = new EversenseSensorGlucoseMapper(logger);
    }

    public override string ServiceName => "Eversense Now";

    /// <summary>
    ///     The person to read: the configured one (case-insensitive), or the only one the account follows when
    ///     none is configured. Null rather than another person, since alerts and doses follow the readings
    ///     that are stored.
    /// </summary>
    public static EversensePatientDatum? SelectPatient(
        IReadOnlyList<EversensePatientDatum> patients,
        string? patientUsername)
    {
        if (string.IsNullOrWhiteSpace(patientUsername))
            return patients.Count == 1 ? patients[0] : null;

        return patients.FirstOrDefault(p =>
            string.Equals(p.UserName, patientUsername.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <inheritdoc />
    protected override bool NeedsSignIn(SyncRequest request, EversenseConnectorConfiguration config) =>
        ResolveActiveTypes(request, config).Contains(SyncDataType.Glucose);

    /// <remarks>A range reads the point too: see <see cref="SyncHistoryAsync"/>.</remarks>
    protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, EversenseConnectorConfiguration config) =>
        [ResumeFamily.Glucose];

    /// <summary>
    ///     Publishes the latest reading and the glucose history, each also when the other is missing.
    /// </summary>
    protected override async Task<SyncResult> SyncWithTokenAsync(
        SyncRequest request,
        EversenseConnectorConfiguration config,
        TokenSession session,
        CancellationToken cancellationToken)
    {
        var result = new SyncResult { Success = true };

        var activeTypes = ResolveActiveTypes(request, config);
        if (!activeTypes.Contains(SyncDataType.Glucose))
        {
            return result;
        }

        try
        {
            var patients = await FetchPatientListAsync(config, session, cancellationToken);

            if (patients == null)
            {
                // Token acquisition or the API call failed (already tracked). Surface as unhealthy
                // so the failure is visible rather than looking like a successful empty sync.
                RecordFetchFailure(
                    result, "Could not reach Eversense. Nocturne will try again at the next sync.", RequestFailure);
                return result;
            }

            if (patients.Count == 0)
            {
                result.Success = false;
                result.Reason = ConnectorSyncReason.EversenseFollowsNobody;
                result.Errors.Add(
                    "Connected to Eversense, but this account is not following anyone in Eversense NOW. " +
                    "In the Eversense NOW app, have the sensor wearer invite this account as a follower and " +
                    "accept the invite, then sync again.");
                return result;
            }

            _logger.LogInformation(
                "[{ConnectorSource}] Retrieved {Count} patient(s) from Eversense",
                ConnectorSource,
                patients.Count);

            var patient = SelectPatient(patients, config.PatientUsername);

            if (patient == null)
            {
                var configured = !string.IsNullOrWhiteSpace(config.PatientUsername);
                result.Success = false;
                result.Reason = configured
                    ? ConnectorSyncReason.EversensePersonNotFollowed
                    : ConnectorSyncReason.EversenseFollowsSeveral;
                result.Errors.Add(
                    (configured
                        ? "This Eversense account does not follow the configured patient username. It follows "
                        : "This Eversense account follows multiple people (") +
                    string.Join(", ", patients.Select(p => p.UserName)) +
                    (configured ? "." : ").") +
                    " Set the patient username to the one you want to sync, then sync again.");
                return result;
            }

            var now = Clock.GetUtcNow().UtcDateTime;
            var latest = _mapper.Map(patient, config.Server);
            if (patient.UserId <= 0)
            {
                _logger.LogWarning(
                    "[{ConnectorSource}] Followed patient has no user id; skipping glucose history",
                    ConnectorSource);
                if (latest is not null)
                    await PublishRecordTypeAsync(result, activeTypes, [latest], config, cancellationToken);
                return result;
            }

            await SyncHistoryAsync(
                new HistorySync(result, activeTypes, config, session, patient, latest), request, now, cancellationToken);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            RecordSyncError(result, ex);
        }

        return result;
    }

    /// <summary>
    ///     The span of one history request. Kept to a day so a long catch-up is many small reads
    ///     rather than one the care API may refuse or truncate.
    /// </summary>
    internal static readonly TimeSpan HistoryChunk = TimeSpan.FromDays(1);

    /// <summary>
    ///     A first background sync reaches back one day; a longer import is a manual historical sync,
    ///     bounded by the connector's declared history reach.
    /// </summary>
    protected override DateTime? InitialSyncFloor => Clock.GetUtcNow().UtcDateTime.AddDays(-1);

    /// <summary>
    ///     The end of a read up to <paramref name="now"/>: five minutes past it, as the NOW app asks, so a
    ///     reading stamped by a transmitter clock slightly ahead is not cut off.
    /// </summary>
    internal static DateTime HistoryEnd(DateTime now) => now.AddMinutes(5);

    /// <summary>
    ///     The request windows for a sync from <paramref name="from"/> to <paramref name="to"/>, oldest
    ///     first, starting no earlier than <paramref name="historyStart"/>.
    /// </summary>
    internal static IReadOnlyList<(DateTime Start, DateTime End)> HistoryWindows(
        DateTime from, DateTime to, DateTime? historyStart)
    {
        var start = TimeBounds.Later(from, historyStart);

        var windows = new List<(DateTime, DateTime)>();
        for (var windowStart = start; windowStart < to; windowStart += HistoryChunk)
        {
            var windowEnd = windowStart + HistoryChunk;
            windows.Add((windowStart, TimeBounds.Earlier(windowEnd, to)));
        }

        return windows;
    }

    /// <summary>The vendor-state key <see cref="OwedHistory"/> is kept under.</summary>
    private const string OwedHistoryKey = "history-owed";

    /// <summary>
    ///     How long one history request may take. Shorter than the client's own timeout, so that a history
    ///     feed that hangs ends inside the time a run has rather than failing the run.
    /// </summary>
    internal static readonly TimeSpan HistoryRequestTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    ///     The most attempts at one window of the newest history. More, with the waits between them, would
    ///     outlast the time a run has while the feed is down.
    /// </summary>
    private const int MaxHistoryAttempts = 2;

    /// <summary>How many windows of one read may fail before the read stops asking.</summary>
    internal const int FailedWindowLimit = 3;

    /// <summary>
    ///     The glucose history of one patient that no run has stored, although a newer reading may be: the
    ///     newest reading comes from the patient list, and moves the resume point past a history that failed.
    ///     A scheduled run asks for it again until it is stored or older than the source's reach.
    /// </summary>
    /// <param name="UserId">The patient. The history of another one the account follows is not owed.</param>
    /// <param name="From">Where it starts.</param>
    /// <param name="To">Where it ends.</param>
    private sealed record OwedHistory(long UserId, DateTime From, DateTime To)
    {
        /// <summary>One stretch covering this one and <paramref name="other"/>.</summary>
        public OwedHistory Hull(OwedHistory? other) =>
            other is null ? this : this with { From = TimeBounds.Earlier(From, other.From), To = TimeBounds.Later(To, other.To) };
    }

    /// <summary>What every step of one run's history sync works with.</summary>
    private sealed record HistorySync(
        SyncResult Result,
        HashSet<SyncDataType> ActiveTypes,
        EversenseConnectorConfiguration Config,
        TokenSession Session,
        EversensePatientDatum Patient,
        SensorGlucose? Latest);

    /// <summary>
    ///     Stores the latest reading, then the history of the request's window, then on a scheduled run the
    ///     history still owed. Each is published before the next is asked for, so history that is slow or
    ///     does not answer holds back no newer reading.
    /// </summary>
    /// <remarks>
    ///     Everything above the resume point is recorded as owed before the latest reading moves that point,
    ///     and taken off again once it is stored, so a run that ends anywhere leaves no gap unrecorded. A
    ///     range moves the point as well, and owes what it did not read above it.
    /// </remarks>
    private async Task SyncHistoryAsync(
        HistorySync sync, SyncRequest request, DateTime now, CancellationToken cancellationToken)
    {
        var reach = HistoryStart(sync.Config);
        var stored = await VendorStateAsync<OwedHistory>(OwedHistoryKey, cancellationToken);
        var earlier = stored?.UserId == sync.Patient.UserId && (reach is null || stored.To > reach) ? stored : null;
        var resumePoint = TimeBounds.Later(
            request.Resume.Point(ResumeFamily.Glucose) ?? DefaultInitialSyncFloor(), reach);
        var since = new OwedHistory(sync.Patient.UserId, resumePoint, HistoryEnd(now));

        await SetVendorStateAsync(OwedHistoryKey, since.Hull(earlier), cancellationToken);
        if (sync.Latest is not null
            && !await PublishRecordTypeAsync(sync.Result, sync.ActiveTypes, [sync.Latest], sync.Config, cancellationToken))
            return;

        var asked = since with
        {
            From = ConcreteWindowStart(request, ResumeFamily.Glucose),
            To = request.To ?? since.To,
        };
        var unread = await ReadAndStoreAsync(sync, asked, Math.Min(sync.Config.MaxRetryAttempts, MaxHistoryAttempts), cancellationToken);

        // A range that ends in the past, or starts after the resume point, leaves the rest of the stretch owed.
        var owed = asked.To >= now && asked.From <= resumePoint
            ? unread is null || unread.To <= resumePoint ? null : unread with { From = TimeBounds.Later(unread.From, resumePoint) }
            : since;
        if (owed is null && earlier is not null && request.Resume.Scheduled)
            // One attempt: the next run asks again, and the delays between attempts would hold up this one.
            owed = await ReadAndStoreAsync(sync, earlier, attempts: 1, cancellationToken);
        else
            owed = owed?.Hull(earlier) ?? earlier;

        await SetVendorStateAsync(OwedHistoryKey, owed, cancellationToken);
    }

    /// <summary>Reads <paramref name="stretch"/> and publishes what answered.</summary>
    /// <returns>The part of the stretch that is not stored, or null when all of it is.</returns>
    private async Task<OwedHistory?> ReadAndStoreAsync(
        HistorySync sync, OwedHistory stretch, int attempts, CancellationToken cancellationToken)
    {
        var (records, unread, failure) = await ReadHistoryAsync(sync, stretch, attempts, cancellationToken);
        if (failure is { } reason)
            RecordFetchFailure(
                sync.Result, "Eversense did not give all of the glucose history.", reason);

        // Only the latest reading carries a trend, so the history row at its instant is left out. A row on
        // the edge of two windows is in both.
        records.RemoveAll(record => record.Mills == sync.Latest?.Mills);
        if (records.Count == 0)
            return unread;

        _logger.LogInformation(
            "[{ConnectorSource}] Publishing {Count} reading(s) from history",
            ConnectorSource,
            records.Count);

        return await PublishRecordTypeAsync(
            sync.Result, sync.ActiveTypes, [.. records.DistinctBy(record => record.Mills).OrderBy(record => record.Mills)], sync.Config, cancellationToken)
            ? unread
            : stretch;
    }

    /// <summary>
    ///     Reads the windows of <paramref name="stretch"/>, newest first. A window that fails is passed over,
    ///     and the ones after it get one attempt each. The read stops after <see cref="FailedWindowLimit"/>
    ///     failures, at one that says the rate is limited, or when a scheduled run has spent its backfill time.
    /// </summary>
    private async Task<(List<SensorGlucose> Records, OwedHistory? Unread, ConnectorSyncReason? Failure)> ReadHistoryAsync(
        HistorySync sync, OwedHistory stretch, int attempts, CancellationToken cancellationToken)
    {
        var records = new List<SensorGlucose>();
        OwedHistory? unread = null;
        ConnectorSyncReason? failure = null;
        var failures = 0;
        foreach (var (start, end) in HistoryWindows(stretch.From, stretch.To, HistoryStart(sync.Config)).Reverse())
        {
            if (failures == FailedWindowLimit || BackfillBudgetSpent)
                return (records, new OwedHistory(stretch.UserId, stretch.From, end).Hull(unread), failure);

            try
            {
                var events = await FetchHistoryWindowAsync(
                    sync, start, end, failures == 0 ? attempts : 1, cancellationToken);
                if (events is not null)
                {
                    records.AddRange(_mapper.MapHistory(events));
                    continue;
                }

                failure = RequestFailure.Reason;
            }
            // The retry loop throws once its attempts are spent.
            catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken) && !ConnectorFaults.IsFinalRefusal(ex))
            {
                failure = ConnectorFaults.ReasonOf(ex) ?? RequestFailure.Reason;
            }

            failures = failure == ConnectorSyncReason.RateLimited ? FailedWindowLimit : failures + 1;
            unread = new OwedHistory(stretch.UserId, start, end).Hull(unread);
            _logger.LogWarning(
                "[{ConnectorSource}] Glucose history from {Start:O} to {End:O} was not answered",
                ConnectorSource,
                start,
                end);
        }

        return (records, unread, failure);
    }

    private Task<List<EversenseUserEvent>?> FetchHistoryWindowAsync(
        HistorySync sync, DateTime start, DateTime end, int attempts, CancellationToken cancellationToken)
    {
        var url = $"{EversenseConstants.DataBaseUrl(sync.Config.Server)}{EversenseConstants.Endpoints.GetFollowingUserSensorGlucose}" +
                  $"?UserID={sync.Patient.UserId}" +
                  $"&startDate={Uri.EscapeDataString(start.ToString(EversenseConstants.HistoryDateFormat, CultureInfo.InvariantCulture))}" +
                  $"&endDate={Uri.EscapeDataString(end.ToString(EversenseConstants.HistoryDateFormat, CultureInfo.InvariantCulture))}";

        return ExecuteWithRetryAsync(
            async () =>
            {
                using var timeout = new CancellationTokenSource(HistoryRequestTimeout, Clock);
                using var either = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
                using var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sync.Session.Token);
                var response = await _httpClient.SendAsync(httpRequest, either.Token);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException(
                        $"HTTP {(int)response.StatusCode} {response.StatusCode}",
                        null,
                        response.StatusCode);

                return await DeserializeResponseAsync<List<EversenseUserEvent>>(response, either.Token) ?? [];
            },
            reAuthenticateOnUnauthorized: sync.Session.ReauthenticateAsync,
            maxRetries: attempts,
            operationName: "FetchEversenseGlucoseHistory",
            cancellationToken: cancellationToken
        );
    }

    /// <summary>
    ///     Calls the Eversense data API to retrieve the following-patient list with current glucose values.
    /// </summary>
    private async Task<List<EversensePatientDatum>?> FetchPatientListAsync(
        EversenseConnectorConfiguration config,
        TokenSession session,
        CancellationToken cancellationToken)
    {
        var dataBaseUrl = EversenseConstants.DataBaseUrl(config.Server);
        var url = $"{dataBaseUrl}{EversenseConstants.Endpoints.GetFollowingPatientList}";

        var result = await ExecuteWithRetryAsync(
            async () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
                var response = await _httpClient.SendAsync(request, cancellationToken);

                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException(
                        $"HTTP {(int)response.StatusCode} {response.StatusCode}",
                        null,
                        response.StatusCode);
                }

                var patients = await DeserializeResponseAsync<List<EversensePatientDatum>>(response, cancellationToken);
                return ConnectorFaults.NonNullRecords(patients, _logger, ConnectorSource, "Eversense patient").ToList();
            },
            reAuthenticateOnUnauthorized: session.ReauthenticateAsync,
            maxRetries: config.MaxRetryAttempts,
            operationName: "FetchEversensePatientList",
            cancellationToken: cancellationToken
        );

        return result;
    }
}
