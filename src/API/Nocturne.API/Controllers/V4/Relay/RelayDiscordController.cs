using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Controllers.V4.PlatformAdmin;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Multitenancy;

namespace Nocturne.API.Controllers.V4.Relay;

/// <summary>
/// Discord through Nocturne Relay for a signed-in member: the code to type after <c>/connect</c>,
/// and the relayed Discord sign-ins that link an account or add the bot to a server.
/// </summary>
[ApiController]
[ErrorEnvelope]
[Tags("Platform")]
[Route("api/v4/relay/discord")]
[Produces("application/json")]
[Authorize]
// A relayed sign-in binds a Discord account for a subject; the demo's subject is shared by every visitor.
[DenyDemoSubject]
public class RelayDiscordController(
    IRelayDiscordStore store,
    RelayDiscordLinks links,
    RelayChat chat,
    ITenantAccessor tenants,
    IOptions<BaseDomainOptions> baseDomain) : ControllerBase
{
    /// <summary>The path the relay returns a person to, on a site of this instance.</summary>
    public const string FinalizePath = "/auth/bot/discord/finalize";

    /// <summary>
    /// Whether the relay offers Discord to this instance, the code to type after <c>/connect</c>, and
    /// which of the member's Discord accounts linked to this site the relay holds no link for.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(typeof(RelayDiscordStatus), StatusCodes.Status200OK)]
    public async Task<ActionResult<RelayDiscordStatus>> GetRelayDiscordStatus(CancellationToken ct)
    {
        var record = await store.ReadAsync(ct);
        if (!record.Offered)
            return Ok(new RelayDiscordStatus { Withdrawn = record.Withdrawn });

        List<string>? unheld = null;
        if (chat.Discord is { } discord && HttpContext.GetAuthContext()?.SubjectId is { } subjectId)
        {
            var held = discord.Links.ToHashSet(StringComparer.Ordinal);
            unheld = [.. (await store.LinkedUsersOfAsync(tenants.TenantId, subjectId, ct)).Where(u => !held.Contains(u)).Order(StringComparer.Ordinal)];
        }

        return Ok(new RelayDiscordStatus { Offered = true, ConnectCode = record.ConnectCode, UnheldUserIds = unheld });
    }

    /// <summary>
    /// The relay's Discord authorization address for linking the member's Discord account or adding
    /// the bot to a server. The relay returns the person to <c>returnTo</c> with <c>state</c> and a claim.
    /// </summary>
    /// <remarks>
    /// Only a platform admin may add the bot to a server: the relay routes every command typed in
    /// that server to this instance, and counts it against the instance's server limit.
    /// </remarks>
    [HttpPost("authorize")]
    [RequireInteractiveSession]
    [ProducesResponseType(typeof(RelayDiscordAuthorizeResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> AuthorizeRelayDiscord([FromBody] RelayDiscordAuthorizeBody body, CancellationToken ct)
    {
        if (!RelayDiscordPurposes.IsKnown(body.Purpose) || !IsState(body.State) || !IsReturnTo(body.ReturnTo))
            return this.ProblemWithCode(RelayDiscordProblemCodes.Invalid, "The request is not valid.", StatusCodes.Status400BadRequest);
        if (body.Purpose == RelayDiscordPurposes.Install && HttpContext.GetAuthContext() is not { IsPlatformAdmin: true })
            return this.ProblemWithCode(RelayDiscordProblemCodes.Forbidden, "Only a platform admin can add the bot to a Discord server.", StatusCodes.Status403Forbidden);

        var outcome = await links.AuthorizeAsync(body.Purpose, body.ReturnTo, body.State, ct);
        if (outcome.Url is { } url)
            return Ok(new RelayDiscordAuthorizeResult { Url = url });

        return outcome.Error switch
        {
            RelayDiscordAuthorizeOutcome.NotOffered => this.ProblemWithCode(
                RelayDiscordProblemCodes.NotOffered, "Nocturne Relay does not offer Discord to this server.", StatusCodes.Status409Conflict),
            RelayDiscordAuthorizeOutcome.PlanEnded => this.ProblemWithCode(
                RelayDiscordProblemCodes.PlanEnded, "The Nocturne Relay plan of this server does not allow new Discord links.", StatusCodes.Status409Conflict),
            RelayProtocol.Errors.LimitReached => this.ProblemWithCode(
                RelayDiscordProblemCodes.LimitReached, "This server has reached the Nocturne Relay limit for Discord.", StatusCodes.Status409Conflict),
            RelayProtocol.Errors.RateLimited => this.ProblemWithCode(
                RelayProblemCodes.RateLimited, "Nocturne Relay asked to wait.", StatusCodes.Status429TooManyRequests),
            RelayDiscordAuthorizeOutcome.Unreachable => this.ProblemWithCode(
                RelayProblemCodes.Unreachable, "Nocturne Relay could not be reached.", StatusCodes.Status502BadGateway),
            _ => this.ProblemWithCode(
                RelayProblemCodes.Refused, "Nocturne Relay refused the request.", StatusCodes.Status502BadGateway),
        };
    }

    /// <summary>
    /// Checks a claim the relay returned with the member for the flow that sent <c>state</c>. With
    /// <c>keep</c>, a link claim is kept as the proof the relay needs to route that Discord user here.
    /// </summary>
    [HttpPost("claims")]
    [RequireInteractiveSession]
    [ProducesResponseType(typeof(RelayDiscordClaimResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ReadRelayDiscordClaim([FromBody] RelayDiscordClaimBody body, CancellationToken ct)
    {
        if (!IsState(body.State)
            || body.Claim is not { Length: > 0 and <= RelayDiscordStore.MaxProofLength }
            || await links.ReadClaimAsync(body.Claim, body.State, ct) is not { } claim)
            return this.ProblemWithCode(RelayDiscordProblemCodes.InvalidClaim, "The Discord claim is not valid or has expired.", StatusCodes.Status400BadRequest);

        if (body.Keep)
            await links.KeepProofAsync(body.Claim, claim, ct);

        return Ok(new RelayDiscordClaimResponse
        {
            Purpose = claim.Purpose,
            UserId = claim.UserId,
            Username = claim.Username,
            GuildId = claim.GuildId,
        });
    }

    private static bool IsState(string? state) =>
        state is { Length: > 0 and <= RelayDiscordLinks.MaxStateLength } && state.All(c => c is > ' ' and <= '~');

    private bool IsReturnTo(string? returnTo) =>
        Uri.TryCreate(returnTo, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.AbsolutePath == FinalizePath
        && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment)
        && string.IsNullOrEmpty(uri.UserInfo)
        && baseDomain.Value.Covers(uri);
}

public sealed class RelayDiscordStatus
{
    public bool Offered { get; set; }

    /// <summary>Whether the relay offered Discord and no longer does (<see cref="RelayDiscordRecord.Withdrawn"/>).</summary>
    public bool Withdrawn { get; set; }

    /// <summary>What a person types after <c>/connect</c> in Discord to reach this server.</summary>
    public string? ConnectCode { get; set; }

    /// <summary>
    /// The member's Discord accounts linked to this site that the relay holds no link for, so it
    /// sends them nothing until the person runs <c>/connect</c>. Null when this process has not
    /// heard the relay's list (relayed Discord expects a single API process; <see cref="RelayChat"/>).
    /// </summary>
    public List<string>? UnheldUserIds { get; set; }
}

public sealed class RelayDiscordAuthorizeBody
{
    /// <summary><c>link</c> or <c>install</c>.</summary>
    [Required]
    public string Purpose { get; set; } = string.Empty;

    /// <summary>The finalize page on the member's site, a host of this instance.</summary>
    [Required]
    public string ReturnTo { get; set; } = string.Empty;

    /// <summary>Up to 128 printable characters that the relay returns unchanged.</summary>
    [Required]
    public string State { get; set; } = string.Empty;
}

public sealed class RelayDiscordAuthorizeResult
{
    public string Url { get; set; } = string.Empty;
}

public sealed class RelayDiscordClaimBody
{
    [Required]
    public string Claim { get; set; } = string.Empty;

    [Required]
    public string State { get; set; } = string.Empty;

    public bool Keep { get; set; }
}

public sealed class RelayDiscordClaimResponse
{
    public string Purpose { get; set; } = string.Empty;

    public string? UserId { get; set; }

    public string? Username { get; set; }

    public string? GuildId { get; set; }
}

public static class RelayDiscordProblemCodes
{
    public const string Invalid = "relay_discord_invalid";
    public const string NotOffered = "relay_discord_not_offered";
    public const string PlanEnded = "relay_discord_plan_ended";
    public const string LimitReached = "relay_discord_limit_reached";
    public const string InvalidClaim = "relay_discord_invalid_claim";
    public const string Forbidden = "relay_discord_forbidden";
}
