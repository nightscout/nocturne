using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.SetupHub;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Identity;

/// <summary>
/// The alerts step of setup. A caller can create starter alert rules, choose where they send, send
/// a test alert, confirm that it arrived, and choose another member for urgent low alerts. Only the
/// owner can use these endpoints.
/// </summary>
[ApiController]
[Tags("Identity")]
[Route("api/v4/setup-hub/alerts")]
[Produces("application/json")]
[Authorize]
public class SetupAlertsController(AlertSetupService alerts) : ControllerBase
{
    [HttpGet]
    [RequireScope(Scope.FullAccess)]
    [RemoteQuery]
    [ProducesResponseType(typeof(AlertSetupStatus), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<AlertSetupStatus>> GetAlertSetup(CancellationToken ct) =>
        HttpContext.GetSubjectId() is { } caller ? Ok(await alerts.GetAsync(caller, ct)) : Forbid();

    /// <summary>Creates or updates the starter rules and where they send.</summary>
    [DenyDemoSubject]
    [RequireScope(true, Scope.FullAccess, Scope.AlertsReadWrite)]
    [HttpPut]
    [RemoteCommand(Invalidates = ["GetAlertSetup", "SetupHub_GetSetupHub"])]
    [ProducesResponseType(typeof(AlertSetupStatus), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<AlertSetupStatus>> SaveAlertSetup(
        [FromBody] SaveAlertSetupRequest request, CancellationToken ct) =>
        Run(caller => alerts.SaveAsync(Maker(caller), request, ct));

    /// <summary>
    /// Keeps a channel that has stopped, on every starter rule where it has stopped. It then stops when
    /// the caller's access ends, or never when that has no end. Only a channel whose destination was
    /// typed in can be kept.
    /// </summary>
    [DenyDemoSubject]
    [RequireScope(true, Scope.FullAccess, Scope.AlertsReadWrite)]
    [HttpPost("channels/{channelId:guid}/keep")]
    [RemoteCommand(Invalidates = ["GetAlertSetup", "SetupHub_GetSetupHub"])]
    [ProducesResponseType(typeof(AlertSetupStatus), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<AlertSetupStatus>> KeepSetupChannel(Guid channelId, CancellationToken ct) =>
        Run(caller => alerts.KeepChannelAsync(Maker(caller), channelId, ct));

    /// <summary>Sends a test alert where the starter rules send.</summary>
    [DenyDemoSubject]
    [RequireScope(true, Scope.FullAccess, Scope.AlertsReadWrite)]
    [HttpPost("test")]
    [RemoteCommand(Invalidates = ["GetAlertSetup"])]
    [ProducesResponseType(typeof(AlertSetupTest), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<AlertSetupTest>> SendSetupTestAlert(CancellationToken ct) =>
        Run(caller => alerts.SendTestAsync(caller, ct));

    [HttpGet("test/{instanceId:guid}")]
    [RequireScope(Scope.FullAccess)]
    [RemoteQuery]
    [ProducesResponseType(typeof(AlertSetupTest), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<ActionResult<AlertSetupTest>> GetSetupTestAlert(Guid instanceId, CancellationToken ct) =>
        Run(_ => alerts.GetTestAsync(instanceId, ct));

    /// <summary>Records that the test alert arrived, which is what finishes the item.</summary>
    [DenyDemoSubject]
    [RequireScope(true, Scope.FullAccess, Scope.AlertsReadWrite)]
    [HttpPost("test/{instanceId:guid}/received")]
    [RemoteCommand(Invalidates = ["GetAlertSetup", "SetupHub_GetSetupHub"])]
    [ProducesResponseType(typeof(AlertSetupStatus), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<AlertSetupStatus>> ConfirmSetupTestAlertReceived(
        Guid instanceId, [FromBody] ConfirmSetupTestAlertRequest request, CancellationToken ct) =>
        Run(caller => alerts.ConfirmReceivedAsync(caller, instanceId, request.Arrived, request.AcknowledgedOpenPageOnly, ct));

    /// <summary>Also sends urgent low alerts to another member, or stops.</summary>
    [DenyDemoSubject]
    [RequireScope(true, Scope.FullAccess, Scope.AlertsReadWrite)]
    [HttpPut("urgent-low-recipients/{subjectId:guid}")]
    [RemoteCommand(Invalidates = ["GetAlertSetup", "SetupHub_GetSetupHub"])]
    [ProducesResponseType(typeof(AlertSetupStatus), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public Task<ActionResult<AlertSetupStatus>> SetUrgentLowRecipient(
        Guid subjectId, [FromBody] SetUrgentLowRecipientRequest request, CancellationToken ct) =>
        Run(caller => alerts.SetUrgentLowRecipientAsync(caller, subjectId, request.Alerted, ct));

    private CredentialMaker Maker(Guid caller) =>
        new(caller, HttpContext.CallerAccessEndsAt(), HttpContext.IsCallerMember());

    private async Task<ActionResult<T>> Run<T>(Func<Guid, Task<T>> action)
    {
        if (HttpContext.GetSubjectId() is not { } caller)
            return Forbid();

        try
        {
            return Ok(await action(caller));
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (MemberAccessChangedException)
        {
            return this.CallerAccessChangedProblem();
        }
    }
}
