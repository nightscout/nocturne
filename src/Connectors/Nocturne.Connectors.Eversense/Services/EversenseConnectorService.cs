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
    ///     Selects the appropriate patient from the patient list.
    ///     If only one patient, auto-selects. If multiple, matches by username (case-insensitive).
    /// </summary>
    public static EversensePatientDatum? SelectPatient(
        IReadOnlyList<EversensePatientDatum> patients,
        string? patientUsername)
    {
        if (patients.Count == 0)
            return null;

        if (patients.Count == 1)
            return patients[0];

        // Multiple patients require a configured username
        if (string.IsNullOrEmpty(patientUsername))
            return null;

        return patients.FirstOrDefault(p =>
            string.Equals(p.UserName, patientUsername, StringComparison.OrdinalIgnoreCase));
    }

    /// <inheritdoc />
    protected override bool NeedsSignIn(SyncRequest request, EversenseConnectorConfiguration config) =>
        ResolveActiveTypes(request, config).Contains(SyncDataType.Glucose);

    /// <remarks>A range reads the point too: see <see cref="FetchHistoryAsync"/>.</remarks>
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
                // Multiple followed patients and none matched the configured username.
                result.Success = false;
                result.Reason = ConnectorSyncReason.EversenseFollowsSeveral;
                result.Errors.Add(
                    "This Eversense account follows multiple people (" +
                    string.Join(", ", patients.Select(p => p.UserName)) +
                    "). Set the patient username to the one you want to sync, then sync again.");
                return result;
            }

            var now = Clock.GetUtcNow().UtcDateTime;
            var history = await FetchHistoryAsync(config, session, patient, request, now, cancellationToken);
            if (history.Failure is { } failure)
                RecordFetchFailure(
                    result, "Eversense did not give all of the glucose history. Nocturne will ask for it again.", failure);

            // The publish moves the resume point past what was not read, so what is owed is stored first and
            // what has been read is taken off it only once it is stored.
            var owedAtLeast = history.Owed?.Hull(history.OwedBefore) ?? history.OwedBefore;
            if (owedAtLeast != history.OwedBefore)
                await OweHistoryAsync(owedAtLeast, cancellationToken);

            var records = MergeReadings(history.Records, _mapper.Map(patient, config.Server));
            if (records.Count == 0)
            {
                if (history.Owed != owedAtLeast)
                    await OweHistoryAsync(history.Owed, cancellationToken);
                _logger.LogDebug(
                    "[{ConnectorSource}] No readings for patient {Patient}",
                    ConnectorSource,
                    patient.UserName);
                return result;
            }

            _logger.LogInformation(
                "[{ConnectorSource}] Publishing {Count} reading(s), {HistoryCount} from history",
                ConnectorSource,
                records.Count,
                history.Records.Count);

            if (await PublishRecordTypeAsync(result, activeTypes, records, config, cancellationToken)
                && history.Owed != owedAtLeast)
                await OweHistoryAsync(history.Owed, cancellationToken);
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

    /// <summary>
    ///     The latest reading wins over a history row at the same instant, since only it carries a trend.
    /// </summary>
    internal static List<SensorGlucose> MergeReadings(IEnumerable<SensorGlucose> history, SensorGlucose? latest)
    {
        var byMills = new Dictionary<long, SensorGlucose>();
        foreach (var record in history)
            byMills[record.Mills] = record;
        if (latest != null)
            byMills[latest.Mills] = latest;

        return byMills.Values.OrderBy(r => r.Mills).ToList();
    }

    /// <summary>The resume-state keys of the ends of the glucose history still owed (<see cref="OwedHistory"/>).</summary>
    private const string OwedFromKey = "history-owed-from";

    /// <inheritdoc cref="OwedFromKey"/>
    private const string OwedToKey = "history-owed-to";

    /// <summary>
    ///     A stretch of glucose history no run has read, although a newer reading is stored: the newest
    ///     reading comes from the patient list, so it moves the resume point past a history that failed.
    ///     A scheduled run asks for it again until it is read or older than the source's reach.
    /// </summary>
    /// <remarks>
    ///     Not in <see cref="BaseConnectorService{TConfig}.ResumeStamps"/>: a cursor reset must not give up
    ///     history the store does not hold.
    /// </remarks>
    private sealed record OwedHistory(DateTime From, DateTime To)
    {
        /// <summary>One stretch covering this one and <paramref name="other"/>.</summary>
        public OwedHistory Hull(OwedHistory? other) =>
            other is null ? this : new(TimeBounds.Earlier(From, other.From), TimeBounds.Later(To, other.To));
    }

    private async Task<OwedHistory?> OwedHistoryAsync(CancellationToken cancellationToken) =>
        await ResumeStampAsync(OwedFromKey, cancellationToken) is { } from
        && await ResumeStampAsync(OwedToKey, cancellationToken) is { } to
            ? new OwedHistory(from, to)
            : null;

    private Task OweHistoryAsync(OwedHistory? owed, CancellationToken cancellationToken) =>
        SetResumeStampsAsync(
            new Dictionary<string, DateTime?> { [OwedFromKey] = owed?.From, [OwedToKey] = owed?.To }, cancellationToken);

    /// <summary>What one run read of the glucose history.</summary>
    /// <param name="Records">The readings of every window that answered.</param>
    /// <param name="OwedBefore">The history owed when the run began.</param>
    /// <param name="Owed">The history owed once <paramref name="Records"/> are stored.</param>
    /// <param name="Failure">Why a window did not answer, or null when each did.</param>
    private sealed record HistoryRead(
        IReadOnlyList<SensorGlucose> Records, OwedHistory? OwedBefore, OwedHistory? Owed, ConnectorSyncReason? Failure);

    /// <summary>
    ///     Reads the glucose history of <paramref name="patient"/> over the request's window, then, on a
    ///     scheduled run that read all of it, the history still owed. What the run leaves unread above
    ///     the resume point is owed, on a range too, since its newest reading moves that point as well.
    /// </summary>
    private async Task<HistoryRead> FetchHistoryAsync(
        EversenseConnectorConfiguration config,
        TokenSession session,
        EversensePatientDatum patient,
        SyncRequest request,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var owed = await OwedHistoryAsync(cancellationToken);
        if (patient.UserId <= 0)
        {
            _logger.LogWarning(
                "[{ConnectorSource}] Followed patient has no user id; skipping glucose history",
                ConnectorSource);
            return new([], owed, owed, null);
        }

        var records = new List<SensorGlucose>();
        var end = HistoryEnd(now);
        var readTo = request.To ?? end;
        var (readFrom, failure) = await ReadHistoryAsync(
            config, session, patient, ConcreteWindowStart(request, ResumeFamily.Glucose), readTo, records, cancellationToken);

        var unreadBelow = readTo < now ? end : readFrom;
        var resumePoint = TimeBounds.Later(
            request.Resume.Point(ResumeFamily.Glucose) ?? DefaultInitialSyncFloor(), HistoryStart(config));
        if (resumePoint < unreadBelow)
            return new(records, owed, new OwedHistory(resumePoint, unreadBelow).Hull(owed), failure);

        if (owed is null || !request.Resume.Scheduled)
            return new(records, owed, owed, failure);

        (readFrom, failure) = await ReadHistoryAsync(
            config, session, patient, owed.From, owed.To, records, cancellationToken);
        return new(records, owed, failure is null ? null : owed with { To = readFrom }, failure);
    }

    /// <summary>
    ///     Reads the windows from <paramref name="from"/> to <paramref name="to"/> into
    ///     <paramref name="records"/>, newest first, and stops at one that fails: a window the source never
    ///     answers then holds back only what is older.
    /// </summary>
    /// <returns>Where the stretch read starts, and why the window below it failed, null when none did.</returns>
    private async Task<(DateTime ReadFrom, ConnectorSyncReason? Failure)> ReadHistoryAsync(
        EversenseConnectorConfiguration config,
        TokenSession session,
        EversensePatientDatum patient,
        DateTime from,
        DateTime to,
        List<SensorGlucose> records,
        CancellationToken cancellationToken)
    {
        foreach (var (start, end) in HistoryWindows(from, to, HistoryStart(config)).Reverse())
        {
            IReadOnlyList<EversenseUserEvent>? events;
            ConnectorSyncReason? failure;
            try
            {
                events = await FetchHistoryWindowAsync(config, session, patient, start, end, cancellationToken);
                failure = events is null ? RequestFailure : null;
            }
            // The retry loop throws once its attempts are spent.
            catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken) && !ConnectorFaults.IsFinalRefusal(ex))
            {
                events = null;
                failure = ConnectorFaults.ReasonOf(ex) ?? RequestFailure;
            }

            if (events is null)
            {
                _logger.LogWarning(
                    "[{ConnectorSource}] Glucose history from {Start:O} to {End:O} was not answered",
                    ConnectorSource,
                    start,
                    end);
                return (end, failure);
            }

            records.AddRange(_mapper.MapHistory(events));
        }

        return (from, null);
    }

    private Task<List<EversenseUserEvent>?> FetchHistoryWindowAsync(
        EversenseConnectorConfiguration config,
        TokenSession session,
        EversensePatientDatum patient,
        DateTime start,
        DateTime end,
        CancellationToken cancellationToken)
    {
        var url = $"{EversenseConstants.DataBaseUrl(config.Server)}{EversenseConstants.Endpoints.GetFollowingUserSensorGlucose}" +
                  $"?UserID={patient.UserId}" +
                  $"&startDate={Uri.EscapeDataString(start.ToString(EversenseConstants.HistoryDateFormat, CultureInfo.InvariantCulture))}" +
                  $"&endDate={Uri.EscapeDataString(end.ToString(EversenseConstants.HistoryDateFormat, CultureInfo.InvariantCulture))}";

        return ExecuteWithRetryAsync(
            async () =>
            {
                using var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
                var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException(
                        $"HTTP {(int)response.StatusCode} {response.StatusCode}",
                        null,
                        response.StatusCode);

                return await DeserializeResponseAsync<List<EversenseUserEvent>>(response, cancellationToken) ?? [];
            },
            reAuthenticateOnUnauthorized: session.ReauthenticateAsync,
            maxRetries: config.MaxRetryAttempts,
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
