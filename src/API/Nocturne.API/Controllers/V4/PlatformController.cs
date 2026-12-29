using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Nocturne.API.Authorization;
using OpenApi.Remote.Attributes;
using Nocturne.API.Configuration;
using Nocturne.API.Controllers.V4.Base;
using Nocturne.API.Multitenancy;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.API.Extensions;

namespace Nocturne.API.Controllers.V4;

/// <summary>
/// Cross-tenant endpoints on the apex domain. Signed-in users list their tenants and read the
/// multitenancy transition status. They can create a tenant when the operator allows self-service
/// creation.
/// </summary>
/// <remarks>
/// These operate without a resolved tenant context. Tenant creation requires
/// <see cref="OperatorConfiguration.AllowSelfServiceCreation"/> to be enabled.
/// </remarks>
[ApiController]
[Tags("Platform")]
[Route("api/v4/platform")]
[Produces("application/json")]
[Authorize]
public class PlatformController : ControllerBase
{
    private readonly ITenantService _tenantService;
    private readonly OperatorConfiguration _config;
    private readonly BaseDomainOptions _baseDomainOptions;

    public PlatformController(
        ITenantService tenantService,
        IOptions<OperatorConfiguration> config,
        IOptions<BaseDomainOptions> baseDomainOptions)
    {
        _tenantService = tenantService;
        _config = config.Value;
        _baseDomainOptions = baseDomainOptions.Value;
    }

    /// <summary>
    /// Returns all tenants the authenticated subject is a member of. A credential issued for one tenant lists only that one.
    /// </summary>
    [HttpGet("tenants")]
    [ProducesResponseType(typeof(List<TenantDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetTenants(CancellationToken ct)
    {
        var authContext = HttpContext.GetAuthContext();
        if (authContext?.SubjectId == null)
            return Unauthorized();

        var tenants = await _tenantService.GetTenantsForSubjectAsync(authContext.SubjectId.Value, ct);
        return Ok(SessionCredentials.IsSession(authContext.AuthType)
            ? tenants
            : tenants.Where(t => t.Id == authContext.TenantId).ToList());
    }

    /// <summary>
    /// Creates a new tenant with the authenticated subject as owner.
    /// Requires OperatorConfiguration.AllowSelfServiceCreation to be enabled.
    /// </summary>
    [HttpPost("tenants")]
    [DenyDemoSubject]
    [RemoteCommand]
    [ProducesResponseType(typeof(TenantCreatedDto), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> CreateTenant(
        [FromBody] CreatePlatformTenantRequest request, CancellationToken ct)
    {
        if (!_config.AllowSelfServiceCreation)
            return Forbid();

        var authContext = HttpContext.GetAuthContext();
        if (authContext?.SubjectId == null)
            return Unauthorized();

        if (await HttpContext.IsCallerSubjectInactiveAsync(ct))
            return Challenge();

        if (string.IsNullOrWhiteSpace(request.Slug) || string.IsNullOrWhiteSpace(request.DisplayName))
            return this.BadRequestProblem("Slug and display name are required");

        var validation = await _tenantService.ValidateSlugAsync(request.Slug, ct);
        if (!validation.IsValid)
            return this.BadRequestProblem(validation.Message);

        var tenant = await _tenantService.CreateAsync(
            request.Slug, request.DisplayName, authContext.SubjectId.Value, ct: ct);

        return Created($"/api/v4/platform/tenants", tenant);
    }

    /// <summary>
    /// Returns the current multitenancy configuration status.
    /// Used by the frontend to display subdomain URLs and transition notices.
    /// </summary>
    [HttpGet("transition-status")]
    [RemoteQuery]
    [ProducesResponseType(typeof(TransitionStatusDto), StatusCodes.Status200OK)]
    public IActionResult GetTransitionStatus()
    {
        return Ok(new TransitionStatusDto(
            MultitenancyEnabled: true,
            BaseDomain: _baseDomainOptions.BaseDomain,
            Message: "Apps connect via subdomain URLs."));
    }
}

public record CreatePlatformTenantRequest(string Slug, string DisplayName);

public record TransitionStatusDto(
    bool MultitenancyEnabled,
    string? BaseDomain,
    string? Message);
