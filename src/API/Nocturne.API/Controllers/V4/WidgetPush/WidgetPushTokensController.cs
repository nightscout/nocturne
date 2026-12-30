using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Models;
using Nocturne.API.Services.WidgetPush;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.WidgetPush;

/// <summary>
/// The push tokens of a phone app's widgets. An app registers the token Apple gave a widget, so that the server can ask
/// Apple to refresh it. An app reaches only the tokens of its own grant.
/// </summary>
/// <remarks>
/// A push carries no reading, so <c>glucose.read</c> is enough to register a token: the widget then reads with the app's
/// own access.
/// </remarks>
/// <seealso cref="WidgetPushTokens"/>
[ApiController]
[Tags("Identity")]
[Route("api/v4/widget-push-tokens")]
[Authorize]
[RequireConnectedApp]
[RequireScope(Scope.GlucoseRead)]
[Produces("application/json")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class WidgetPushTokensController(WidgetPushTokens tokens) : ControllerBase
{
    /// <summary>The <see cref="ProblemCodeExtensions.CodeExtension"/> of the refusal of an app the operator did not allow.</summary>
    public const string AppNotAllowedCode = "app_not_allowed";

    /// <summary>The <see cref="ProblemCodeExtensions.CodeExtension"/> of the refusal of one token too many.</summary>
    public const string LimitReachedCode = "too_many_tokens";

    /// <summary>The tokens this app registered, the last registered first. None shows the token itself.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<WidgetPushTokenDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<WidgetPushTokenDto>>> GetWidgetPushTokens(CancellationToken ct) =>
        Ok(await tokens.GetAsync(Owner(), ct));

    /// <summary>
    /// Register a token, or register it again. An app does so each time it starts, and when Apple gives a new token. A
    /// token that this site holds for another install, app or person moves to this one. The answer says whether the
    /// server sends pushes.
    /// </summary>
    /// <remarks>
    /// 400 with <c>app_not_allowed</c> when the operator did not allow the app. 409 with <c>too_many_tokens</c> when the
    /// app holds the most tokens it may: remove one that is no longer used.
    /// </remarks>
    [HttpPost]
    [ProducesResponseType(typeof(WidgetPushTokenRegistration), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public Task<ActionResult<WidgetPushTokenRegistration>> RegisterWidgetPushToken(
        [FromBody] WidgetPushTokenRequest request, CancellationToken ct) =>
        RegisterAsync(request, replaces: null, ct);

    /// <summary>Replace a token this app registered with the new one Apple gave for it.</summary>
    [HttpPut("{id:guid}")]
    [ProducesResponseType(typeof(WidgetPushTokenRegistration), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<ActionResult<WidgetPushTokenRegistration>> UpdateWidgetPushToken(
        Guid id, [FromBody] WidgetPushTokenRequest request, CancellationToken ct) =>
        RegisterAsync(request, id, ct);

    /// <summary>Remove a token this app registered.</summary>
    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> RemoveWidgetPushToken(Guid id, CancellationToken ct) =>
        await tokens.RemoveAsync(Owner(), id, ct) ? NoContent() : NotFound();

    private async Task<ActionResult<WidgetPushTokenRegistration>> RegisterAsync(
        WidgetPushTokenRequest request, Guid? replaces, CancellationToken ct)
    {
        var (outcome, token) = await tokens.RegisterAsync(Owner(), request, replaces, ct);
        return outcome switch
        {
            WidgetPushTokenOutcome.Registered => Ok(new WidgetPushTokenRegistration
            {
                Registration = token!,
                CanSendPushes = WidgetPushTokens.CanSend,
            }),
            WidgetPushTokenOutcome.NotFound => NotFound(),
            WidgetPushTokenOutcome.AppNotAllowed => this.ProblemWithCode(
                AppNotAllowedCode, "This server accepts no widget push tokens from this app.", StatusCodes.Status400BadRequest),
            WidgetPushTokenOutcome.LimitReached => this.ProblemWithCode(
                LimitReachedCode,
                $"An app can register {WidgetPushTokens.MaxTokensPerGrant} widget push tokens. Remove one that is no longer used.",
                StatusCodes.Status409Conflict),
            _ => Unauthorized(),
        };
    }

    private WidgetPushOwner Owner() => new(HttpContext.GetSubjectId()!.Value, HttpContext.GetGrantId()!.Value);
}
