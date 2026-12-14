using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Compatibility;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Abstractions;

namespace Nocturne.API.Controllers.V4.TenantAdmin;

/// <summary>
/// Discrepancy analyses for Nightscout compatibility. A caller with full access can read the
/// metrics, endpoints, analyses and status. The ingest operation receives discrepancy data
/// forwarded from another instance. It checks a shared forwarding key in place of a sign-in.
/// </summary>
/// <seealso cref="IDiscrepancyAnalysisRepository"/>
[ApiController]
[Tags("TenantAdmin")]
[Route("api/v4/[controller]")]
[Produces("application/json")]
[ErrorEnvelope]
public class DiscrepancyController : ControllerBase
{
    private readonly IDiscrepancyAnalysisRepository _discrepancyRepository;

    private readonly ILogger<DiscrepancyController> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="DiscrepancyController"/>.
    /// </summary>
    /// <param name="discrepancyRepository">Repository for storing and querying discrepancy analysis records.</param>
    /// <param name="logger">Logger instance.</param>
    public DiscrepancyController(
        IDiscrepancyAnalysisRepository discrepancyRepository,
        ILogger<DiscrepancyController> logger
    )
    {
        _discrepancyRepository = discrepancyRepository;

        _logger = logger;
    }

    /// <summary>
    /// Get overall compatibility metrics for dashboard overview
    /// </summary>
    /// <param name="fromDate">Start date for metrics (optional)</param>
    /// <param name="toDate">End date for metrics (optional)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Compatibility metrics including success rate and response times</returns>
    [HttpGet("metrics")]
    [RequireSuperuser]
    public async Task<ActionResult<CompatibilityMetrics>> GetCompatibilityMetrics(
        [FromQuery] DateTimeOffset? fromDate = null,
        [FromQuery] DateTimeOffset? toDate = null,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Retrieving compatibility metrics from {FromDate} to {ToDate}",
            fromDate,
            toDate
        );

        var metrics = await _discrepancyRepository.GetCompatibilityMetricsAsync(
            fromDate,
            toDate,
            cancellationToken
        );

        return Ok(metrics);
    }

    /// <summary>
    /// Get per-endpoint compatibility metrics
    /// </summary>
    /// <param name="fromDate">Start date for metrics (optional)</param>
    /// <param name="toDate">End date for metrics (optional)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of endpoint-specific compatibility metrics</returns>
    [HttpGet("endpoints")]
    [RequireSuperuser]
    public async Task<ActionResult<IEnumerable<EndpointMetrics>>> GetEndpointMetrics(
        [FromQuery] DateTimeOffset? fromDate = null,
        [FromQuery] DateTimeOffset? toDate = null,
        CancellationToken cancellationToken = default
    )
    {
        _logger.LogDebug(
            "Retrieving endpoint metrics from {FromDate} to {ToDate}",
            fromDate,
            toDate
        );

        var metrics = await _discrepancyRepository.GetEndpointMetricsAsync(
            fromDate,
            toDate,
            cancellationToken
        );

        return Ok(metrics);
    }

    /// <summary>
    /// Get detailed discrepancy analyses with filtering and pagination
    /// </summary>
    /// <param name="requestPath">Filter by request path (optional)</param>
    /// <param name="overallMatch">Filter by overall match type (optional)</param>
    /// <param name="fromDate">Start date for filter (optional)</param>
    /// <param name="toDate">End date for filter (optional)</param>
    /// <param name="count">Number of results to return (default: 100, capped at <see cref="V4ReadLimits.MaxPageSize"/>)</param>
    /// <param name="skip">Number of results to skip for pagination (default: 0)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of detailed discrepancy analyses</returns>
    [HttpGet("analyses")]
    [RequireSuperuser]
    public async Task<ActionResult<IEnumerable<DiscrepancyAnalysisDto>>> GetDiscrepancyAnalyses(
        [FromQuery] string? requestPath = null,
        [FromQuery] int? overallMatch = null,
        [FromQuery] DateTimeOffset? fromDate = null,
        [FromQuery] DateTimeOffset? toDate = null,
        [FromQuery] int count = 100,
        [FromQuery] int skip = 0,
        CancellationToken cancellationToken = default
    )
    {
        // Validate parameters
        if (count <= 0)
        {
            return this.ProblemWithCode(DiscrepancyProblemCodes.CountInvalid, "Count must be positive", StatusCodes.Status400BadRequest);
        }

        if (skip < 0)
        {
            return this.ProblemWithCode(DiscrepancyProblemCodes.SkipInvalid, "Skip must be non-negative", StatusCodes.Status400BadRequest);
        }

        count = V4ReadLimits.ClampLimit(count);

        _logger.LogDebug(
            "Retrieving discrepancy analyses: path={RequestPath}, match={OverallMatch}, count={Count}, skip={Skip}",
            requestPath,
            overallMatch,
            count,
            skip
        );

        var analyses = await _discrepancyRepository.GetAnalysesAsync(
            requestPath,
            overallMatch,
            fromDate,
            toDate,
            count,
            skip,
            cancellationToken
        );

        // Convert to DTOs to avoid exposing internal entities
        var analysisResults = analyses.Select(a => new DiscrepancyAnalysisDto
        {
            Id = a.Id,
            TraceId = a.TraceId,
            AnalysisTimestamp = a.AnalysisTimestamp,
            RequestMethod = a.RequestMethod,
            RequestPath = a.RequestPath,
            OverallMatch = (int)a.OverallMatch,
            StatusCodeMatch = a.StatusCodeMatch,
            BodyMatch = a.BodyMatch,
            NightscoutStatusCode = a.NightscoutStatusCode,
            NocturneStatusCode = a.NocturneStatusCode,
            NightscoutResponseTimeMs = a.NightscoutResponseTimeMs,
            NocturneResponseTimeMs = a.NocturneResponseTimeMs,
            TotalProcessingTimeMs = a.TotalProcessingTimeMs,
            Summary = a.Summary,
            SelectedResponseTarget = a.SelectedResponseTarget,
            SelectionReason = a.SelectionReason,
            CriticalDiscrepancyCount = a.CriticalDiscrepancyCount,
            MajorDiscrepancyCount = a.MajorDiscrepancyCount,
            MinorDiscrepancyCount = a.MinorDiscrepancyCount,
            NightscoutMissing = a.NightscoutMissing,
            NocturneMissing = a.NocturneMissing,
            HasError = !string.IsNullOrEmpty(a.ErrorMessage),
            Discrepancies = a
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
        });

        return Ok(analysisResults);
    }

    /// <summary>
    /// Get a specific discrepancy analysis by ID
    /// </summary>
    /// <param name="id">Analysis ID</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Detailed discrepancy analysis</returns>
    [HttpGet("analyses/{id:guid}")]
    [RequireSuperuser]
    public async Task<ActionResult<DiscrepancyAnalysisDto>> GetDiscrepancyAnalysis(
        Guid id,
        CancellationToken cancellationToken = default
    )
    {
        var analysis = await _discrepancyRepository.GetAnalysisByIdAsync(id, cancellationToken);
        if (analysis == null)
        {
            return Problem(detail: $"Discrepancy analysis with ID {id} not found", statusCode: StatusCodes.Status404NotFound, title: "Not Found");
        }

        var result = new DiscrepancyAnalysisDto
        {
            Id = analysis.Id,
            TraceId = analysis.TraceId,
            AnalysisTimestamp = analysis.AnalysisTimestamp,
            RequestMethod = analysis.RequestMethod,
            RequestPath = analysis.RequestPath,
            OverallMatch = (int)analysis.OverallMatch,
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

        return Ok(result);
    }

    /// <summary>
    /// Get real-time compatibility status summary
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Current compatibility status</returns>
    [HttpGet("status")]
    [RequireSuperuser]
    public async Task<ActionResult<CompatibilityStatus>> GetCompatibilityStatus(
        CancellationToken cancellationToken = default
    )
    {
        // Get metrics for the last 24 hours
        var last24Hours = DateTimeOffset.UtcNow.AddHours(-24);
        var metrics = await _discrepancyRepository.GetCompatibilityMetricsAsync(
            last24Hours,
            null,
            cancellationToken
        );

        var status = new CompatibilityStatus
        {
            OverallScore = metrics.CompatibilityScore,
            TotalRequests = metrics.TotalRequests,
            HealthStatus = DetermineHealthStatus(metrics),
            LastUpdated = DateTimeOffset.UtcNow,
            CriticalIssues = metrics.CriticalDifferences,
            MajorIssues = metrics.MajorDifferences,
            MinorIssues = metrics.MinorDifferences,
        };

        return Ok(status);
    }

    /// <summary>
    /// Maps a <see cref="CompatibilityMetrics"/> score to a human-readable health status label.
    /// </summary>
    /// <param name="metrics">Compatibility metrics containing the score and request counts.</param>
    /// <returns>One of: "No Data", "Excellent", "Good", "Fair", "Poor", or "Critical".</returns>
    private static string DetermineHealthStatus(CompatibilityMetrics metrics)
    {
        if (metrics.TotalRequests == 0)
        {
            return "No Data";
        }

        return metrics.CompatibilityScore switch
        {
            >= 95 => "Excellent",
            >= 85 => "Good",
            >= 70 => "Fair",
            >= 50 => "Poor",
            _ => "Critical",
        };
    }





    /// <summary>
    /// Receive forwarded discrepancies from remote Nocturne instances
    /// </summary>
    /// <param name="request">The forwarded discrepancy data</param>
    /// <param name="proxyOptions">Compatibility proxy options supplying the shared forwarding key.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Acknowledgement of receipt</returns>
    [HttpPost("ingest")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(object), 200)]
    [ProducesResponseType(typeof(object), 400)]
    [ProducesResponseType(typeof(object), 401)]
    public async Task<ActionResult> IngestDiscrepancy(
        [FromBody] ForwardedDiscrepancyDto request,
        [FromServices] IOptions<CompatibilityProxyConfiguration> proxyOptions,
        CancellationToken cancellationToken = default
    )
    {
        // Inter-instance ingestion is machine-to-machine: the sending instance attaches the shared
        // forwarding API key as a bearer token. Validate it here rather than via the user-oriented
        // policies; ingestion stays closed when no key is configured.
        if (!HasValidForwardingKey(proxyOptions.Value.DiscrepancyForwarding.ApiKey))
        {
            return Unauthorized();
        }

        if (request == null || request.Analysis == null)
        {
            return this.ProblemWithCode(DiscrepancyProblemCodes.BodyInvalid, "Invalid request body", StatusCodes.Status400BadRequest);
        }

        var sourceId = request.SourceId;
        var traceId = request.Analysis.TraceId;

        _logger.LogInformation(
            "Received forwarded discrepancy from {SourceId}: {CorrelationId}",
            sourceId,
            traceId
        );

        // Store the forwarded discrepancy in the database
        // Mark the source to distinguish from local discrepancies
        var discrepancies = request.Analysis.Discrepancies
            .Select(d => new Nocturne.Infrastructure.Data.Repositories.DiscrepancyDetailData
            {
                Type = d.DiscrepancyType,
                Severity = d.Severity,
                Field = d.Field,
                NightscoutValue = d.NightscoutValue,
                NocturneValue = d.NocturneValue,
                Description = d.Description,
            })
            .ToList();

        await _discrepancyRepository.StoreAnalysisAsync(
            traceId,
            request.Analysis.AnalysisTimestamp,
            request.Analysis.RequestMethod,
            request.Analysis.RequestPath,
            request.Analysis.OverallMatch,
            request.Analysis.StatusCodeMatch,
            request.Analysis.BodyMatch,
            request.Analysis.NightscoutStatusCode,
            request.Analysis.NocturneStatusCode,
            request.Analysis.NightscoutResponseTimeMs,
            request.Analysis.NocturneResponseTimeMs,
            request.Analysis.TotalProcessingTimeMs,
            ForwardedSummary(sourceId, request.Analysis.Summary),
            request.Analysis.SelectedResponseTarget,
            request.Analysis.SelectionReason,
            discrepancies,
            request.Analysis.NightscoutMissing,
            request.Analysis.NocturneMissing,
            request.Analysis.ErrorMessage,
            cancellationToken
        );

        _logger.LogDebug(
            "Stored forwarded discrepancy from {SourceId}: {CorrelationId}",
            sourceId,
            traceId
        );

        return Ok(new
        {
            status = 200,
            message = "Discrepancy received and stored",
            correlationId = traceId,
            sourceId,
        });
    }

    /// <summary>The summary of a forwarded analysis as it is stored: marked with the instance that sent it.</summary>
    public static string ForwardedSummary(string sourceId, string summary) => $"[{sourceId}] {summary}";

    /// <summary>
    /// Returns whether the request carries a bearer token matching the configured forwarding
    /// API key. Returns <see langword="false"/> when no key is configured.
    /// </summary>
    private bool HasValidForwardingKey(string expectedKey)
    {
        if (string.IsNullOrEmpty(expectedKey))
        {
            return false;
        }

        // A repeated Authorization header is ambiguous about which credential was meant, and this
        // is a private shared secret rather than a user credential, so it is refused rather than
        // resolved. The shared reader takes the first value; the rest of the auth chain accepts
        // that because a bearer token names its own subject.
        if (Request.Headers.Authorization.Count > 1)
        {
            return false;
        }

        if (Request.GetAuthorizationCredential() is not { } provided)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(provided),
            Encoding.UTF8.GetBytes(expectedKey));
    }
}

/// <summary>The problem codes the discrepancy routes answer a refused request with.</summary>
public static class DiscrepancyProblemCodes
{
    public const string CountInvalid = "discrepancy_count_invalid";
    public const string SkipInvalid = "discrepancy_skip_invalid";
    public const string BodyInvalid = "discrepancy_body_invalid";
}
