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

        var url = _serverResolver.BuildUrl(config,
            string.Format(LibreLinkUpConstants.ApiPaths.GraphData, _selectedConnection.PatientId));

        var result = await ExecuteWithRetryAsync(
            async () => await FetchSensorGlucoseCoreAsync(url, since, cancellationToken),
            () => SignInAgainAsync(config, session, cancellationToken),
            maxRetries: config.MaxRetryAttempts,
            operationName: "FetchSensorGlucoseData",
            cancellationToken: cancellationToken
        );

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
        WindowResumesFrom(request, ResumeFamily.Glucose);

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
                config, session, WindowStart(request, ResumeFamily.Glucose), cancellationToken);

            if (sensorGlucose == null)
            {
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

            var connections = ConnectorFaults.NonNullRecords(
                connectionsResponse?.Data, _logger, ConnectorSource, "LibreLinkUp connection");
            if (connections.Count == 0)
            {
                _logger.LogWarning("No LibreLinkUp connections found");
                return;
            }

            if (!string.IsNullOrEmpty(config.PatientId))
                _selectedConnection = connections.FirstOrDefault(c =>
                    c.PatientId == config.PatientId
                );

            if (_selectedConnection == null)
            {
                _selectedConnection = connections[0];
                _logger.LogInformation(
                    "Selected LibreLinkUp connection: {PatientName} ({PatientId})",
                    _selectedConnection.FirstName + " " + _selectedConnection.LastName,
                    _selectedConnection.PatientId
                );
            }
        }
        catch (Exception ex) when (ConnectorFaults.IsSourceFailure(ex, cancellationToken))
        {
            _connectionsFailure = ConnectorFaults.ReasonOf(ex);
            if (!TrackIfRefused(ex, "The connections lookup"))
                _logger.LogError(ex, "Error loading LibreLinkUp connections");
        }
    }

    private async Task<List<SensorGlucose>?> FetchSensorGlucoseCoreAsync(
        string url, DateTime? since, CancellationToken cancellationToken)
    {
        var response = await GetWithHeadersAsync(url, RequestHeaders, cancellationToken);

        await response.EnsureSuccessWithBodyAsync();

        var graphResponse = await DeserializeResponseAsync<LibreGraphResponse>(response);
        _currentSensor = graphResponse?.Data?.Connection?.Sensor;

        if (graphResponse?.Data?.GraphData == null || graphResponse.Data.GraphData.Length == 0)
        {
            _logger.LogDebug("No glucose data returned from LibreLinkUp");
            return [];
        }

        var measurements = ConnectorFaults.NonNullRecords(
            graphResponse.Data.GraphData, _logger, ConnectorSource, "LibreLinkUp measurement").ToList();
        var latestMeasurement = graphResponse.Data.Connection.GlucoseMeasurement;

        var latestTimestamp = latestMeasurement.FactoryTimestamp;
        if (!measurements.Any(m => m.FactoryTimestamp == latestTimestamp))
        {
            measurements.Add(latestMeasurement);
        }
        else
        {
            var existing = measurements.First(m => m.FactoryTimestamp == latestTimestamp);
            if (existing.TrendArrow == 0 && latestMeasurement.TrendArrow != 0)
                existing.TrendArrow = latestMeasurement.TrendArrow;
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
        public required LibreGlucoseMeasurement[] GraphData { get; set; }
    }

    private class LibreConnection
    {
        public required LibreGlucoseMeasurement GlucoseMeasurement { get; set; }
        public LibreSensor? Sensor { get; set; }
    }
}
