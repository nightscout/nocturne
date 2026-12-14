using System.Text.Json.Serialization;

using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Compatibility;
using Nocturne.API.Services.Compatibility;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Abstractions;

namespace Nocturne.API.Controllers.V4.Platform;

/// <summary>
/// Compatibility dashboard data. Read the proxy configuration, metrics and endpoints, list and read
/// discrepancy analyses, and run a manual test.
/// </summary>
/// <seealso cref="IDiscrepancyPersistenceService"/>
/// <seealso cref="IDiscrepancyAnalysisRepository"/>
[ApiController]
[Tags("Platform")]
[Route("api/v4/compatibility")]
public class CompatibilityController : ControllerBase
{
    private readonly IDiscrepancyPersistenceService _persistenceService;
    private readonly IDiscrepancyAnalysisRepository _repository;
    private readonly IHttpClientFactory _httpClientFactory;

    private readonly CompatibilityProxyConfiguration _configuration;
    private readonly NightscoutConnectorConfiguration? _nightscoutConfig;
    private readonly ILogger<CompatibilityController> _logger;

    /// <summary>
    /// Initializes a new instance of the CompatibilityController class
    /// </summary>
    public CompatibilityController(
        IDiscrepancyPersistenceService persistenceService,
        IDiscrepancyAnalysisRepository repository,
        IHttpClientFactory httpClientFactory,
        IOptions<CompatibilityProxyConfiguration> configuration,
        ILogger<CompatibilityController> logger,
        NightscoutConnectorConfiguration? nightscoutConfig = null
    )
    {
        _persistenceService = persistenceService;
        _repository = repository;
        _httpClientFactory = httpClientFactory;

        _configuration = configuration.Value;
        _nightscoutConfig = nightscoutConfig;
        _logger = logger;
    }

    /// <summary>
    /// Get current proxy configuration
    /// </summary>
    [HttpGet("config")]
    [RequireSuperuser]
    [ProducesResponseType(typeof(ProxyConfigurationDto), StatusCodes.Status200OK)]
    public ActionResult<ProxyConfigurationDto> GetConfiguration()
    {
        return Ok(
            new ProxyConfigurationDto
            {
                NightscoutUrl = _nightscoutConfig?.Url is { Length: > 0 } url ? ConnectorAddress.Shown(url) : string.Empty,
                Enabled = _configuration.Enabled,
                EnableDetailedLogging = _configuration.EnableDetailedLogging,
            }
        );
    }

    /// <summary>
    /// Get overall compatibility metrics
    /// </summary>
    [HttpGet("metrics")]
    [RequireSuperuser]
    [ProducesResponseType(typeof(CompatibilityMetrics), StatusCodes.Status200OK)]
    [ErrorEnvelope]
    public async Task<ActionResult<CompatibilityMetrics>> GetMetrics(
        [FromQuery] DateTimeOffset? fromDate = null,
        [FromQuery] DateTimeOffset? toDate = null,
        CancellationToken cancellationToken = default
    )
    {
        var metrics = await _persistenceService.GetCompatibilityMetricsAsync(
            fromDate,
            toDate,
            cancellationToken
        );
        return Ok(metrics);
    }

    /// <summary>
    /// Get per-endpoint compatibility metrics
    /// </summary>
    [HttpGet("endpoints")]
    [RequireSuperuser]
    [ProducesResponseType(typeof(IEnumerable<EndpointMetrics>), StatusCodes.Status200OK)]
    [ErrorEnvelope]
    public async Task<ActionResult<IEnumerable<EndpointMetrics>>> GetEndpointMetrics(
        [FromQuery] DateTimeOffset? fromDate = null,
        [FromQuery] DateTimeOffset? toDate = null,
        CancellationToken cancellationToken = default
    )
    {
        var metrics = await _persistenceService.GetEndpointMetricsAsync(
            fromDate,
            toDate,
            cancellationToken
        );
        return Ok(metrics);
    }

    /// <summary>
    /// Get list of analyses with filtering and pagination
    /// </summary>
    [HttpGet("analyses")]
    [RequireSuperuser]
    [ProducesResponseType(typeof(AnalysesListResponse), StatusCodes.Status200OK)]
    [ErrorEnvelope]
    public async Task<ActionResult<AnalysesListResponse>> GetAnalyses(
        [FromQuery] string? requestPath = null,
        [FromQuery] ResponseMatchType? overallMatch = null,
        [FromQuery] string? requestMethod = null,
        [FromQuery] DateTimeOffset? fromDate = null,
        [FromQuery] DateTimeOffset? toDate = null,
        [FromQuery] int count = 100,
        [FromQuery] int skip = 0,
        CancellationToken cancellationToken = default
    )
    {
        count = V4ReadLimits.ClampLimit(count);
        skip = V4ReadLimits.ClampOffset(skip);

        var analyses = await _repository.GetAnalysesAsync(
            requestPath,
            overallMatch.HasValue ? (int)overallMatch.Value : null,
            fromDate,
            toDate,
            count,
            skip,
            cancellationToken
        );

        var analysisItems = analyses
            .Select(a => new AnalysisListItemDto
            {
                Id = a.Id,
                TraceId = a.TraceId,
                AnalysisTimestamp = a.AnalysisTimestamp,
                RequestMethod = a.RequestMethod,
                RequestPath = a.RequestPath,
                OverallMatch = a.OverallMatch,
                StatusCodeMatch = a.StatusCodeMatch,
                BodyMatch = a.BodyMatch,
                NightscoutStatusCode = a.NightscoutStatusCode,
                NocturneStatusCode = a.NocturneStatusCode,
                NightscoutResponseTimeMs = a.NightscoutResponseTimeMs,
                NocturneResponseTimeMs = a.NocturneResponseTimeMs,
                TotalProcessingTimeMs = a.TotalProcessingTimeMs,
                Summary = a.Summary,
                CriticalDiscrepancyCount = a.CriticalDiscrepancyCount,
                MajorDiscrepancyCount = a.MajorDiscrepancyCount,
                MinorDiscrepancyCount = a.MinorDiscrepancyCount,
                NightscoutMissing = a.NightscoutMissing,
                NocturneMissing = a.NocturneMissing,
            })
            .ToList();

        return Ok(new AnalysesListResponse { Analyses = analysisItems, Total = analysisItems.Count });
    }

    /// <summary>
    /// Get detailed analysis by ID
    /// </summary>
    [HttpGet("analyses/{id}")]
    [RequireSuperuser]
    [ProducesResponseType(typeof(AnalysisDetailDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ErrorEnvelope]
    public async Task<ActionResult<AnalysisDetailDto>> GetAnalysisDetail(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        var analysis = await _repository.GetAnalysisByIdAsync(id, cancellationToken);

        if (analysis == null)
        {
            return Problem(detail: "Analysis not found", statusCode: 404, title: "Not Found");
        }

        var detail = new AnalysisDetailDto
        {
            Id = analysis.Id,
            TraceId = analysis.TraceId,
            AnalysisTimestamp = analysis.AnalysisTimestamp,
            RequestMethod = analysis.RequestMethod,
            RequestPath = analysis.RequestPath,
            OverallMatch = analysis.OverallMatch,
            StatusCodeMatch = analysis.StatusCodeMatch,
            BodyMatch = analysis.BodyMatch,
            NightscoutStatusCode = analysis.NightscoutStatusCode,
            NocturneStatusCode = analysis.NocturneStatusCode,
            NightscoutResponseTimeMs = analysis.NightscoutResponseTimeMs,
            NocturneResponseTimeMs = analysis.NocturneResponseTimeMs,
            TotalProcessingTimeMs = analysis.TotalProcessingTimeMs,
            Summary = analysis.Summary,
            SelectedResponseTarget = analysis.SelectedResponseTarget,
            SelectionReason = analysis.SelectionReason,
            CriticalDiscrepancyCount = analysis.CriticalDiscrepancyCount,
            MajorDiscrepancyCount = analysis.MajorDiscrepancyCount,
            MinorDiscrepancyCount = analysis.MinorDiscrepancyCount,
            NightscoutMissing = analysis.NightscoutMissing,
            NocturneMissing = analysis.NocturneMissing,
            HasError = !string.IsNullOrEmpty(analysis.ErrorMessage),
            Discrepancies = analysis
                .Discrepancies.Select(d => new DiscrepancyDetailDto
                {
                    Id = d.Id,
                    DiscrepancyType = d.DiscrepancyType,
                    Severity = d.Severity,
                    Field = d.Field,
                    NightscoutValue = d.NightscoutValue,
                    NocturneValue = d.NocturneValue,
                    Description = d.Description,
                    RecordedAt = d.RecordedAt,
                })
                .ToList(),
        };

        return Ok(detail);
    }





    /// <summary>
    /// Test API compatibility by comparing responses from Nightscout and Nocturne
    /// </summary>
    [HttpPost("test")]
    [RequireSuperuser]
    [ProducesResponseType(typeof(ManualTestResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<ManualTestResult>> TestApiComparison(
        [FromBody] ManualTestRequest request,
        [FromServices] IRequestForwardingService forwarding,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(request.NightscoutUrl))
        {
            return this.ProblemWithCode(
                CompatibilityProblemCodes.UrlMissing, "NightscoutUrl is required", StatusCodes.Status400BadRequest);
        }

        if (string.IsNullOrWhiteSpace(request.QueryPath))
        {
            return this.ProblemWithCode(
                CompatibilityProblemCodes.PathMissing, "QueryPath is required", StatusCodes.Status400BadRequest);
        }

        if (!NightscoutAddress.TryResolve(request.NightscoutUrl, out var address))
        {
            return Ok(new ManualTestResult
            {
                QueryPath = request.QueryPath,
                Method = request.Method ?? "GET",
                Timestamp = DateTimeOffset.UtcNow,
                NightscoutFailure = ForwardingFailure.InvalidUrl,
                Refused = true,
            });
        }

        var queryPath = request.QueryPath.StartsWith("/") ? request.QueryPath : "/" + request.QueryPath;
        var isPost = request.Method?.ToUpperInvariant() == "POST";
        var forwarded = new ClonedRequest
        {
            Method = isPost ? "POST" : "GET",
            Path = queryPath,
            ContentType = "application/json",
            Body = isPost && !string.IsNullOrEmpty(request.RequestBody)
                ? System.Text.Encoding.UTF8.GetBytes(request.RequestBody)
                : null,
        };
        if (!string.IsNullOrWhiteSpace(request.ApiSecret))
        {
            forwarded.Headers["api-secret"] = [request.ApiSecret];
        }

        var nightscout = await forwarding.ForwardManualTestAsync(address, forwarded, cancellationToken);
        var result = new ManualTestResult
        {
            QueryPath = request.QueryPath,
            Method = request.Method ?? "GET",
            Timestamp = DateTimeOffset.UtcNow,
            NightscoutResponseTimeMs = nightscout.ResponseTimeMs,
        };

        if (nightscout.Failure is null)
        {
            result.NightscoutStatusCode = nightscout.StatusCode;
            result.NightscoutResponse = Indented(System.Text.Encoding.UTF8.GetString(nightscout.Body ?? []));
        }
        else
        {
            result.NightscoutFailure = nightscout.Failure;
            if (nightscout.Refused)
            {
                result.Refused = true;
                return Ok(result);
            }
        }

        // Get Nocturne base URL from current request
        var nocturneBaseUrl = $"{Request.PublicScheme()}://{Request.Host}";
        var nocturneUrl = new Uri(nocturneBaseUrl + queryPath);
        var shownNocturneUrl = NightscoutAddress.ShownRequest(nocturneUrl);

        _logger.LogInformation(
            "Manual compatibility test: Nightscout={NightscoutOrigin}, Nocturne={NocturneUrl}",
            address.Origin,
            shownNocturneUrl
        );

        var ncStopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var nocturneClient = _httpClientFactory.CreateClient(
                CompatibilityProxyServiceExtensions.ManualTestNocturneHttpClientName
            );
            using var ncRequest = new HttpRequestMessage(isPost ? HttpMethod.Post : HttpMethod.Get, nocturneUrl);

            if (!string.IsNullOrWhiteSpace(request.ApiSecret))
            {
                ncRequest.Headers.Add("api-secret", request.ApiSecret);
            }

            if (!string.IsNullOrEmpty(request.RequestBody) && isPost)
            {
                ncRequest.Content = new StringContent(
                    request.RequestBody,
                    System.Text.Encoding.UTF8,
                    "application/json"
                );
            }

            using var ncResponse = await nocturneClient.SendAsync(ncRequest, cancellationToken);
            ncStopwatch.Stop();

            result.NocturneStatusCode = (int)ncResponse.StatusCode;
            result.NocturneResponseTimeMs = ncStopwatch.ElapsedMilliseconds;
            result.NocturneResponse = Indented(await ncResponse.Content.ReadAsStringAsync(cancellationToken));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            ncStopwatch.Stop();
            result.NocturneResponseTimeMs = ncStopwatch.ElapsedMilliseconds;
            result.NocturneFailed = true;
            _logger.LogWarning(ex, "Error fetching from Nocturne: {Url}", shownNocturneUrl);
        }

        return Ok(result);
    }

    private static string Indented(string body)
    {
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(body);
            return System.Text.Json.JsonSerializer.Serialize(
                json,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }
            );
        }
        catch (System.Text.Json.JsonException)
        {
            return body;
        }
    }
}

/// <summary>
/// Proxy configuration DTO
/// </summary>
public class ProxyConfigurationDto
{
    public string NightscoutUrl { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public bool EnableDetailedLogging { get; set; }
}

/// <summary>
/// Analysis list item DTO
/// </summary>
public class AnalysisListItemDto
{
    public Guid Id { get; set; }

    /// <summary>
    /// Trace identifier linking the Nightscout and Nocturne requests being compared.
    /// The wire name stays <c>correlationId</c>: it predates the TraceId rename and the
    /// compatibility page reads it by that name.
    /// </summary>
    [JsonPropertyName("correlationId")]
    public string TraceId { get; set; } = string.Empty;
    public DateTimeOffset AnalysisTimestamp { get; set; }
    public string RequestMethod { get; set; } = string.Empty;
    public string RequestPath { get; set; } = string.Empty;
    public ResponseMatchType OverallMatch { get; set; }
    public bool StatusCodeMatch { get; set; }
    public bool BodyMatch { get; set; }
    public int? NightscoutStatusCode { get; set; }
    public int? NocturneStatusCode { get; set; }
    public long? NightscoutResponseTimeMs { get; set; }
    public long? NocturneResponseTimeMs { get; set; }
    public long TotalProcessingTimeMs { get; set; }
    public string Summary { get; set; } = string.Empty;
    public int CriticalDiscrepancyCount { get; set; }
    public int MajorDiscrepancyCount { get; set; }
    public int MinorDiscrepancyCount { get; set; }
    public bool NightscoutMissing { get; set; }
    public bool NocturneMissing { get; set; }
}

/// <summary>
/// Analyses list response
/// </summary>
public class AnalysesListResponse
{
    public List<AnalysisListItemDto> Analyses { get; set; } = new();
    public int Total { get; set; }
}

/// <summary>
/// Analysis detail DTO
/// </summary>
public class AnalysisDetailDto
{
    public Guid Id { get; set; }

    /// <inheritdoc cref="AnalysisListItemDto.TraceId"/>
    [JsonPropertyName("correlationId")]
    public string TraceId { get; set; } = string.Empty;
    public DateTimeOffset AnalysisTimestamp { get; set; }
    public string RequestMethod { get; set; } = string.Empty;
    public string RequestPath { get; set; } = string.Empty;
    public ResponseMatchType OverallMatch { get; set; }
    public bool StatusCodeMatch { get; set; }
    public bool BodyMatch { get; set; }
    public int? NightscoutStatusCode { get; set; }
    public int? NocturneStatusCode { get; set; }
    public long? NightscoutResponseTimeMs { get; set; }
    public long? NocturneResponseTimeMs { get; set; }
    public long TotalProcessingTimeMs { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string? SelectedResponseTarget { get; set; }
    public string? SelectionReason { get; set; }
    public int CriticalDiscrepancyCount { get; set; }
    public int MajorDiscrepancyCount { get; set; }
    public int MinorDiscrepancyCount { get; set; }
    public bool NightscoutMissing { get; set; }
    public bool NocturneMissing { get; set; }

    /// <summary>Whether the comparison itself failed. The text of the failure is not served.</summary>
    public bool HasError { get; set; }
    public List<DiscrepancyDetailDto> Discrepancies { get; set; } = new();
}

/// <summary>
/// Request for manual API comparison test
/// </summary>
public class ManualTestRequest
{
    /// <summary>
    /// Base URL of the Nightscout server to compare against
    /// </summary>
    public string NightscoutUrl { get; set; } = string.Empty;

    /// <summary>
    /// API secret (SHA1 hash or plain text)
    /// </summary>
    public string? ApiSecret { get; set; }

    /// <summary>
    /// API path to test (e.g., /api/v1/entries?count=10)
    /// </summary>
    public string QueryPath { get; set; } = string.Empty;

    /// <summary>
    /// HTTP method (GET, POST, etc.) - defaults to GET
    /// </summary>
    public string? Method { get; set; }

    /// <summary>
    /// Optional request body for POST/PUT requests
    /// </summary>
    public string? RequestBody { get; set; }
}

/// <summary>
/// Result of manual API comparison test
/// </summary>
public class ManualTestResult
{
    /// <summary>
    /// The API path that was tested
    /// </summary>
    public string QueryPath { get; set; } = string.Empty;

    /// <summary>
    /// HTTP method used
    /// </summary>
    public string Method { get; set; } = "GET";

    /// <summary>
    /// When the test was performed
    /// </summary>
    public DateTimeOffset Timestamp { get; set; }

    /// <summary>
    /// Raw JSON response from Nightscout
    /// </summary>
    public string? NightscoutResponse { get; set; }

    /// <summary>
    /// Raw JSON response from Nocturne
    /// </summary>
    public string? NocturneResponse { get; set; }

    /// <summary>
    /// HTTP status code from Nightscout
    /// </summary>
    public int? NightscoutStatusCode { get; set; }

    /// <summary>
    /// HTTP status code from Nocturne
    /// </summary>
    public int? NocturneStatusCode { get; set; }

    /// <summary>
    /// Response time from Nightscout in milliseconds
    /// </summary>
    public long NightscoutResponseTimeMs { get; set; }

    /// <summary>
    /// Response time from Nocturne in milliseconds
    /// </summary>
    public long NocturneResponseTimeMs { get; set; }

    /// <summary>
    /// Why the Nightscout request failed, or <see langword="null"/> when it got an answer
    /// </summary>
    public ForwardingFailure? NightscoutFailure { get; set; }

    /// <summary>
    /// Whether the Nocturne request failed. The text of the failure is in the server log.
    /// </summary>
    public bool NocturneFailed { get; set; }

    /// <summary>
    /// Whether the request was refused before it was sent, so Nocturne was not asked and there is
    /// nothing to compare.
    /// </summary>
    public bool Refused { get; set; }
}

/// <summary>The problem codes the manual test answers a refused request with, which the web app words itself.</summary>
public static class CompatibilityProblemCodes
{
    public const string UrlMissing = "compatibility_url_missing";
    public const string PathMissing = "compatibility_path_missing";
}
