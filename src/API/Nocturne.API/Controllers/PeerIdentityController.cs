using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Models.Peers;
using Nocturne.API.Services.Peers;

namespace Nocturne.API.Controllers;

/// <summary>
/// This server's identity document, which another Nocturne server reads to learn its address and
/// the keys it signs with.
/// </summary>
/// <remarks>
/// The document is about the server, not about one site, and nothing in it comes from the request,
/// so every host answers with the same one. A site's host answers too: a server that was given
/// only a site's address learns its server from <see cref="PeerIdentityDocument.Address"/>, and no
/// one pins a document for an address other than the one it names.
/// </remarks>
[ApiController]
[ErrorEnvelope]
[Route(".well-known/nocturne-peer")]
[Tags("Platform")]
[AllowAnonymous]
public class PeerIdentityController(PeerIdentity identity) : ControllerBase
{
    /// <summary>
    /// The identity document. Not found when this server has no configured address, or when its
    /// operator turned dealing with other servers off.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(PeerIdentityDocument), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PeerIdentityDocument>> GetIdentity(CancellationToken ct) =>
        await identity.GetDocumentAsync(ct) is { } document ? Ok(document) : NotFound();
}
