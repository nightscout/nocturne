using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Extensions;
using Nocturne.API.Models.Peers;
using Nocturne.API.Services.Peers;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Peers;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.V4.PlatformAdmin;

/// <summary>
/// The other Nocturne servers this one has linked with, the addresses the operator listed or
/// blocked, and the keys the operator blocked. Which servers are admitted at all is
/// <c>peerPolicy</c> on the platform policy.
/// </summary>
[ApiController]
[ErrorEnvelope]
[Tags("PlatformAdmin")]
[Route("api/v4/admin/peers")]
[Produces("application/json")]
[Authorize(Roles = "platform_admin")]
public class PeerAdminController(
    PeerDirectory directory, PeerAddressRules rules, PeerKeyBlocks keyBlocks, IAuthAuditService audit)
    : ControllerBase
{
    /// <inheritdoc cref="PeerDirectory.ListAsync"/>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<PeerSummary>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetPeers(CancellationToken ct) => Ok(await directory.ListAsync(ct));

    /// <inheritdoc cref="PeerDirectory.ReviewAsync"/>
    /// <remarks>
    /// Read it before <see cref="Reinstate"/>: it is how the operator sees what a suspended peer
    /// changed. A conflict carries a <c>reason</c>, such as <c>unreachable</c>.
    /// </remarks>
    [HttpGet("{id:guid}/identity")]
    [RemoteQuery]
    [ProducesResponseType(typeof(PeerIdentityReview), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ReviewIdentity(Guid id, CancellationToken ct)
    {
        var (review, refusal) = await directory.ReviewAsync(id, ct);
        return review is not null ? Ok(review) : Refused(refusal!.Value);
    }

    /// <inheritdoc cref="PeerDirectory.ReinstateAsync"/>
    /// <remarks>
    /// The one way a suspension ends. A site owner cannot end one, since it would end it for every
    /// site on this server. A conflict carries a <c>reason</c>: <c>document_changed</c> when the
    /// peer no longer shows the keys named, <c>not_suspended</c> when there is nothing to lift.
    /// </remarks>
    [HttpPost("{id:guid}/reinstate")]
    [RemoteCommand(Invalidates = ["GetPeers", "ReviewIdentity"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Reinstate(Guid id, [FromBody] ReinstatePeerRequest request, CancellationToken ct)
    {
        var outcome = await directory.ReinstateAsync(id, request.KeyIds, ct);
        if (outcome.Refusal != PeerRefusal.Unknown)
        {
            await audit.LogAsync(
                AuthAuditEventType.PeerReinstated,
                targetSubjectId: null,
                success: outcome.Peer is not null,
                ipAddress: HttpContext.GetClientAddress(),
                userAgent: Request.Headers.UserAgent.ToString(),
                errorMessage: outcome.Refusal is { } failed ? Reason(failed) : null,
                detailsJson: JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    [AuthAuditKind.Key] = AuthAuditKind.Global,
                    ["peer_id"] = id,
                    ["key_ids"] = request.KeyIds,
                }),
                actor: AuthAuditActor.From(HttpContext.GetAuthContext()));
        }

        return outcome.Refusal is { } refusal ? Refused(refusal) : NoContent();
    }

    private IActionResult Refused(PeerRefusal refusal) => refusal == PeerRefusal.Unknown
        ? NotFound()
        : Problem(
            detail: "The peer's identity document could not be accepted.",
            statusCode: StatusCodes.Status409Conflict,
            title: "Conflict",
            extensions: new Dictionary<string, object?> { ["reason"] = Reason(refusal) });

    private static string Reason(PeerRefusal refusal) => JsonNamingPolicy.SnakeCaseLower.ConvertName(refusal.ToString());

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

    [HttpGet("key-blocks")]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<PeerKeyBlock>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetKeyBlocks(CancellationToken ct) => Ok(await keyBlocks.ListAsync(ct));

    /// <summary>
    /// Blocks a signing key by its id, as <c>keyIds</c> of a peer lists it. Every server that shows
    /// the key or is pinned to it is refused, under any address: a block on an address alone is
    /// passed by the same server under another host name or port.
    /// </summary>
    [HttpPut("key-blocks")]
    [RemoteCommand(Invalidates = ["GetKeyBlocks", "GetPeers"])]
    [ProducesResponseType(typeof(PeerKeyBlock), StatusCodes.Status200OK)]
    public async Task<IActionResult> BlockKey([FromBody] UpsertPeerKeyBlockRequest request, CancellationToken ct) =>
        Ok(await keyBlocks.BlockAsync(request.KeyId, ct));

    [HttpDelete("key-blocks/{id:guid}")]
    [RemoteCommand(Invalidates = ["GetKeyBlocks", "GetPeers"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UnblockKey(Guid id, CancellationToken ct) =>
        await keyBlocks.RemoveAsync(id, ct) ? NoContent() : NotFound();
}

/// <param name="Address">The server's address, <c>https://host[:port]</c>.</param>
public sealed record UpsertPeerAddressRuleRequest(string Address, PeerAddressDisposition Disposition);

/// <param name="KeyIds">
/// The ids of the keys the operator accepts, as <c>keyIds</c> of the peer's identity review listed
/// them. The suspension is lifted only if the peer still shows exactly these.
/// </param>
public sealed record ReinstatePeerRequest(IReadOnlyList<string> KeyIds);

/// <param name="KeyId">The id of the key to block.</param>
public sealed record UpsertPeerKeyBlockRequest(string KeyId);
