using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Services.Compatibility;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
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

    private readonly IConnectorWriteBackBreaker _circuitBreaker;
    private readonly IEnumerable<IConnectorWriteBackPauses> _writeBackPauses;
    private readonly ITenantAccessor _tenant;
    private readonly IConnectorConfigurationService _connectorConfigService;
    private readonly IConnectorConfigurationLoader<NightscoutConnectorConfiguration>? _configLoader;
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
    /// <param name="circuitBreaker">The Nightscout connector's write-back breaker.</param>
    /// <param name="configLoader">Loads the configuration write-back sends with; null on an instance that turns the connector off.</param>
    /// <param name="persistenceService">Optional service for compatibility metrics (null when proxy is disabled).</param>
    public NightscoutTransitionController(
        IConnectorConfigurationService connectorConfigService,
        IOptions<CompatibilityProxyConfiguration> proxyConfiguration,
        ILogger<NightscoutTransitionController> logger,
        ITenantAccessor tenant,
        IEnumerable<IConnectorWriteBackPauses> writeBackPauses,
        IConnectorWriteBackBreaker circuitBreaker,
        IConnectorConfigurationLoader<NightscoutConnectorConfiguration>? configLoader = null,
        IDiscrepancyPersistenceService? persistenceService = null
    )
    {
        _connectorConfigService = connectorConfigService;
        _proxyConfiguration = proxyConfiguration.Value;
        _logger = logger;
        _tenant = tenant;
        _writeBackPauses = writeBackPauses;
        _circuitBreaker = circuitBreaker;
        _configLoader = configLoader;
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
        var config = _configLoader is null ? null : await _configLoader.LoadForTenantAsync(cancellationToken);
        var running = config is { Enabled: true } ? config : null;
        var healthState = running is not null
            ? await _connectorConfigService.GetHealthStateAsync(NightscoutConnector, cancellationToken)
            : null;

        var writeBack = BuildWriteBackHealth(running);

        var status = new NightscoutTransitionStatus
        {
            Migration = BuildMigrationStatus(healthState),
            WriteBack = writeBack,
            Compatibility = compatibility,
            Recommendation = BuildRecommendation(running, healthState, writeBack, compatibility)
        };

        return Ok(status);
    }

    /// <summary>
    /// Builds migration status information from the Nightscout connector health state.
    /// </summary>
    /// <param name="healthState">The connector's health state, or <see langword="null"/> when it does not run.</param>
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
    /// <param name="running">The configuration the tenant's connector runs with, or <see langword="null"/> when it does not run.</param>
    /// <returns>A <see cref="WriteBackHealthInfo"/> describing whether it is on, the circuit breaker and any pause.</returns>
    private WriteBackHealthInfo BuildWriteBackHealth(NightscoutConnectorConfiguration? running) =>
        new()
        {
            Enabled = running is { WriteBackEnabled: true },
            Pause = _writeBackPauses.Get(NightscoutConnector, _tenant.TenantId),
            CircuitBreakerOpen = _circuitBreaker.IsWriteBackOpen(_tenant.TenantId),
        };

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

            double? score = metrics.TotalRequests > 0 ? metrics.CompatibilityScore : null;
            return new CompatibilityInfo
            {
                ProxyEnabled = true,
                CompatibilityScore = score,
                Band = CompatibilityBands.From(score, metrics.TotalRequests),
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
    /// <param name="running">The configuration the tenant's connector runs with, or <see langword="null"/> when it does not run.</param>
    /// <param name="healthState">The connector's health state, or <see langword="null"/> when it does not run.</param>
    /// <param name="writeBack">The tenant's write-back health.</param>
    /// <param name="compatibility">Current compatibility info, or <see langword="null"/> if proxy is disabled.</param>
    /// <returns>A <see cref="DisconnectRecommendation"/> with status and any blocking issues.</returns>
    private static DisconnectRecommendation BuildRecommendation(
        NightscoutConnectorConfiguration? running,
        ConnectorHealthStateDto? healthState,
        WriteBackHealthInfo writeBack,
        CompatibilityInfo? compatibility)
    {
        var recommendation = new DisconnectRecommendation();

        if (running is null)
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

        if (!writeBack.Enabled)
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

        if (compatibility is { ProxyEnabled: true }
            && CompatibilityBands.IsBelow(compatibility.Band, CompatibilityBand.Excellent))
        {
            recommendation.Blockers.Add(DisconnectBlocker.CompatibilityBelowThreshold);
        }

        recommendation.Status = recommendation.Blockers.Count == 0 ? "safe" : "almost-ready";

        return recommendation;
    }
}
