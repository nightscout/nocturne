using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Models.Peers;
using Nocturne.API.Services.Peers;
using Nocturne.Core.Models.Peers;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.PlatformAdmin;

/// <summary>
/// The other Nocturne servers this one has linked with, and the addresses the operator listed or
/// blocked. Which servers are admitted at all is <c>peerPolicy</c> on the platform policy.
/// </summary>
[ApiController]
[ErrorEnvelope]
[Tags("PlatformAdmin")]
[Route("api/v4/admin/peers")]
[Produces("application/json")]
[Authorize(Roles = "platform_admin")]
public class PeerAdminController(PeerDirectory directory, PeerAddressRules rules) : ControllerBase
{
    /// <inheritdoc cref="PeerDirectory.ListAsync"/>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<PeerSummary>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPeers(CancellationToken ct) => Ok(await directory.ListAsync(ct));

    [HttpGet("address-rules")]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<PeerAddressRule>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAddressRules(CancellationToken ct) => Ok(await rules.ListAsync(ct));

    /// <summary>
    /// Lists or blocks a server's address. An address that already has a rule gets the new one.
    /// </summary>
    [HttpPut("address-rules")]
    [RemoteCommand(Invalidates = ["GetAddressRules", "GetPeers"])]
    [ProducesResponseType(typeof(PeerAddressRule), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> SetAddressRule([FromBody] UpsertPeerAddressRuleRequest request, CancellationToken ct) =>
        await rules.SetAsync(request.Address, request.Disposition, ct) is { } rule
            ? Ok(rule)
            : Problem(
                detail: "A server address is https, a host and an optional port, with no path.",
                statusCode: StatusCodes.Status400BadRequest,
                title: "Bad Request");

    [HttpDelete("address-rules/{id:guid}")]
    [RemoteCommand(Invalidates = ["GetAddressRules", "GetPeers"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RemoveAddressRule(Guid id, CancellationToken ct) =>
        await rules.RemoveAsync(id, ct) ? NoContent() : NotFound();
}

/// <param name="Address">The server's address, <c>https://host[:port]</c>.</param>
public sealed record UpsertPeerAddressRuleRequest(string Address, PeerAddressDisposition Disposition);
