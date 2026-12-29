using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;
using Nocturne.API.Services.Legacy.Socket;

namespace Nocturne.API.Controllers.V4.Realtime;

/// <summary>
/// The writes a classic Nightscout socket sends (<c>dbAdd</c>, <c>dbUpdate</c>, <c>dbUpdateUnset</c>,
/// <c>dbRemove</c>), which the socket.io bridge forwards with the socket's own credential and answers
/// the socket's ack with.
/// </summary>
/// <remarks>
/// Anonymous, because upstream answers a malformed message or an unknown collection before it asks
/// whether the socket is authorized. What the caller may write is read from the request's own
/// credential (<see cref="LegacySocketPermissions.Of"/>), never from the body, so a caller that reaches
/// this directly can do no more than the same credential can over the v1 REST endpoints, and an
/// unauthenticated one writes nothing. Left out of the generated client: only the bridge calls it.
/// <para>
/// Not rate limited as other anonymous endpoints are: an unauthenticated caller is refused before
/// anything is read or stored, and a limit by address would throttle the bridge, which sends every
/// socket's writes from one.
/// </para>
/// </remarks>
[ApiController]
[Route("api/v4/legacy-socket")]
[ApiExplorerSettings(IgnoreApi = true)]
public class LegacySocketController(LegacySocketWriteService writes) : ControllerBase
{
    private static readonly IReadOnlyDictionary<string, LegacySocketEvent> Events =
        new Dictionary<string, LegacySocketEvent>(StringComparer.Ordinal)
        {
            ["dbAdd"] = LegacySocketEvent.DbAdd,
            ["dbUpdate"] = LegacySocketEvent.DbUpdate,
            ["dbUpdateUnset"] = LegacySocketEvent.DbUpdateUnset,
            ["dbRemove"] = LegacySocketEvent.DbRemove,
        };

    /// <summary>Answers one classic socket write with the ack upstream sends.</summary>
    [HttpPost]
    [AllowAnonymous]
    [ScopeDecidedBy(typeof(LegacySocketConditions), nameof(LegacySocketConditions.Refusal))]
    [ErrorEnvelope]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<JsonNode>> Write([FromBody] LegacySocketWrite request, CancellationToken cancellationToken)
    {
        if (HttpContext.GetTenantContext() is null)
            return StatusCode(StatusCodes.Status403Forbidden);

        if (!Events.TryGetValue(request.Event, out var socketEvent))
            return this.BadRequestProblem($"Unknown classic socket event '{LogText.Quote(request.Event)}'.");

        return Ok(await writes.HandleAsync(
            socketEvent,
            request.Message,
            request.Authorized,
            Permissions(),
            cancellationToken));
    }

    private LegacySocketPermissions Permissions()
    {
        var permissions = LegacySocketPermissions.Of(HttpContext.GetGrantedScopes(), HttpContext.IsAuthenticated());
        return HttpContext.IsAuthenticated()
            ? permissions with { WriteScopes = ProfileSwitchWriteScopeGuard.WriteScopesOf(HttpContext) }
            : permissions;
    }
}

/// <summary>A classic socket write as the bridge forwards it.</summary>
/// <param name="Event">The socket event: <c>dbAdd</c>, <c>dbUpdate</c>, <c>dbUpdateUnset</c> or <c>dbRemove</c>.</param>
/// <param name="Message">The message the client sent, as it sent it.</param>
/// <param name="Authorized">Whether the socket has authorized.</param>
public sealed record LegacySocketWrite(string Event, JsonElement Message, bool Authorized);
