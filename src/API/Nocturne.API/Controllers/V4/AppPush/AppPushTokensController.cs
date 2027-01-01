using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Models;
using Nocturne.API.Services.AppPush;
using Nocturne.Core.Contracts.AppPush;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.AppPush;

/// <summary>
/// The push tokens of phone apps. An app registers the token Apple gave a part of it, such as its widgets, so that the
/// server can ask Apple to refresh that part, or to show the newest reading in a Live Activity. An app reaches only the
/// tokens of its own grant.
/// </summary>
/// <remarks>
/// A push holds no more than <c>glucose.read</c> gives, so that is enough to register a token. A push for widgets carries
/// no reading. One for a Live Activity does, and only while the person has it turned on
/// (<see cref="AppPushTokenKinds.LiveActivityUpdate"/>).
/// </remarks>
/// <seealso cref="AppPushTokens"/>
[ApiController]
[Tags("Identity")]
[Route("api/v4/app-push-tokens")]
[Authorize]
[RequireConnectedApp]
[DenyDemoSubject]
[ErrorEnvelope]
[Produces("application/json")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class AppPushTokensController(AppPushTokens rules, IAppPushTokenRepository tokens) : ControllerBase
{
    /// <summary>The <see cref="ProblemCodeExtensions.CodeExtension"/> of the refusal of an app the operator did not allow.</summary>
    public const string AppNotAllowedCode = "app_not_allowed";

    /// <summary>The <see cref="ProblemCodeExtensions.CodeExtension"/> of the refusal of one token too many.</summary>
    public const string LimitReachedCode = "too_many_tokens";

    /// <summary>The tokens this app registered, the last registered first. None shows the token itself.</summary>
    [HttpGet]
    [RequireScope(Scope.GlucoseRead)]
    [ProducesResponseType(typeof(IReadOnlyList<AppPushTokenRecord>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<AppPushTokenRecord>>> GetAppPushTokens(CancellationToken ct) =>
        Ok(await tokens.GetAsync(Owner(), ct));

    /// <summary>
    /// Register a token, or register it again. An app does so each time it starts, and when Apple gives a new token. A
    /// token that this site holds for another install, app or person moves to this one. The answer says whether the
    /// server sends pushes.
    /// </summary>
    /// <remarks>
    /// 400 with <c>app_not_allowed</c> when the operator did not allow the app. 409 with <c>too_many_tokens</c> when the
    /// app holds the most tokens of the kind it may: remove one that is no longer used. A sign-out of the app on one phone
    /// removes its tokens on every phone, so each has to register again. 401 when the access token is older than a sign-out
    /// of the app on any phone: refresh it, and register again. A token that is not registered again for 60 days
    /// is removed.
    /// <para>
    /// For a Live Activity: the app starts the first activity and registers its token, and the token that starts a new one.
    /// The server starts the next activity before Apple ends this one, and the app then registers the token of the new one
    /// and ends the old one. When the person turns the Live Activity off, the app waits for its registrations to end and
    /// calls <c>DELETE live-activity/{installId}</c>.
    /// </para>
    /// <para>
    /// When the person swipes the activity away, the server starts none until the app registers a Live Activity token
    /// again. So each time the person opens the app, it registers its start token, also one that did not change, and the
    /// token of the activity that it then starts. In the background it registers only the token of an activity that runs.
    /// While no activity runs, the server starts one itself 30 minutes after such a registration at the earliest. It takes an
    /// activity as swiped away by its age, so <c>activityStartedMills</c> has to be right.
    /// </para>
    /// </remarks>
    [HttpPost]
    [RequireScope(Scope.GlucoseRead)]
    [ProducesResponseType(typeof(AppPushTokenRegistration), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public Task<ActionResult<AppPushTokenRegistration>> RegisterAppPushToken(
        [FromBody] AppPushTokenRequest request, CancellationToken ct) =>
        RegisterAsync(request, replaces: null, ct);

    /// <summary>Replace a token this app registered with the new one Apple gave for it. The kind stays the same.</summary>
    [HttpPut("{id:guid}")]
    [RequireScope(Scope.GlucoseRead)]
    [ProducesResponseType(typeof(AppPushTokenRegistration), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public Task<ActionResult<AppPushTokenRegistration>> UpdateAppPushToken(
        Guid id, [FromBody] AppPushTokenRequest request, CancellationToken ct) =>
        RegisterAsync(request, id, ct);

    /// <summary>Remove a token this app registered.</summary>
    [HttpDelete("{id:guid}")]
    [RequireScope(Scope.GlucoseRead)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> RemoveAppPushToken(Guid id, CancellationToken ct) =>
        await tokens.RemoveAsync(Owner(), id, ct) ? NoContent() : NotFound();

    /// <summary>
    /// Turn the Live Activity of an install off: removes both of its tokens. The server sends it no reading after this,
    /// until the app registers a token again. An install without one gets the same answer. It also works for a person who
    /// may not read glucose at the moment, since the readings would go on when they may again.
    /// </summary>
    [HttpDelete("live-activity/{installId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult> TurnOffLiveActivity(string installId, CancellationToken ct)
    {
        await tokens.RemoveLiveActivityAsync(Owner(), installId, ct);
        return NoContent();
    }

    private async Task<ActionResult<AppPushTokenRegistration>> RegisterAsync(
        AppPushTokenRequest request, Guid? replaces, CancellationToken ct)
    {
        var write = new AppPushTokenWrite
        {
            Kind = request.Kind,
            InstallId = request.InstallId,
            Token = request.Token,
            Environment = request.Environment,
            AppId = request.AppId,
            ActivityStartedAt = request.ActivityStartedMills?.ToUtcDateTime(),
        };
        if (await rules.RegisterAsync(Owner(), SignIn(), write, replaces, ct) is not var (outcome, token))
            return this.ProblemWithCode(
                AppNotAllowedCode, "This server accepts no push tokens from this app.", StatusCodes.Status400BadRequest);

        return outcome switch
        {
            AppPushTokenOutcome.Registered => Ok(new AppPushTokenRegistration
            {
                Registration = token!,
                CanSendPushes = rules.CanSend,
            }),
            AppPushTokenOutcome.NotFound => NotFound(),
            AppPushTokenOutcome.LimitReached => this.ProblemWithCode(
                LimitReachedCode,
                $"An app can register {AppPushTokens.MaxPerGrantAndKind} push tokens of one kind. Remove one that is no longer used.",
                StatusCodes.Status409Conflict),
            _ => Unauthorized(),
        };
    }

    private AppPushSignIn SignIn() => new(HttpContext.GetAuthContext()!.JwtId, HttpContext.GetAuthContext()!.IssuedAt!.Value);

    private AppPushOwner Owner() => new(HttpContext.GetSubjectId()!.Value, HttpContext.GetGrantId()!.Value);
}
