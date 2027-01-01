using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Controllers.V4.PlatformAdmin;

/// <summary>
/// Short-lived access that lets a platform admin enter a tenant they are not a member of. Call the
/// grant route with a tenant slug to be redirected into that tenant.
/// </summary>
/// <remarks>
/// <para>
/// The grant is a JWT carrying a <c>platform_access</c> marker, stored in a dedicated
/// <c>.basedomain</c> cookie and consumed by <see cref="Middleware.Handlers.PlatformAccessCookieHandler"/>
/// on the target subdomain.
/// </para>
/// <para>
/// The endpoint is anonymous so it can bounce an unauthenticated operator through OIDC login and
/// back. It authorizes via the operator's existing nocturne session (the <c>platform_admin</c>
/// flag): a session is required, and it must be a platform admin. The grant — and therefore all
/// resulting audit attribution — is minted for the operator's real subject.
/// </para>
/// <para>
/// Reached at the apex (the operator is not yet on any tenant subdomain); the target tenant is
/// taken from the <c>tenant</c> (slug) query parameter, not from subdomain resolution. The path is
/// registered as tenantless-allowed in <see cref="TenantResolutionMiddleware"/>.
/// </para>
/// <para>
/// Like <c>GET /api/auth/oidc/login</c>, this is a GET navigation endpoint and is therefore exposed
/// to login-CSRF (a third party could force a platform admin's browser to mint a grant). The blast
/// radius is bounded: the grant cookie is HttpOnly and lives only in the victim's own browser, the
/// victim must already be a platform admin, the only effect is being navigated into a tenant, and
/// the mint is recorded in the auth audit log under the operator's real subject. Accepted as a
/// residual risk consistent with the existing OIDC-login endpoint shape.
/// </para>
/// </remarks>
[ApiController]
[Tags("PlatformAdmin")]
[Route("api/auth/platform-access")]
[AllowAnonymous]
public class PlatformAccessController(
    ITenantRepository tenants,
    IJwtService jwtService,
    IAuthAuditService authAudit,
    IOptions<OidcOptions> oidcOptions,
    IOptions<BaseDomainOptions> baseDomainOptions,
    ILogger<PlatformAccessController> logger) : ControllerBase
{
    /// <summary>Lifetime of a platform-access grant. A time-boxed "visit", not a standing credential.</summary>
    private static readonly TimeSpan GrantLifetime = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Mint a platform-access grant for the given tenant slug and redirect the operator into the
    /// tenant. Bounces through OIDC login if there is no session yet or its session has ended; 403s
    /// if the session is not a platform admin. The grant ends with the session it is minted for.
    /// </summary>
    /// <param name="tenant">Target tenant slug.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpGet]
    public async Task<IActionResult> Access([FromQuery] string? tenant, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tenant))
            return this.BadRequestProblem("No tenant slug was given.");

        var auth = HttpContext.GetAuthContext();

        if (auth is not { IsAuthenticated: true, SubjectId: not null })
            return SignInFirst(tenant);

        // A grant asks for no other grant: the operator gives the visit up and is asked again by their own
        // session, on the apex where the grant does not answer for them.
        if (auth.AuthType == AuthType.PlatformAccess)
        {
            Response.DeletePlatformAccessCookie(oidcOptions.Value);
            return Redirect(baseDomainOptions.Value.PublicOrigin + AccessPath(tenant));
        }

        if (!auth.IsPlatformAdmin)
        {
            await authAudit.LogAsync(AuthAuditEventType.PlatformAdminTenantAccess, auth.SubjectId, success: false,
                ipAddress: HttpContext.GetClientAddress(), userAgent: GetUserAgent(),
                errorMessage: "not_platform_admin",
                detailsJson: JsonSerializer.Serialize(new { slug = tenant }));
            logger.LogWarning("Subject {SubjectId} attempted platform access to '{Slug}' without platform_admin",
                auth.SubjectId, LogText.Sanitize(tenant));
            return Problem(detail: "Platform access requires a platform administrator session.", statusCode: StatusCodes.Status403Forbidden, title: "Forbidden");
        }

        if (!SessionCredentials.IsSession(auth.AuthType) || await HttpContext.IsCallerSubjectInactiveAsync(ct))
            return SignInFirst(tenant);

        // The tenants table is not RLS-scoped, so this resolves any tenant by slug.
        var target = await tenants.FindBySlugAsync(tenant, ct);

        if (target is null)
            return Problem(detail: $"No tenant is registered under the slug '{LogText.Quote(tenant)}'.", statusCode: StatusCodes.Status404NotFound, title: "Not Found");

        if (!target.IsActive)
            return Problem(detail: $"Tenant '{LogText.Quote(tenant)}' is deactivated.", statusCode: StatusCodes.Status403Forbidden, title: "Forbidden");

        // Mint a tenant-pinned, platform-access-marked grant for the operator's real subject.
        var subject = new SubjectInfo
        {
            Id = auth.SubjectId.Value,
            Name = auth.SubjectName ?? string.Empty,
            Email = auth.Email,
        };
        var grant = jwtService.GenerateAccessToken(
            subject,
            permissions: ["*"],
            roles: [],
            scopes: [],
            clientId: null,
            limitTo24Hours: false,
            tenantId: target.Id,
            lifetime: GrantLifetime,
            platformAccess: true,
            sessionId: auth.SessionId);

        var cookie = oidcOptions.Value.Cookie;
        Response.Cookies.Append(cookie.PlatformAccessName, grant, new CookieOptions
        {
            HttpOnly = true,
            Secure = cookie.Secure,
            SameSite = SessionCookieExtensions.MapSameSiteMode(cookie.SameSite),
            Path = cookie.Path,
            Domain = cookie.Domain,
            IsEssential = true,
            Expires = DateTimeOffset.UtcNow.Add(GrantLifetime),
        });

        await authAudit.LogAsync(AuthAuditEventType.PlatformAdminTenantAccess, auth.SubjectId, success: true,
            ipAddress: HttpContext.GetClientAddress(), userAgent: GetUserAgent(),
            detailsJson: JsonSerializer.Serialize(new { slug = target.Slug }),
            tenantId: target.Id);

        logger.LogInformation(
            "Platform-admin {SubjectId} was granted access to tenant {TenantId} ({Slug})",
            auth.SubjectId, target.Id, target.Slug);

        return Redirect($"{baseDomainOptions.Value.TenantOrigin(target.Slug)}/");
    }

    private string? GetUserAgent() => Request.Headers.UserAgent.FirstOrDefault();

    /// <summary>
    /// Sends the operator through nocturne OIDC login, returning here. The answer to a caller with no
    /// session, and to one whose session has ended.
    /// </summary>
    private RedirectResult SignInFirst(string tenant) =>
        Redirect($"/api/auth/oidc/login?returnUrl={Uri.EscapeDataString(AccessPath(tenant))}");

    private static string AccessPath(string tenant) => $"/api/auth/platform-access?tenant={Uri.EscapeDataString(tenant)}";
}
