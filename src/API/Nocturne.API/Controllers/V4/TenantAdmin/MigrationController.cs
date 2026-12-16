using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Migration;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Controllers.V4.TenantAdmin;

/// <summary>
/// Import data from Nightscout. Test a source, start an import, check or cancel a job, and list past
/// jobs and sources.
/// </summary>
/// <seealso cref="IMigrationJobService"/>
/// <seealso cref="IConnectorConfigurationService"/>
[ApiController]
[Tags("TenantAdmin")]
[Route("api/v4/migration")]
[RequireSuperuser]
public class MigrationController : ControllerBase
{
    private readonly IMigrationJobService _migrationService;
    private readonly IConnectorConfigurationService _connectorConfigService;
    private readonly ITenantAccessor _tenantAccessor;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MigrationController> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="MigrationController"/>.
    /// </summary>
    /// <param name="migrationService">Service for managing Nightscout data migration jobs.</param>
    /// <param name="connectorConfigService">Service for reading saved connector credentials.</param>
    /// <param name="tenantAccessor">Resolves the current request's tenant, used to own and scope migration jobs.</param>
    /// <param name="timeProvider">The clock a connector's history limit is counted back from.</param>
    /// <param name="logger">Logger instance.</param>
    public MigrationController(
        IMigrationJobService migrationService,
        IConnectorConfigurationService connectorConfigService,
        ITenantAccessor tenantAccessor,
        TimeProvider timeProvider,
        ILogger<MigrationController> logger)
    {
        _timeProvider = timeProvider;
        _migrationService = migrationService;
        _connectorConfigService = connectorConfigService;
        _tenantAccessor = tenantAccessor;
        _logger = logger;
    }

    /// <inheritdoc cref="IMigrationJobService.TestConnectionAsync"/>
    [HttpPost("test")]
    [RemoteForm]
    [ProducesResponseType(typeof(TestMigrationConnectionResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TestMigrationConnectionResult>> TestConnection(
        [FromBody] TestMigrationConnectionRequest request,
        CancellationToken ct)
    {
        if (request.Mode == MigrationMode.Api)
        {
            request = request with { NightscoutUrl = await NightscoutUrlAsync(request.NightscoutUrl) };
            if (string.IsNullOrEmpty(request.NightscoutUrl))
                return NightscoutUrlRequired();
        }

        var result = await _migrationService.TestConnectionAsync(request, ct);
        return Ok(result);
    }

    /// <inheritdoc cref="IMigrationJobService.StartMigrationAsync"/>
    [HttpPost("start")]
    [RemoteForm]
    [ProducesResponseType(typeof(MigrationJobInfo), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<MigrationJobInfo>> StartMigration(
        [FromBody] StartMigrationRequest request,
        CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        if (request.Mode == MigrationMode.Api)
        {
            request = request with { NightscoutUrl = await NightscoutUrlAsync(request.NightscoutUrl) };
            if (string.IsNullOrEmpty(request.NightscoutUrl))
            {
                return NightscoutUrlRequired();
            }
            if (!NightscoutAddress.TryResolve(request.NightscoutUrl, out _))
            {
                return this.BadRequestProblem(NightscoutAddress.InvalidUrlMessage);
            }
        }
        else
        {
            if (string.IsNullOrEmpty(request.MongoConnectionString))
            {
                return this.BadRequestProblem("MongoDB connection string is required for MongoDB mode");
            }
            if (string.IsNullOrEmpty(request.MongoDatabaseName))
            {
                return this.BadRequestProblem("MongoDB database name is required for MongoDB mode");
            }
        }

        try
        {
            var jobInfo = await _migrationService.StartMigrationAsync(
                request, _tenantAccessor.Context, await HttpContext.CredentialMakerAsync(ct), ct);
            return AcceptedAtAction(nameof(GetStatus), new { jobId = jobInfo.Id }, jobInfo);
        }
        catch (MemberAccessChangedException)
        {
            return this.CallerAccessChangedProblem();
        }
        catch (MigrationAlreadyRunningException ex)
        {
            return Problem(
                detail: $"A migration is already running for this tenant (job {ex.JobId}).",
                statusCode: 409,
                title: "Conflict");
        }
    }

    /// <summary>
    /// The URL an API-mode request reads (<see cref="IMigrationJobService.ResolveNightscoutUrl"/>).
    /// Only a blank one turns on the caller's standing, so the instance is counted only then.
    /// </summary>
    private async Task<string?> NightscoutUrlAsync(string? requested) =>
        string.IsNullOrWhiteSpace(requested)
            ? _migrationService.ResolveNightscoutUrl(requested, await InstanceStanding.HeldByAsync(HttpContext))
            : requested;

    private ObjectResult NightscoutUrlRequired() =>
        this.BadRequestProblem("Nightscout URL is required for API mode");

    /// <summary>
    /// Start a migration using saved connector credentials (e.g., after Nightscout connector setup),
    /// over the history the connector is set to import.
    /// </summary>
    [HttpPost("start-from-connector/{connectorName}")]
    [RemoteCommand(Invalidates = ["GetHistory"])]
    [ProducesResponseType(typeof(MigrationJobInfo), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<MigrationJobInfo>> StartFromConnector(
        string connectorName, CancellationToken ct)
    {
        if (await HttpContext.IsCallerInactiveAsync(ct))
            return Challenge();

        var source = await NightscoutConnectorSource.ReadAsync(_connectorConfigService, connectorName, ct);
        if (source is null)
        {
            return this.BadRequestProblem($"No saved configuration found for connector '{LogText.Quote(connectorName)}'");
        }

        var (url, apiSecret, _) = source;

        if (string.IsNullOrEmpty(url))
        {
            return this.BadRequestProblem("Nightscout URL not found in connector configuration");
        }

        if (!NightscoutAddress.TryResolve(url, out _))
        {
            return this.BadRequestProblem(NightscoutAddress.InvalidUrlMessage);
        }

        var request = new StartMigrationRequest
        {
            Mode = MigrationMode.Api,
            NightscoutUrl = url,
            NightscoutApiSecret = apiSecret,
            StartDate = source.HistoryStart(_timeProvider.GetUtcNow().UtcDateTime),
        };

        try
        {
            var jobInfo = await _migrationService.StartMigrationAsync(
                request, _tenantAccessor.Context, await HttpContext.CredentialMakerAsync(ct), ct);
            return AcceptedAtAction(nameof(GetStatus), new { jobId = jobInfo.Id }, jobInfo);
        }
        catch (MemberAccessChangedException)
        {
            return this.CallerAccessChangedProblem();
        }
        catch (MigrationAlreadyRunningException ex)
        {
            return Problem(
                detail: $"A migration is already running for this tenant (job {ex.JobId}).",
                statusCode: 409,
                title: "Conflict");
        }
    }

    /// <inheritdoc cref="IMigrationJobService.GetStatusAsync"/>
    [HttpGet("{jobId:guid}/status")]
    [RemoteQuery]
    [ProducesResponseType(typeof(MigrationJobStatus), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<MigrationJobStatus>> GetStatus(Guid jobId)
    {
        try
        {
            var status = await _migrationService.GetStatusAsync(_tenantAccessor.TenantId, jobId);
            return Ok(status);
        }
        catch (KeyNotFoundException)
        {
            return Problem(detail: $"Migration job {jobId} not found", statusCode: StatusCodes.Status404NotFound, title: "Not Found");
        }
    }

    /// <inheritdoc cref="IMigrationJobService.CancelAsync"/>
    [HttpPost("{jobId:guid}/cancel")]
    [RemoteCommand(Invalidates = ["GetStatus", "GetHistory"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CancelMigration(Guid jobId)
    {
        try
        {
            await _migrationService.CancelAsync(_tenantAccessor.TenantId, jobId);
            return NoContent();
        }
        catch (KeyNotFoundException)
        {
            return Problem(detail: $"Migration job {jobId} not found", statusCode: StatusCodes.Status404NotFound, title: "Not Found");
        }
    }

    /// <inheritdoc cref="IMigrationJobService.GetHistoryAsync"/>
    [HttpGet("history")]
    [RemoteQuery]
    [ProducesResponseType(typeof(IReadOnlyList<MigrationJobInfo>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<MigrationJobInfo>>> GetHistory()
    {
        var history = await _migrationService.GetHistoryAsync(_tenantAccessor.TenantId);
        return Ok(history);
    }

    /// <inheritdoc cref="IMigrationJobService.GetPendingConfig"/>
    [HttpGet("pending-config")]
    [RemoteQuery]
    [ProducesResponseType(typeof(PendingMigrationConfig), StatusCodes.Status200OK)]
    public async Task<ActionResult<PendingMigrationConfig>> GetPendingConfig()
    {
        var config = _migrationService.GetPendingConfig(await InstanceStanding.HeldByAsync(HttpContext));
        return Ok(config);
    }

    /// <inheritdoc cref="IMigrationJobService.GetSourcesAsync"/>
    [HttpGet("sources")]
    [RemoteQuery]
    [ProducesResponseType(typeof(IReadOnlyList<MigrationSourceDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<MigrationSourceDto>>> GetSources(CancellationToken ct)
    {
        var sources = await _migrationService.GetSourcesAsync(_tenantAccessor.TenantId, ct);
        return Ok(sources);
    }
}

