using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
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
    /// shows now. A conflict carries a <c>reason</c>, such as <c>unreachable</c>.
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

    /// <inheritdoc cref="PeerDirectory.SuspendAsync"/>
    [HttpPost("{id:guid}/suspend")]
    [RemoteCommand(Invalidates = ["GetPeers", "ReviewIdentity"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Suspend(Guid id, CancellationToken ct) =>
        await AnsweredAsync(
            AuthAuditEventType.PeerSuspended,
            new() { ["peer_id"] = id },
            await directory.SuspendAsync(id, ct) ? null : PeerRefusal.Unknown);

    /// <inheritdoc cref="PeerDirectory.RefreshAsync"/>
    /// <remarks>
    /// Nothing else reads a peer's document again until a site owner approves another link with
    /// it. No content when the peer is in good standing afterwards. A conflict carries a
    /// <c>reason</c>: <c>suspended</c> when the document suspended the peer or it already was;
    /// <c>blocked</c> when the operator's blocks refuse the peer, which is then not asked;
    /// <c>document_blocked</c> when they refuse only what its document shows;
    /// <c>changed_meanwhile</c> when the peer's record changed while the document was being read;
    /// <c>unreachable</c> and the like when no document was read. In the last three cases nothing
    /// was applied and the peer is as it was.
    /// </remarks>
    [HttpPost("{id:guid}/refresh")]
    [RemoteCommand(Invalidates = ["GetPeers", "ReviewIdentity"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Refresh(Guid id, CancellationToken ct)
    {
        var outcome = await directory.RefreshAsync(id, ct);
        return await AnsweredAsync(AuthAuditEventType.PeerRefreshed, new() { ["peer_id"] = id }, outcome.Refusal);
    }

    /// <inheritdoc cref="PeerDirectory.ReinstateAsync"/>
    /// <remarks>
    /// The one way a suspension ends. A site owner cannot end one, since it would end it for every
    /// site on this server. A conflict carries a <c>reason</c>: <c>document_changed</c> when the
    /// peer no longer shows the keys named, <c>not_suspended</c> when there is nothing to lift,
    /// <c>document_blocked</c> when a key named, or a key that announced one, is blocked,
    /// <c>blocked</c> when the peer's address is.
    /// </remarks>
    [HttpPost("{id:guid}/reinstate")]
    [RemoteCommand(Invalidates = ["GetPeers", "ReviewIdentity"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Reinstate(Guid id, [FromBody] ReinstatePeerRequest request, CancellationToken ct)
    {
        var outcome = await directory.ReinstateAsync(id, request.KeyIds, ct);
        return await AnsweredAsync(
            AuthAuditEventType.PeerReinstated, new() { ["peer_id"] = id, ["key_ids"] = request.KeyIds }, outcome.Refusal);
    }

    /// <summary>
    /// The answer to an operator's action on one peer, audited unless there is no such peer:
    /// nothing was tried on a server this one has not met.
    /// </summary>
    private async Task<IActionResult> AnsweredAsync(string eventType, Dictionary<string, object?> details, PeerRefusal? refusal)
    {
        if (refusal != PeerRefusal.Unknown)
            await audit.LogPeerChangeAsync(HttpContext, eventType, details, error: refusal is { } failed ? Reason(failed) : null);

        return refusal is { } refused ? Refused(refused) : NoContent();
    }

    private IActionResult Refused(PeerRefusal refusal) => refusal == PeerRefusal.Unknown
        ? NotFound()
        : Problem(
            detail: "Refused for the peer as it stands or as its identity document shows it; the reason says which.",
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
    public async Task<IActionResult> SetAddressRule([FromBody] UpsertPeerAddressRuleRequest request, CancellationToken ct)
    {
        if (await rules.SetAsync(request.Address, request.Disposition, ct) is not { } rule)
        {
            return Problem(
                detail: "A server address is https, a host and an optional port, with no path.",
                statusCode: StatusCodes.Status400BadRequest,
                title: "Bad Request");
        }

        await audit.LogPeerChangeAsync(
            HttpContext,
            AuthAuditEventType.PeerAddressRuleSet,
            new() { ["address"] = rule.Address, ["disposition"] = rule.Disposition });
        return Ok(rule);
    }

    [HttpDelete("address-rules/{id:guid}")]
    [RemoteCommand(Invalidates = ["GetAddressRules", "GetPeers"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RemoveAddressRule(Guid id, CancellationToken ct)
    {
        if (await rules.RemoveAsync(id, ct) is not { } rule)
            return NotFound();

        await audit.LogPeerChangeAsync(
            HttpContext,
            AuthAuditEventType.PeerAddressRuleRemoved,
            new() { ["address"] = rule.Address, ["disposition"] = rule.Disposition });
        return NoContent();
    }

    [HttpGet("key-blocks")]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<PeerKeyBlock>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetKeyBlocks(CancellationToken ct) => Ok(await keyBlocks.ListAsync(ct));

    /// <summary>
    /// Blocks a signing key by its id, as <c>keyIds</c> of a peer lists it, under any address: a
    /// block on an address alone is passed by the same server under another host name or port. It
    /// reaches a server that shows the key, a peer whose keys in use include it or descend from
    /// it, however far back and whenever the block is made, and any document that presents it or
    /// a key that descends from it: such a server is not pinned, such a peer is refused, and such
    /// a document is not applied. It does not refuse a peer for a key the peer dropped or
    /// withdrew and none of its keys in use descends from.
    /// </summary>
    /// <remarks>
    /// When a peer's key is found to be stolen, in this order: block the key, which refuses the
    /// peer at once; suspend the peer (<see cref="Suspend"/>); when the peer serves a key the
    /// stolen one did not announce, look at it (<see cref="ReviewIdentity"/>) and confirm that
    /// key's id with the peer's operator by a channel other than the peer's address, since the
    /// review shows what answers at that address and cannot tell the peer's fresh key from one
    /// served by whoever holds the address; then reinstate the peer for it
    /// (<see cref="Reinstate"/>), which removes the stolen key and the keys it announced from the
    /// peer. Do not lift the block to let the peer back: that puts it back on every key the stolen
    /// one announced. A server new to this one escapes a key block by showing a fresh key, so
    /// block its address too.
    /// </remarks>
    [HttpPut("key-blocks")]
    [RemoteCommand(Invalidates = ["GetKeyBlocks", "GetPeers"])]
    [ProducesResponseType(typeof(PeerKeyBlock), StatusCodes.Status200OK)]
    public async Task<IActionResult> BlockKey([FromBody] UpsertPeerKeyBlockRequest request, CancellationToken ct)
    {
        var block = await keyBlocks.BlockAsync(request.KeyId, ct);
        await audit.LogPeerChangeAsync(
            HttpContext, AuthAuditEventType.PeerKeyBlocked, new() { ["key_id"] = block.KeyId });
        return Ok(block);
    }

    [HttpDelete("key-blocks/{id:guid}")]
    [RemoteCommand(Invalidates = ["GetKeyBlocks", "GetPeers"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> UnblockKey(Guid id, CancellationToken ct)
    {
        if (await keyBlocks.RemoveAsync(id, ct) is not { } block)
            return NotFound();

        await audit.LogPeerChangeAsync(
            HttpContext, AuthAuditEventType.PeerKeyUnblocked, new() { ["key_id"] = block.KeyId });
        return NoContent();
    }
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
