using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Services.Relay;

namespace Nocturne.API.Controllers.V4.Relay;

/// <summary>
/// The bot's way to Discord through Nocturne Relay: whether the relay offers Discord to this
/// instance, and the sends the bot makes there. Only the instance key can call it.
/// </summary>
/// <remarks>
/// Called server-to-server by the bot in the web app from the apex host. A send reaches the relay
/// only from the process holding the relay socket; any other answers <c>not_connected</c>, which the
/// bot reports as a relay fault so that the alert falls back.
/// </remarks>
[ApiController]
[ErrorEnvelope]
[Tags("Platform")]
[Route("api/v4/relay/chat")]
[Produces("application/json")]
[RequireInstanceKeyAuth]
public class RelayChatController(IRelayDiscordStore store, RelayDiscordSender sender) : ControllerBase
{
    /// <summary>The relay's shared Discord application, when the relay offers Discord to this instance.</summary>
    [HttpGet("discord")]
    [ProducesResponseType(typeof(RelayChatDiscordStatus), StatusCodes.Status200OK)]
    public async Task<ActionResult<RelayChatDiscordStatus>> GetRelayChatDiscord(CancellationToken ct) =>
        Ok(new RelayChatDiscordStatus { ApplicationId = (await store.ReadAsync(ct)).ApplicationId });

    /// <summary>
    /// Sends one Discord message, reply, edit or deletion through the relay and returns what the
    /// relay answered. A refusal is a 200 with <c>ok: false</c>: the error is the relay's, not this request's.
    /// </summary>
    [HttpPost("discord/send")]
    [ProducesResponseType(typeof(RelayDiscordSendResult), StatusCodes.Status200OK)]
    public async Task<ActionResult<RelayDiscordSendResult>> SendRelayChatDiscord(
        [FromBody] RelayDiscordSendRequest request, CancellationToken ct) =>
        Ok(await sender.SendAsync(request, ct));
}

public sealed class RelayChatDiscordStatus
{
    /// <summary>
    /// Null until the relay has offered Discord to this instance in a hello, and kept when a later
    /// hello withdraws it (<see cref="RelayDiscordRecord.ApplicationId"/>).
    /// </summary>
    public string? ApplicationId { get; set; }
}
