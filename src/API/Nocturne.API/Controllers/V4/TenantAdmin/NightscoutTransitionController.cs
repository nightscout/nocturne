using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Compatibility;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Configuration;
using Nocturne.Core.Models.Services;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Controllers.V4.TenantAdmin;

/// <summary>
/// Nightscout transition status. Read the migration progress, write-back health, and whether the
/// Nightscout connection is ready to disconnect.
/// </summary>
/// <seealso cref="IConnectorConfigurationService"/>
/// <seealso cref="IDiscrepancyPersistenceService"/>
[ApiController]
[Tags("TenantAdmin")]
[Route("api/v4/nightscout-transition")]
[Produces("application/json")]
[RequireSuperuser]
public class NightscoutTransitionController : ControllerBase
{
    private const string NightscoutConnector = "Nightscout";

    private readonly NightscoutCircuitBreaker? _circuitBreaker;
    private readonly IEnumerable<IConnectorWriteBackPauses> _writeBackPauses;
    private readonly ITenantAccessor _tenant;
    private readonly IConnectorConfigurationService _connectorConfigService;
    private readonly CompatibilityProxyConfiguration _proxyConfiguration;
    private readonly IDiscrepancyPersistenceService? _persistenceService;
    private readonly ILogger<NightscoutTransitionController> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="NightscoutTransitionController"/>.
    /// </summary>
    /// <param name="connectorConfigService">Service for querying connector health state.</param>
    /// <param name="proxyConfiguration">Compatibility proxy configuration options.</param>
    /// <param name="logger">Logger instance.</param>
    /// <param name="tenant">The tenant whose write-back health is reported.</param>
    /// <param name="writeBackPauses">The stores that pause a connector's write-back.</param>
    /// <param name="circuitBreaker">Optional circuit breaker for Nightscout write-back health (null when not registered).</param>
    /// <param name="persistenceService">Optional service for compatibility metrics (null when proxy is disabled).</param>
    public NightscoutTransitionController(
        IConnectorConfigurationService connectorConfigService,
        IOptions<CompatibilityProxyConfiguration> proxyConfiguration,
        ILogger<NightscoutTransitionController> logger,
        ITenantAccessor tenant,
        IEnumerable<IConnectorWriteBackPauses> writeBackPauses,
        NightscoutCircuitBreaker? circuitBreaker = null,
        IDiscrepancyPersistenceService? persistenceService = null
    )
    {
        _connectorConfigService = connectorConfigService;
        _proxyConfiguration = proxyConfiguration.Value;
        _logger = logger;
        _tenant = tenant;
        _writeBackPauses = writeBackPauses;
        _circuitBreaker = circuitBreaker;
        _persistenceService = persistenceService;
    }

    /// <summary>
    /// Get the current Nightscout transition status including migration progress,
    /// write-back health, and disconnect readiness recommendation.
    /// </summary>
    [HttpGet("status")]
    [RemoteQuery]
    [ProducesResponseType(typeof(NightscoutTransitionStatus), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status500InternalServerError)]
    [ErrorEnvelope]
    public async Task<ActionResult<NightscoutTransitionStatus>> GetTransitionStatus(
        CancellationToken cancellationToken = default
    )
    {
        var compatibility = await BuildCompatibilityInfoAsync(cancellationToken);
        var settings = await _connectorConfigService.GetWriteBackSettingsAsync(NightscoutConnector, cancellationToken);
        var healthState = settings is { Enabled: true }
            ? await _connectorConfigService.GetHealthStateAsync(NightscoutConnector, cancellationToken)
            : null;

        var writeBack = BuildWriteBackHealth();

        var status = new NightscoutTransitionStatus
        {
            Migration = BuildMigrationStatus(healthState),
            WriteBack = writeBack,
            Compatibility = compatibility,
            Recommendation = BuildRecommendation(settings, healthState, writeBack, compatibility)
        };

        return Ok(status);
    }

    /// <summary>
    /// Builds migration status information from the Nightscout connector health state.
    /// </summary>
    /// <param name="healthState">The connector's health state, or <see langword="null"/> when the tenant has not enabled it.</param>
    /// <returns>A <see cref="MigrationStatusInfo"/> describing the last successful sync.</returns>
    private static MigrationStatusInfo BuildMigrationStatus(ConnectorHealthStateDto? healthState)
    {
        var info = new MigrationStatusInfo();

        if (healthState is null)
            return info;

        if (healthState.LastSuccessfulSync.HasValue)
        {
            info.LastSyncTime = new DateTimeOffset(
                DateTime.SpecifyKind(healthState.LastSuccessfulSync.Value, DateTimeKind.Utc)
            );
            info.IsComplete = true;
        }

        return info;
    }

    /// <summary>
    /// Builds write-back health information from the circuit breaker state.
    /// </summary>
    /// <returns>A <see cref="WriteBackHealthInfo"/> describing circuit breaker state and request counts.</returns>
    private WriteBackHealthInfo BuildWriteBackHealth()
    {
        var info = new WriteBackHealthInfo
        {
            Pause = _writeBackPauses.Get(NightscoutConnector, _tenant.TenantId),
        };

        if (_circuitBreaker is null)
            return info;

        info.CircuitBreakerOpen = _circuitBreaker.IsOpen(_tenant.TenantId, NightscoutBreakerTraffic.WriteBack);

        // Request counts from structured logs are not yet available;
        // placeholders until Aspire structured log queries are wired up.
        info.RequestsLast24h = 0;
        info.SuccessesLast24h = 0;
        info.FailuresLast24h = 0;

        return info;
    }

    /// <summary>
    /// Builds compatibility information from the discrepancy persistence service when the proxy is enabled.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A <see cref="CompatibilityInfo"/> with compatibility score and discrepancy counts, or <see langword="null"/> when the proxy is disabled.</returns>
    private async Task<CompatibilityInfo?> BuildCompatibilityInfoAsync(CancellationToken ct)
    {
        if (!_proxyConfiguration.Enabled || _persistenceService is null)
            return null;

        try
        {
            var metrics = await _persistenceService.GetCompatibilityMetricsAsync(
                cancellationToken: ct);

            return new CompatibilityInfo
            {
                ProxyEnabled = true,
                CompatibilityScore = metrics.TotalRequests > 0 ? metrics.CompatibilityScore : null,
                TotalComparisons = metrics.TotalRequests,
                Discrepancies = metrics.MajorDifferences + metrics.CriticalDifferences,
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to retrieve compatibility metrics for transition status");
            return new CompatibilityInfo { ProxyEnabled = true };
        }
    }

    /// <summary>
    /// Evaluates readiness to disconnect from Nightscout and returns a recommendation.
    /// </summary>
    /// <param name="settings">The tenant's stored settings, or <see langword="null"/> when it stores none.</param>
    /// <param name="healthState">The connector's health state, or <see langword="null"/> when the tenant has not enabled it.</param>
    /// <param name="writeBack">The tenant's write-back health.</param>
    /// <param name="compatibility">Current compatibility info, or <see langword="null"/> if proxy is disabled.</param>
    /// <returns>A <see cref="DisconnectRecommendation"/> with status and any blocking issues.</returns>
    private static DisconnectRecommendation BuildRecommendation(
        ConnectorWriteBackSettings? settings,
        ConnectorHealthStateDto? healthState,
        WriteBackHealthInfo writeBack,
        CompatibilityInfo? compatibility)
    {
        var recommendation = new DisconnectRecommendation();

        if (settings is not { Enabled: true })
        {
            recommendation.Status = "not-ready";
            recommendation.Blockers.Add(DisconnectBlocker.ConnectorNotConfigured);
            return recommendation;
        }

        if (healthState?.LastSuccessfulSync is null)
        {
            recommendation.Status = "not-ready";
            recommendation.Blockers.Add(DisconnectBlocker.MigrationNotStarted);
            return recommendation;
        }

        if (writeBack.CircuitBreakerOpen)
        {
            recommendation.Status = "not-ready";
            recommendation.Blockers.Add(DisconnectBlocker.WriteBackUnhealthy);
            return recommendation;
        }

        if (!settings.WriteBackEnabled)
        {
            recommendation.Status = "almost-ready";
            recommendation.Blockers.Add(DisconnectBlocker.WriteBackNotEnabled);
            return recommendation;
        }

        if (writeBack.Pause is not null)
        {
            recommendation.Status = "not-ready";
            recommendation.Blockers.Add(DisconnectBlocker.WriteBackPaused);
            return recommendation;
        }

        if (compatibility is { ProxyEnabled: true, CompatibilityScore: < 95.0 })
        {
            recommendation.Blockers.Add(DisconnectBlocker.CompatibilityBelowThreshold);
        }

        recommendation.Status = recommendation.Blockers.Count == 0 ? "safe" : "almost-ready";

        return recommendation;
    }
}
