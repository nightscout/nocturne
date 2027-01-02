using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Identity;
using Nocturne.API.Services.Migration;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Outbound;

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
    private readonly PrivateOrigins _privateOrigins;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MigrationController> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="MigrationController"/>.
    /// </summary>
    /// <param name="migrationService">Service for managing Nightscout data migration jobs.</param>
    /// <param name="connectorConfigService">Service for reading saved connector credentials.</param>
    /// <param name="tenantAccessor">Resolves the current request's tenant, used to own and scope migration jobs.</param>
    /// <param name="privateOrigins">Picks the private addresses a platform administrator chooses with a start.</param>
    /// <param name="timeProvider">The clock a connector's history limit is counted back from.</param>
    /// <param name="logger">Logger instance.</param>
    public MigrationController(
        IMigrationJobService migrationService,
        IConnectorConfigurationService connectorConfigService,
        ITenantAccessor tenantAccessor,
        PrivateOrigins privateOrigins,
        TimeProvider timeProvider,
        ILogger<MigrationController> logger)
    {
        _privateOrigins = privateOrigins;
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
        var source = await ResolveSourceAsync(MigrationSourceFields.Of(request));
        if (source is { Mode: MigrationMode.Api, NightscoutUrl: null })
            return NightscoutUrlRequired();

        request = request with
        {
            NightscoutUrl = source.NightscoutUrl,
            NightscoutApiSecret = source.NightscoutApiSecret,
            MongoConnectionString = source.MongoConnectionString,
            MongoDatabaseName = source.MongoDatabaseName,
        };
        using var reach = PrivateAddressPermit.Enter(await ChosenOriginsAsync(
            request.Mode == MigrationMode.Api
                ? ApprovedAddresses.Origins([request.NightscoutUrl!])
                : MigrationMongoSource.OriginsOf(request.MongoConnectionString),
            ct));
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
        if (HistoryRefusal() is { } historyRefusal)
            return historyRefusal;

        var source = await ResolveSourceAsync(MigrationSourceFields.Of(request));
        request = request with
        {
            NightscoutUrl = source.NightscoutUrl,
            NightscoutApiSecret = source.NightscoutApiSecret,
            MongoConnectionString = source.MongoConnectionString,
            MongoDatabaseName = source.MongoDatabaseName,
        };

        if (request.Mode == MigrationMode.Api)
        {
            if (string.IsNullOrEmpty(request.NightscoutUrl))
            {
                return NightscoutUrlRequired();
            }
            if (!NightscoutAddress.TryResolve(request.NightscoutUrl, out _))
            {
                return this.ProblemWithCode(MigrationProblemCodes.UrlInvalid, NightscoutAddress.InvalidUrlMessage, StatusCodes.Status400BadRequest);
            }
        }
        else
        {
            if (string.IsNullOrEmpty(request.MongoConnectionString))
            {
                return this.ProblemWithCode(
                    MigrationProblemCodes.MongoConnectionMissing,
                    "MongoDB connection string is required for MongoDB mode",
                    StatusCodes.Status400BadRequest);
            }
            if (string.IsNullOrEmpty(request.MongoDatabaseName))
            {
                return this.ProblemWithCode(
                    MigrationProblemCodes.MongoDatabaseMissing,
                    "MongoDB database name is required for MongoDB mode",
                    StatusCodes.Status400BadRequest);
            }
            if (MigrationMongoSource.Refusal(request.MongoConnectionString, request.MongoDatabaseName) is { } refusal)
            {
                var (code, detail) = refusal switch
                {
                    MigrationConnectionFailure.MongoSignInUnsupported => (
                        MigrationProblemCodes.MongoSignInUnsupported,
                        "The MongoDB connection string must sign in with a user name and password or a certificate"),
                    MigrationConnectionFailure.MongoDatabaseNameInvalid => (
                        MigrationProblemCodes.MongoDatabaseInvalid,
                        "The MongoDB database name has a character that MongoDB does not allow"),
                    _ => (
                        MigrationProblemCodes.MongoConnectionInvalid,
                        "The MongoDB connection string cannot be read"),
                };
                return this.ProblemWithCode(code, detail, StatusCodes.Status400BadRequest);
            }
        }

        using var reach = PrivateAddressPermit.Enter(await ChosenOriginsAsync(
            request.Mode == MigrationMode.Api
                ? ApprovedAddresses.Origins([request.NightscoutUrl!])
                : MigrationMongoSource.OriginsOf(request.MongoConnectionString),
            ct));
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
        catch (MigrationAlreadyRunningException)
        {
            return this.ProblemWithCode(
                MigrationProblemCodes.AlreadyRunning,
                "A migration is already running for this tenant.",
                StatusCodes.Status409Conflict,
                "Conflict");
        }
    }

    /// <summary>
    /// The origins among <paramref name="origins"/> that the caller chooses as somebody who runs the server
    /// (<see cref="PrivateAddressPermit"/>) by naming the source in the request, as they do one of the server's own settings
    /// (<see cref="InstanceStanding.HeldByAsync"/> gives it to no one else). None for any other caller.
    /// </summary>
    private async Task<IReadOnlyList<string>> ChosenOriginsAsync(IEnumerable<string> origins, CancellationToken ct) =>
        HttpContext.GetAuthContext()?.IsPlatformAdmin == true
            ? await _privateOrigins.AmongAsync(origins, ct)
            : [];

    /// <summary>
    /// The source a request reads (<see cref="IMigrationJobService.ResolveSource"/>). Only one that
    /// names none turns on the caller's standing, so the instance is counted only then.
    /// </summary>
    private async Task<MigrationSourceFields> ResolveSourceAsync(MigrationSourceFields requested) =>
        requested.NamesNoSource
            ? _migrationService.ResolveSource(requested, await MayUseConfiguredSourceAsync())
            : requested;

    /// <summary>
    /// Whether the caller is told of the source the instance's settings name, may test it and may import from it. One who
    /// may start no migration (<see cref="HistoryRefusal"/>) has no use for it.
    /// </summary>
    private async Task<bool> MayUseConfiguredSourceAsync() =>
        HistoryRefusal() is null && await InstanceStanding.HeldByAsync(HttpContext);

    /// <summary>
    /// The refusal of a caller held to the last 24 hours, or null. A migration imports the source's access
    /// tokens with no such limit, and records the caller could not read.
    /// </summary>
    private ObjectResult? HistoryRefusal() =>
        HttpContext.IsCallerHistoryClamped() || HttpContext.CallerGrantCeiling() is { HistoryClamped: true }
            ? Problem(detail: HttpContextExtensions.HistoryCeilingDetail, statusCode: StatusCodes.Status403Forbidden)
            : null;

    private ObjectResult NightscoutUrlRequired() =>
        this.ProblemWithCode(
            MigrationProblemCodes.UrlMissing, "Nightscout URL is required for API mode", StatusCodes.Status400BadRequest);

    /// <summary>
    /// Start a migration using saved connector credentials (e.g., after Nightscout connector setup),
    /// over the history the connector is set to import, and with only the types of record that are on there. The request does not name the address, so one on a private
    /// network has to be approved for the connector first
    /// (<see cref="IConnectorConfigurationService.GetOriginsToApproveAsync"/>).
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
        if (HistoryRefusal() is { } historyRefusal)
            return historyRefusal;

        var source = await NightscoutConnectorSource.ReadAsync(_connectorConfigService, connectorName, ct);
        if (source is null)
        {
            return this.ProblemWithCode(
                MigrationProblemCodes.ConnectorNotSaved,
                "No saved configuration found for the connector",
                StatusCodes.Status400BadRequest);
        }

        var (url, apiSecret, _) = source;

        if (string.IsNullOrEmpty(url))
        {
            return this.ProblemWithCode(
                MigrationProblemCodes.ConnectorNoUrl,
                "Nightscout URL not found in connector configuration",
                StatusCodes.Status400BadRequest);
        }

        if (!NightscoutAddress.TryResolve(url, out _))
        {
            return this.ProblemWithCode(MigrationProblemCodes.UrlInvalid, NightscoutAddress.InvalidUrlMessage, StatusCodes.Status400BadRequest);
        }

        var request = new StartMigrationRequest
        {
            Mode = MigrationMode.Api,
            NightscoutUrl = url,
            NightscoutApiSecret = apiSecret,
            StartDate = source.HistoryStart(_timeProvider.GetUtcNow().UtcDateTime),
            Collections = source.Collections,
            SwitchedOff = source.SwitchedOff,
        };

        if (await _connectorConfigService.GetStoredAsync(connectorName, ct) is { } stored
            && await _connectorConfigService.GetOriginsToApproveAsync(connectorName, stored.Response.Configuration, stored, ct) is [_, ..] toApprove
            && toApprove.Intersect(ApprovedAddresses.Origins([url]), StringComparer.OrdinalIgnoreCase).ToList() is [_, ..] open)
        {
            return this.NotApproved(open, "Save the connector and approve the address, then start the import.");
        }

        using var reach = PrivateAddressPermit.Enter(source.ApprovedOrigins);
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
        catch (MigrationAlreadyRunningException)
        {
            return this.ProblemWithCode(
                MigrationProblemCodes.AlreadyRunning,
                "A migration is already running for this tenant.",
                StatusCodes.Status409Conflict,
                "Conflict");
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
    public async Task<ActionResult<IReadOnlyList<MigrationJobInfo>>> GetHistory(CancellationToken ct)
    {
        var saved = await _connectorConfigService.GetConfigurationAsync(UnitsAndTimezoneService.NightscoutConnector, ct);
        var history = await _migrationService.GetHistoryAsync(
            _tenantAccessor.TenantId, NightscoutConnectorSource.SavedUrl(saved), ct);
        return Ok(history);
    }

    /// <inheritdoc cref="IMigrationJobService.GetPendingConfig"/>
    [HttpGet("pending-config")]
    [RemoteQuery]
    [ProducesResponseType(typeof(PendingMigrationConfig), StatusCodes.Status200OK)]
    public async Task<ActionResult<PendingMigrationConfig>> GetPendingConfig()
    {
        var config = _migrationService.GetPendingConfig(await MayUseConfiguredSourceAsync());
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

/// <summary>The problem codes the migration routes answer a refused start with, which the web app words itself.</summary>
public static class MigrationProblemCodes
{
    public const string UrlInvalid = "migration_url_invalid";
    public const string UrlMissing = "migration_url_missing";
    public const string MongoConnectionMissing = "migration_mongo_connection_missing";
    public const string MongoDatabaseMissing = "migration_mongo_database_missing";
    public const string MongoDatabaseInvalid = "migration_mongo_database_invalid";
    public const string MongoConnectionInvalid = "migration_mongo_connection_invalid";
    public const string MongoSignInUnsupported = "migration_mongo_sign_in_unsupported";
    public const string ConnectorNotSaved = "migration_connector_not_saved";
    public const string ConnectorNoUrl = "migration_connector_no_url";
    public const string AlreadyRunning = "migration_already_running";
}
