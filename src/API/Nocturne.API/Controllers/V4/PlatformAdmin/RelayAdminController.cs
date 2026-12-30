using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Relay;
using Nocturne.API.Services.Relay;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.PlatformAdmin;

/// <summary>
/// This instance's connection to Nocturne Relay: its status, connecting with a code an admin
/// approves at the relay, and disconnecting. The relay key never leaves the server.
/// </summary>
[ApiController]
[ErrorEnvelope]
[Tags("PlatformAdmin")]
[Route("api/v4/admin/relay")]
[Produces("application/json")]
[Authorize(Roles = "platform_admin")]
public class RelayAdminController(
    RelayStatusReader status,
    RelayConnector connector,
    IRelaySignInSwitch signInSwitch,
    RelaySignIn signIn,
    RelayPlanCheck planCheck,
    IRelayRegistrationStore store) : ControllerBase
{
    /// <summary>The registration, the entitlement as this instance acts on it, and the socket.</summary>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(RelayStatus), StatusCodes.Status200OK)]
    public async Task<ActionResult<RelayStatus>> GetRelayStatus(CancellationToken ct) => Ok(await status.GetAsync(ct));

    /// <summary>
    /// Starts a connect: makes a new key and asks the relay for a code to approve. While connected,
    /// this is a reconnect, and the key in use stays until the new one is approved.
    /// </summary>
    [HttpPost("connect")]
    [RemoteCommand(Invalidates = ["GetRelayStatus"])]
    [ProducesResponseType(typeof(RelayStatus), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> ConnectRelay(CancellationToken ct)
    {
        if (await HttpContext.IsSessionCallerInactiveAsync(ct))
            return Challenge();

        return await connector.StartAsync(ct) switch
        {
            RelayStartRefusal.None => Ok(await status.GetAsync(ct)),
            RelayStartRefusal.RateLimited => this.ProblemWithCode(
                RelayProblemCodes.RateLimited, "The relay asked to wait before connecting again.", StatusCodes.Status429TooManyRequests),
            RelayStartRefusal.Unreachable => this.ProblemWithCode(
                RelayProblemCodes.Unreachable, "The relay could not be reached.", StatusCodes.Status502BadGateway),
            RelayStartRefusal.NoPublicOrigin => this.ProblemWithCode(
                RelayProblemCodes.NoPublicOrigin, "This server has no base domain to register.", StatusCodes.Status409Conflict),
            _ => this.ProblemWithCode(
                RelayProblemCodes.Refused, "The relay refused to start a connect.", StatusCodes.Status502BadGateway),
        };
    }

    /// <summary>
    /// Fetches the entitlement token now rather than on the server's schedule, for a plan that was
    /// stopped and may have been paid again, and opens the socket when the plan runs. A press within a
    /// minute of the last fetch answers from the token stored (<see cref="RelayPlanCheck"/>).
    /// </summary>
    [HttpPost("check")]
    [RemoteCommand(Invalidates = ["GetRelayStatus"])]
    [ProducesResponseType(typeof(RelayPlanCheckResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<RelayPlanCheckResponse>> CheckRelayPlan(CancellationToken ct)
    {
        var outcome = await planCheck.CheckAsync(ct);
        return Ok(new RelayPlanCheckResponse { Outcome = outcome, Status = await status.GetAsync(ct) });
    }

    /// <summary>Drops a connect that waits for approval. A key already in use is kept.</summary>
    [HttpPost("connect/cancel")]
    [RemoteCommand(Invalidates = ["GetRelayStatus"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> CancelRelayConnect(CancellationToken ct)
    {
        await connector.CancelAsync(ct);
        return NoContent();
    }

    /// <summary>
    /// Turns the platform setting "Offer sign-in through Nocturne Relay" on or off, and the relay row
    /// with it. Off, people who sign in only through the relay cannot sign in until it is on again
    /// (<see cref="RelayStatus.SignInOnlyWayIn"/> counts them); every other relayed service stays.
    /// </summary>
    [HttpPut("sign-in")]
    [RemoteCommand(Invalidates = ["GetRelayStatus"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> SetRelaySignIn([FromBody] RelaySignInSwitchRequest request, CancellationToken ct)
    {
        if (await HttpContext.IsSessionCallerInactiveAsync(ct))
            return Challenge();

        await signInSwitch.SetAsync(request.On, ct);
        await signIn.ReconcileProviderAsync(await store.ReadAsync(ct), ct, refreshDiscovery: false);
        return NoContent();
    }

    /// <summary>
    /// Tells the relay to delete the key, then forgets the registration whatever the relay said.
    /// <see cref="RelayDisconnectResponse.Confirmed"/> is false when the relay did not confirm.
    /// </summary>
    [HttpDelete]
    [RemoteCommand(Invalidates = ["GetRelayStatus"])]
    [ProducesResponseType(typeof(RelayDisconnectResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<RelayDisconnectResponse>> DisconnectRelay(CancellationToken ct) =>
        Ok(new RelayDisconnectResponse
        {
            Confirmed = await connector.DisconnectAsync(ct) is RelayDisconnectOutcome.Confirmed or RelayDisconnectOutcome.NotConnected,
        });
}

public sealed class RelaySignInSwitchRequest
{
    /// <summary>Whether this instance offers sign-in through Nocturne Relay while its plan names it.</summary>
    public bool On { get; init; }
}

public sealed class RelayDisconnectResponse
{
    /// <summary>Whether the relay confirmed it deleted the key. When false, remove the instance in the Nocturne account too.</summary>
    public bool Confirmed { get; init; }
}

/// <summary>The codes a failed relay connect carries.</summary>
public static class RelayProblemCodes
{
    public const string Unreachable = "relay_unreachable";
    public const string RateLimited = "relay_rate_limited";
    public const string Refused = "relay_refused";
    public const string NoPublicOrigin = "relay_no_public_origin";
}
