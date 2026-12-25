using System.IdentityModel.Tokens.Jwt;
using System.Net;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.FreeStyle.Configurations;
using Nocturne.Connectors.FreeStyle.Mappers;
using Nocturne.Connectors.FreeStyle.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.FreeStyle.Services;

/// <summary>
///     Connector service for LibreLinkUp data source.
/// </summary>
public class LibreConnectorService(
    HttpClient httpClient,
    IConnectorServerResolver<LibreLinkUpConnectorConfiguration> serverResolver,
    ILogger<LibreConnectorService> logger,
    IRetryDelayStrategy retryDelayStrategy,
    LibreLinkAuthTokenProvider tokenProvider,
    TimeProvider timeProvider,
    IConnectorPublisher? publisher = null
)
    : TokenConnectorService<LibreLinkUpConnectorConfiguration, LibreLinkAuthTokenProvider>(
        httpClient,
        serverResolver,
        logger,
        retryDelayStrategy,
        tokenProvider,
        timeProvider,
        publisher
    )
{
    private readonly LibreSensorGlucoseMapper _sensorGlucoseMapper = new(logger);

    private string _accountIdHash = string.Empty;
    private LibreSensor? _currentSensor;
    private string? _bearerToken;
    private LibreUserConnection? _selectedConnection;

    /// <summary>Why the last connections lookup failed; null when it was answered.</summary>
    private ConnectorSyncReason? _connectionsFailure;

    /// <summary>
    ///     Why the last connections lookup named nobody to read, and the detail for the log; null when it chose
    ///     a person or was not answered.
    /// </summary>
    private (ConnectorSyncReason Reason, string Error)? _nobodyChosen;

    /// <summary>Whether the last connections lookup was refused with a 401, LibreLinkUp's answer to a session it ended.</summary>
    private bool _connectionsRefusedSession;

    /// <summary>Whether the run has replaced a refused session; see <see cref="SignInAgainAsync"/>.</summary>
    private bool _signedInAgain;

    private Dictionary<string, string>? RequestHeaders
    {
        get
        {
            Dictionary<string, string>? headers = null;

            if (!string.IsNullOrWhiteSpace(_accountIdHash))
            {
                headers = new Dictionary<string, string> { { "Account-Id", _accountIdHash } };
            }

            if (!string.IsNullOrEmpty(_bearerToken))
            {
                headers ??= new Dictionary<string, string>();
                headers["Authorization"] = $"Bearer {_bearerToken}";
            }

            return headers;
        }
    }

    public override string ServiceName => "LibreLinkUp";

    private async Task ApplyTokenAsync(
        LibreLinkUpConnectorConfiguration config, string token, CancellationToken cancellationToken)
    {
        _accountIdHash = string.Empty;

        try
        {
            var handler = new JwtSecurityTokenHandler();
            var jwt = handler.ReadToken(token) as JwtSecurityToken;
            if (jwt is null) _logger.LogWarning("LibreLinkUp token is not a valid JWT");

            if (jwt is not null)
            {
                var claim = jwt.Claims.FirstOrDefault(c => c.Type == "id");
                if (claim?.Value is { Length: > 0 } value) _accountIdHash = HashUtils.Sha256Hex(value);
                if (_accountIdHash.Length == 0) _logger.LogWarning("LibreLinkUp token missing id claim");
            }
        }
        catch (ArgumentException)
        {
            _logger.LogWarning("LibreLinkUp token is not a valid JWT");
        }

        _bearerToken = token;

        await LoadConnectionsAsync(config, cancellationToken);

        TrackSuccessfulRequest();
    }

    /// <summary>
    ///     Fetches SensorGlucose records from the LibreLinkUp API. Null when the fetch could not
    ///     complete, which the sync reports as a failure; an empty list is the source's answer of
    ///     nothing new.
    /// </summary>
    private async Task<List<SensorGlucose>?> FetchSensorGlucoseAsync(
        LibreLinkUpConnectorConfiguration config, TokenSession session, DateTime? since, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_selectedConnection?.PatientId))
        {
            _logger.LogError("Invalid LibreLinkUp patient id");
            TrackFailedRequest("Invalid patient id", _connectionsFailure);
            return null;
        }

        var result = await ExecuteWithRetryAsync(
            // A new sign-in chooses the person again, and can find nobody to read.
            async () => _selectedConnection is { } person
                ? await FetchSensorGlucoseCoreAsync(
                    _serverResolver.BuildUrl(config,
                        string.Format(LibreLinkUpConstants.ApiPaths.GraphData, person.PatientId)),
                    since,
                    cancellationToken)
                : null,
            () => SignInAgainAsync(config, session, cancellationToken),
            maxRetries: config.MaxRetryAttempts,
            operationName: "FetchSensorGlucoseData",
            cancellationToken: cancellationToken
        );

        if (result is null && _connectionsFailure is { } lookupFailure)
            NoteRequestFailure(lookupFailure);
        return result;
    }

    /// <summary>
    ///     Replaces a session LibreLinkUp refused, whichever request it refused, once in a run: a
    ///     refusal of the new session is not about the session.
    /// </summary>
    /// <returns>Whether the sign-in was accepted.</returns>
    /// <exception cref="SourceRefusedAccessException">The run had already signed in again.</exception>
    private async Task<bool> SignInAgainAsync(
        LibreLinkUpConnectorConfiguration config, TokenSession session, CancellationToken cancellationToken)
    {
        if (_signedInAgain)
            throw new SourceRefusedAccessException(
                AccessRefusedMessage,
                new HttpRequestException("LibreLinkUp refused a new session", null, HttpStatusCode.Unauthorized));

        _signedInAgain = true;
        _selectedConnection = null;
        if (!await session.ReauthenticateAsync())
            return false;

        await ApplyTokenAsync(config, session.Token, cancellationToken);
        return true;
    }

    /// <inheritdoc />
    protected override bool NeedsSignIn(SyncRequest request, LibreLinkUpConnectorConfiguration config) =>
        WantsSensorGraph(ResolveActiveTypes(request, config));

    protected override IEnumerable<ResumeKey> ResumesFrom(SyncRequest request, LibreLinkUpConnectorConfiguration config) =>
        [ResumeFamily.Glucose];

    // The sensor arrives with the glucose graph, so a run wanting only device events still fetches it.
    private static bool WantsSensorGraph(HashSet<SyncDataType> activeTypes) =>
        activeTypes.Contains(SyncDataType.Glucose) || activeTypes.Contains(SyncDataType.DeviceEvents);

    /// <summary>
    ///     Performs sync, publishing SensorGlucose records directly to the V4 data store.
    /// </summary>
    protected override async Task<SyncResult> SyncWithTokenAsync(
        SyncRequest request,
        LibreLinkUpConnectorConfiguration config,
        TokenSession session,
        CancellationToken cancellationToken)
    {
        var result = new SyncResult { Success = true };

        var activeTypes = ResolveActiveTypes(request, config);
        if (!WantsSensorGraph(activeTypes))
        {
            return result;
        }

        _signedInAgain = false;
        if (session.Token != _bearerToken || _selectedConnection == null)
        {
            _logger.LogInformation("Token renewed or missing connection, loading the account's connections");
            await ApplyTokenAsync(config, session.Token, cancellationToken);

            if (_connectionsRefusedSession && !await SignInAgainAsync(config, session, cancellationToken))
                return AuthenticationFailedResult();
        }

        try
        {
            var sensorGlucose = await FetchSensorGlucoseAsync(
                config, session, GaplessWindowStart(request, ResumeFamily.Glucose), cancellationToken);

            if (sensorGlucose == null)
            {
                if (_nobodyChosen is { } nobody)
                {
                    RecordNamedFailure(result, nobody.Reason, nobody.Error);
                    return result;
                }

                RecordFetchFailure(result, SyncDataType.Glucose, activeTypes);
                RecordFetchFailure(result, SyncDataType.DeviceEvents, activeTypes);
                return result;
            }

            await PublishRecordTypeAsync(result, activeTypes,
                sensorGlucose, config, cancellationToken);

            List<DeviceEvent> sensorStarts = LibreSensorSessionMapper.ToSensorStart(_currentSensor) is { } start ? [start] : [];
            await PublishRecordTypeAsync(result, activeTypes,
                sensorStarts, config, cancellationToken);
        }
        catch (Exception ex) when (CallerCancellation.IsNot(ex, cancellationToken))
        {
            RecordSyncError(result, ex);
        }

        return result;
    }

    private async Task LoadConnectionsAsync(
        LibreLinkUpConnectorConfiguration config, CancellationToken cancellationToken)
    {
        _connectionsFailure = null;
        _nobodyChosen = null;
        _selectedConnection = null;
        _connectionsRefusedSession = false;
        try
        {
            var response = await GetWithHeadersAsync(
                _serverResolver.BuildUrl(config, LibreLinkUpConstants.ApiPaths.Connections),
                RequestHeaders,
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to load LibreLinkUp connections: {StatusCode}", response.StatusCode);
                _connectionsFailure = ConnectorFaults.ReasonOf(response.StatusCode);
                _connectionsRefusedSession = response.StatusCode == HttpStatusCode.Unauthorized;
                return;
            }

            var connectionsResponse = await DeserializeResponseAsync<LibreConnectionsResponse>(response);

            if (connectionsResponse?.Data is not { } followed)
            {
                _logger.LogWarning("The LibreLinkUp connections answer holds no list");
                _connectionsFailure = ConnectorSyncReason.AnswerUnreadable;
                return;
            }

            var connections = ConnectorFaults.NonNullRecords(
                followed, _logger, ConnectorSource, "LibreLinkUp connection");
            (_selectedConnection, _nobodyChosen) = ChooseConnection(connections, config.PatientId?.Trim() ?? string.Empty);
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
        {
            _connectionsFailure = ConnectorFaults.ReasonOf(ex);
            if (!TrackIfRefused(ex, "The connections lookup"))
                _logger.LogError(ex, "Error loading LibreLinkUp connections");
        }
    }

    /// <summary>
    ///     The person to read: the configured one, or the only one the account follows. Never another, since
    ///     alerts and doses follow the readings that are stored.
    /// </summary>
    /// <remarks>
    ///     The detail names the followed people by id alone: it is stored with the connector's health and served
    ///     with it. Their names go to the log, so an id can be told from another.
    /// </remarks>
    private (LibreUserConnection? Chosen, (ConnectorSyncReason Reason, string Error)? Nobody) ChooseConnection(
        IReadOnlyList<LibreUserConnection> connections, string patientId)
    {
        if (patientId.Length > 0)
        {
            return connections.FirstOrDefault(c => string.Equals(c.PatientId, patientId, StringComparison.OrdinalIgnoreCase)) is { } configured
                ? (configured, null)
                : (null, (ConnectorSyncReason.LibreLinkUpPersonNotFollowed,
                    "This LibreLinkUp account does not follow the configured patient ID. " + Followed()));
        }

        return connections.Count switch
        {
            0 => (null, null),
            1 => (connections[0], null),
            _ => (null, (ConnectorSyncReason.LibreLinkUpFollowsSeveral,
                "This LibreLinkUp account follows several people and no patient ID is configured. " + Followed())),
        };

        string Followed()
        {
            foreach (var person in connections)
                _logger.LogInformation(
                    "The LibreLinkUp account follows {PatientName}, patient ID {PatientId}",
                    person.FirstName + " " + person.LastName,
                    person.PatientId);

            return connections.Count == 0
                ? "It follows nobody."
                : "It follows: " + string.Join(", ", connections.Select(c => c.PatientId)) + ".";
        }
    }

    private async Task<List<SensorGlucose>?> FetchSensorGlucoseCoreAsync(
        string url, DateTime? since, CancellationToken cancellationToken)
    {
        var response = await GetWithHeadersAsync(url, RequestHeaders, cancellationToken);

        await response.EnsureSuccessWithBodyAsync();

        var graphResponse = await DeserializeResponseAsync<LibreGraphResponse>(response);
        _currentSensor = graphResponse?.Data?.Connection?.Sensor;

        var measurements = ConnectorFaults.NonNullRecords(
            graphResponse?.Data?.GraphData, _logger, ConnectorSource, "LibreLinkUp measurement").ToList();

        if (graphResponse?.Data?.Connection?.GlucoseMeasurement is { } latest)
        {
            if (measurements.FirstOrDefault(m => m.FactoryTimestamp == latest.FactoryTimestamp) is not { } existing)
                measurements.Add(latest);
            else if (existing.TrendArrow == 0)
                existing.TrendArrow = latest.TrendArrow;
        }

        if (measurements.Count == 0)
        {
            _logger.LogDebug("No glucose data returned from LibreLinkUp");
            return [];
        }

        var glucoseRecords = measurements
            .Where(m => m.ValueInMgPerDl > 0)
            .Select(m => _sensorGlucoseMapper.ConvertMeasurement(m))
            .Where(sg => sg != null)
            .Cast<SensorGlucose>()
            .Where(sg => !since.HasValue || sg.Mills.ToUtcDateTime() > since.Value)
            .OrderBy(sg => sg.Mills)
            .ToList();

        _logger.LogInformation(
            "[{ConnectorSource}] Successfully fetched {Count} SensorGlucose records from LibreLinkUp",
            ConnectorSource,
            glucoseRecords.Count
        );

        return glucoseRecords;
    }

    private class LibreConnectionsResponse
    {
        public required LibreUserConnection[] Data { get; set; }
    }

    private class LibreUserConnection
    {
        public required string PatientId { get; set; }
        public required string FirstName { get; set; }
        public required string LastName { get; set; }
    }

    private class LibreGraphResponse
    {
        public required LibreConnectionData Data { get; set; }
    }

    private class LibreConnectionData
    {
        public required LibreConnection Connection { get; set; }

        /// <summary>The past readings, which a sensor just started has none of.</summary>
        public LibreGlucoseMeasurement?[]? GraphData { get; set; }
    }

    private class LibreConnection
    {
        /// <summary>The newest reading, which the graph may not hold yet; null when there is none.</summary>
        public LibreGlucoseMeasurement? GlucoseMeasurement { get; set; }

        public LibreSensor? Sensor { get; set; }
    }
}
