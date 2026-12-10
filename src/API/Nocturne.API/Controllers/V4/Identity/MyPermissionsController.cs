using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using OpenApi.Remote.Attributes;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Demo;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Demo;

namespace Nocturne.API.Controllers.V4.Identity;

/// <summary>
/// The effective access of the current request in the tenant it resolves to. A caller can read the
/// scopes its credential grants and whether it is limited to the last 24 hours of data. A public
/// share link can also read its own access.
/// </summary>
/// <remarks>
/// Permissions are populated by MemberScopeMiddleware from the user's roles
/// and direct permissions, intersected with their auth token scopes.
/// Gated by the default-deny fallback policy — a non-empty permission trie — rather than by
/// <c>[Authorize]</c>. A public share link ({token}.share.{baseDomain}) is deliberately
/// unauthenticated, yet AuthenticationMiddleware resolves its Public subject to
/// <see cref="Nocturne.Core.Models.Authorization.Scope.PublicShareScopes"/> and publishes both
/// the scopes and a trie on the request; the share view needs its granted categories to offer
/// only the surfaces it can load, and <c>[Authorize]</c> 401s it. The answer is the caller's own
/// resolved grant, so it discloses nothing a request of theirs would not. A caller with no grant
/// has no trie and is refused by the fallback.
/// </remarks>
[ApiController]
[Tags("Identity")]
[Route("api/v4/me/permissions")]
[Produces("application/json")]
public class MyPermissionsController : ControllerBase
{
    private readonly ICategoryReadContext _categoryReadContext;

    /// <summary>
    /// Initializes a new instance of <see cref="MyPermissionsController"/>.
    /// </summary>
    /// <param name="categoryReadContext">Says whether the request is history-clamped.</param>
    public MyPermissionsController(ICategoryReadContext categoryReadContext)
    {
        _categoryReadContext = categoryReadContext;
    }

    /// <summary>
    /// Get the caller's effective granted scopes and history window for the current tenant.
    /// </summary>
    /// <returns>
    /// The caller's granted scopes, whether it may read only the last 24 hours, and whether the
    /// demo-subject gate refuses it.
    /// </returns>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(MyPermissionsResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<MyPermissionsResponse>> GetMyPermissions()
    {
        return Ok(await BuildAsync(HttpContext, _categoryReadContext));
    }

    /// <summary>
    /// The caller's grant, or null when the default-deny fallback would refuse this endpoint
    /// (no non-empty permission trie). <see cref="Nocturne.API.Controllers.Authentication.OidcController.GetSession"/> carries it so a
    /// session check needs no second round-trip to learn it.
    /// </summary>
    internal static async Task<MyPermissionsResponse?> TryBuildAsync(HttpContext httpContext)
    {
        if (httpContext.GetPermissionTrie() is not { IsEmpty: false })
            return null;

        return await BuildAsync(
            httpContext,
            httpContext.RequestServices.GetRequiredService<ICategoryReadContext>());
    }

    private static async Task<MyPermissionsResponse> BuildAsync(
        HttpContext httpContext,
        ICategoryReadContext categoryReadContext)
    {
        var refused = await DenyDemoSubjectAttribute.RefusesAsync(httpContext);
        return new()
        {
            Scopes = httpContext.GetGrantedScopes().ToList(),
            LimitTo24Hours = categoryReadContext.IsHistoryClamped,
            HomeServer = await HomeServerOfAsync(httpContext),
            RefusedAsDemoSubject = refused,
            RefusedStaffWritesAsDemoSubject = refused && !await DenyDemoSubjectAttribute.AdmitsStaffWriteAsync(httpContext),
            DemoPersona = await DemoPersonaOfAsync(httpContext, refused),
        };
    }

    /// <summary>The home server of a remote person's session; null for every other caller.</summary>
    private static async Task<string?> HomeServerOfAsync(HttpContext httpContext)
    {
        if (httpContext.GetAuthContext() is not { AuthType: AuthType.RemoteSession, SubjectId: { } subjectId })
            return null;

        var homes = await httpContext.RequestServices.GetRequiredService<IRemoteAccountRepository>()
            .GetHomesAsync([subjectId], httpContext.RequestAborted);
        // Empty when the account names no home server, so the session still reads as a remote person's.
        return homes.GetValueOrDefault(subjectId)?.HomeServer ?? string.Empty;
    }

    private static async Task<string?> DemoPersonaOfAsync(HttpContext httpContext, bool refusedAsDemoSubject)
    {
        if (!refusedAsDemoSubject || httpContext.GetAuthContext() is not { EffectiveSubjectId: { } subjectId })
            return null;

        var demo = httpContext.RequestServices.GetRequiredService<IDemoPersonaReader>();
        return await demo.IsClinicPersonaAsync(subjectId, httpContext.RequestAborted) ? DemoClinic.SessionPersona : null;
    }
}

/// <summary>
/// What the caller may read on the current tenant.
/// </summary>
public class MyPermissionsResponse
{
    /// <summary>The granted scope strings.</summary>
    public List<string> Scopes { get; set; } = [];

    /// <summary>
    /// True when the caller may read only the last 24 hours of time-series data, whether a share
    /// without full history or a clamped member or credential.
    /// </summary>
    public bool LimitTo24Hours { get; set; }

    /// <summary>
    /// True when the caller is the demo tenant's shared visitor account, which every
    /// <see cref="DenyDemoSubjectAttribute"/> endpoint refuses whatever <see cref="Scopes"/> grants.
    /// </summary>
    public bool RefusedAsDemoSubject { get; set; }

    /// <summary>
    /// True when the caller is a demo subject the gate also refuses the <see cref="DemoSubjectOpening.StaffWrite"/>
    /// writes: their saved views.
    /// </summary>
    public bool RefusedStaffWritesAsDemoSubject { get; set; }

    /// <summary>
    /// The address of the caller's home server when the caller is a person from another server, whose
    /// session every <see cref="RequireInteractiveSessionAttribute"/> endpoint refuses but the one
    /// <see cref="OpenToRemoteSessionAttribute"/> names, and who cannot make or join a site here
    /// (<see cref="DenyRemoteSessionAttribute"/>). Null for any other caller.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HomeServer { get; set; }

    /// <summary>
    /// The demo persona the caller was signed in as, a <see cref="DemoClinic.SessionPersona"/> value, or null for any other
    /// caller, the demo's personal member included.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DemoPersona { get; set; }
}
