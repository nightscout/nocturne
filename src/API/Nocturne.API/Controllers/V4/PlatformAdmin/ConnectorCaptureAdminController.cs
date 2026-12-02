using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Nocturne.API.Attributes;
using Nocturne.API.Extensions;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Controllers.V4.PlatformAdmin;

/// <summary>
/// Arms and reads the capture of a tenant's connector's raw upstream responses, to settle a question
/// about what the upstream sends. Arm it, let the connector sync, then list and download the captures.
/// </summary>
/// <remarks>
/// Restricted to the instance operator (<c>platform_admin</c>): a capture holds the tenant's health data
/// as the upstream sent it. Captures live in <see cref="ConnectorResponseCaptureStore"/>, in this
/// process's memory only; arming and each download are the only things written to the database, as
/// audit rows.
/// </remarks>
[ApiController]
[ErrorEnvelope]
[Tags("PlatformAdmin")]
[Route("api/v4/admin/connectors/{tenantId:guid}/{connectorId}/captures")]
[Produces("application/json")]
[Authorize(Roles = "platform_admin")]
public class ConnectorCaptureAdminController(
    ConnectorResponseCaptureStore store,
    ITenantService tenants,
    IAuthAuditService authAudit,
    TimeProvider clock) : ControllerBase
{
    private const int DefaultResponses = 5;

    /// <summary>
    /// Arm the capture of the connector's next responses for the tenant, replacing any arm it has. It
    /// disarms itself after the count of responses or at the deadline, whichever comes first.
    /// </summary>
    /// <param name="tenantId">The target tenant.</param>
    /// <param name="connectorId">The connector, e.g. <c>carelink</c>.</param>
    /// <param name="request">
    /// How many responses (default 5, at most 50), and until when (default and at most 24 hours from
    /// now). May be left out for both defaults.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPost("arm")]
    [ProducesResponseType(typeof(CaptureArm), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CaptureArm>> Arm(
        Guid tenantId,
        string connectorId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ArmConnectorCaptureRequest? request,
        CancellationToken ct)
    {
        if (await TargetAsync(tenantId, connectorId, ct) is not { } connector)
            return TargetNotFound(tenantId, connectorId);

        CaptureArm arm;
        try
        {
            arm = store.Arm(
                tenantId,
                connector,
                request?.MaxResponses ?? DefaultResponses,
                request?.Until ?? clock.GetUtcNow() + ConnectorResponseCaptureStore.Retention);
        }
        catch (ArgumentOutOfRangeException)
        {
            return Problem(
                detail: $"MaxResponses must be between 1 and {ConnectorResponseCaptureStore.MaxResponsesPerArm}, " +
                    "and Until in the next 24 hours.",
                statusCode: StatusCodes.Status400BadRequest, title: "Bad Request");
        }

        await authAudit.LogAsync(
            AuthAuditEventType.ConnectorCaptureArmed, targetSubjectId: null, success: true,
            ipAddress: HttpContext.GetClientAddress(), userAgent: Request.Headers.UserAgent.ToString(),
            detailsJson: JsonSerializer.Serialize(
                new { connector, maxResponses = arm.RemainingResponses, until = arm.Until }),
            tenantId: tenantId);

        return Ok(arm);
    }

    /// <summary>Disarm the capture before its count or deadline is reached. Captures already taken are kept.</summary>
    /// <param name="tenantId">The target tenant.</param>
    /// <param name="connectorId">The connector.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete("arm")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Disarm(Guid tenantId, string connectorId, CancellationToken ct)
    {
        if (await TargetAsync(tenantId, connectorId, ct) is not { } connector)
            return TargetNotFound(tenantId, connectorId);

        return store.Disarm(tenantId, connector)
            ? NoContent()
            : Problem(
                detail: $"Connector '{connector}' of tenant {tenantId} is not armed.",
                statusCode: StatusCodes.Status404NotFound, title: "Not Found");
    }

    /// <summary>
    /// The arm, if any, and the captures held for the tenant's connector, oldest first, without their
    /// bodies.
    /// </summary>
    /// <param name="tenantId">The target tenant.</param>
    /// <param name="connectorId">The connector.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(ConnectorCaptureList), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ConnectorCaptureList>> List(Guid tenantId, string connectorId, CancellationToken ct)
    {
        if (await TargetAsync(tenantId, connectorId, ct) is not { } connector)
            return TargetNotFound(tenantId, connectorId);

        return Ok(new ConnectorCaptureList
        {
            Arm = store.GetArm(tenantId, connector),
            Captures =
            [
                .. store.List(tenantId, connector).Select(c => new CapturedResponseSummary
                {
                    Id = c.Id,
                    CapturedAt = c.CapturedAt,
                    Method = c.Method,
                    Url = c.Url,
                    Status = c.Status,
                    ContentType = c.ContentType,
                    BodyLength = c.Body.Length,
                    Truncated = c.Truncated,
                }),
            ],
        });
    }

    /// <summary>Download one capture, with its redacted body.</summary>
    /// <param name="tenantId">The target tenant.</param>
    /// <param name="connectorId">The connector.</param>
    /// <param name="captureId">The capture, from the list.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet("{captureId:guid}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(CapturedResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<CapturedResponse>> Download(
        Guid tenantId, string connectorId, Guid captureId, CancellationToken ct)
    {
        if (await TargetAsync(tenantId, connectorId, ct) is not { } connector)
            return TargetNotFound(tenantId, connectorId);

        if (store.Get(tenantId, connector, captureId) is not { } capture)
        {
            return Problem(
                detail: $"No capture {captureId} is held for connector '{connector}' of tenant {tenantId}.",
                statusCode: StatusCodes.Status404NotFound, title: "Not Found");
        }

        await authAudit.LogAsync(
            AuthAuditEventType.ConnectorCaptureDownloaded, targetSubjectId: null, success: true,
            ipAddress: HttpContext.GetClientAddress(), userAgent: Request.Headers.UserAgent.ToString(),
            detailsJson: JsonSerializer.Serialize(new { connector, captureId }),
            tenantId: tenantId);

        return Ok(capture);
    }

    /// <summary>Drop every capture held for the tenant's connector. The arm, if any, stays.</summary>
    /// <param name="tenantId">The target tenant.</param>
    /// <param name="connectorId">The connector.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Clear(Guid tenantId, string connectorId, CancellationToken ct)
    {
        if (await TargetAsync(tenantId, connectorId, ct) is not { } connector)
            return TargetNotFound(tenantId, connectorId);

        store.Clear(tenantId, connector);
        return NoContent();
    }

    /// <summary>The connector's id when both the tenant and the connector exist, else <c>null</c>.</summary>
    private async Task<string?> TargetAsync(Guid tenantId, string connectorId, CancellationToken ct) =>
        ConnectorMetadataService.GetRegistrationByConnectorId(connectorId) is { } registration
        && await tenants.GetByIdAsync(tenantId, ct) is not null
            ? registration.ConnectorId
            : null;

    private ObjectResult TargetNotFound(Guid tenantId, string connectorId) =>
        Problem(
            detail: $"No tenant {tenantId} with a connector '{ConnectorNames.Canonical(connectorId)}' exists.",
            statusCode: StatusCodes.Status404NotFound, title: "Not Found");
}

/// <summary>What to capture. Both values are optional.</summary>
public class ArmConnectorCaptureRequest
{
    /// <summary>How many responses to capture: 1 to 50, 5 when absent.</summary>
    public int? MaxResponses { get; init; }

    /// <summary>
    /// When to disarm if the responses are not used up first: within 24 hours, 24 hours from now when
    /// absent.
    /// </summary>
    public DateTimeOffset? Until { get; init; }
}

/// <summary>A tenant's connector's arm and captures.</summary>
public class ConnectorCaptureList
{
    /// <summary>The arm in force, or <c>null</c> when the connector is not armed.</summary>
    public CaptureArm? Arm { get; init; }

    public List<CapturedResponseSummary> Captures { get; init; } = [];
}

/// <summary>A <see cref="CapturedResponse"/> without its body.</summary>
public class CapturedResponseSummary
{
    public Guid Id { get; init; }

    public DateTimeOffset CapturedAt { get; init; }

    public required string Method { get; init; }

    public required string Url { get; init; }

    public int Status { get; init; }

    public string? ContentType { get; init; }

    /// <summary>The length of the kept body, in characters.</summary>
    public int BodyLength { get; init; }

    public bool Truncated { get; init; }
}
