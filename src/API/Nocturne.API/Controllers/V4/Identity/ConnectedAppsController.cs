using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using OpenApi.Remote.Attributes;
using Nocturne.Core.Contracts.ClientDevices;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Controllers.V4.Identity;

/// <summary>
/// The OAuth apps the signed-in account has connected. A caller can list these apps and revoke an
/// app's access.
/// </summary>
/// <remarks>
/// Filters to <c>grant_type = 'app'</c> so direct and follower grants are managed elsewhere.
/// </remarks>
/// <seealso cref="IOAuthGrantService"/>
/// <seealso cref="IOAuthTokenService"/>
[ApiController]
[Tags("Identity")]
[Route("api/v4/account/connected-apps")]
[Authorize]
[Produces("application/json")]
public class ConnectedAppsController : ControllerBase
{
    private readonly IOAuthGrantService _grantService;
    private readonly IOAuthTokenService _tokenService;
    private readonly IClientDeviceService _deviceService;
    private readonly ILogger<ConnectedAppsController> _logger;

    /// <summary>
    /// Creates a new instance of ConnectedAppsController.
    /// </summary>
    public ConnectedAppsController(
        IOAuthGrantService grantService,
        IOAuthTokenService tokenService,
        IClientDeviceService deviceService,
        ILogger<ConnectedAppsController> logger)
    {
        _grantService = grantService;
        _tokenService = tokenService;
        _deviceService = deviceService;
        _logger = logger;
    }

    /// <summary>
    /// List all connected apps (OAuth app grants) for the authenticated user
    /// on the current tenant.
    /// </summary>
    /// <inheritdoc cref="IOAuthGrantService.GetGrantsForSubjectAsync"/>
    [HttpGet]
    [RemoteQuery]
    [ProducesResponseType(typeof(List<ConnectedAppDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<ConnectedAppDto>>> List(CancellationToken ct)
    {
        var subjectId = HttpContext.GetSubjectId();
        if (subjectId is null)
        {
            return Unauthorized();
        }

        var grants = await _grantService.GetGrantsForSubjectAsync(subjectId.Value, ct);

        var apps = grants
            .Where(g => g.GrantType == OAuthGrantTypes.App && !g.IsRevoked)
            .OrderByDescending(g => g.LastUsedAt ?? g.CreatedAt)
            .ToList();

        var deviceCounts = await _deviceService.GetDeviceCountsByGrantAsync(
            apps.Select(g => g.Id).ToList(), ct);

        var result = apps
            .Select(g => new ConnectedAppDto
            {
                GrantId = g.Id,
                ClientId = g.ClientId,
                ClientName = g.ClientDisplayName,
                ClientUri = g.ClientUri,
                LogoUri = g.LogoUri,
                Identity = g.ClientIdentity,
                Scopes = Scope.ForDisplay(g.Scopes, g.GrantType),
                Label = g.Label,
                CreatedAt = g.CreatedAt,
                LastUsedAt = g.LastUsedAt,
                DeviceCount = deviceCounts.GetValueOrDefault(g.Id),
            })
            .ToList();

        return Ok(result);
    }

    /// <summary>
    /// Revoke a connected app. Soft-deletes the grant and invalidates all associated refresh
    /// tokens. Previously-issued access tokens carry the grant id and are rejected on their next
    /// request, so no residual access survives the revocation. Access tokens minted before the
    /// grant id was added to them are not covered and remain usable until they expire.
    /// </summary>
    /// <remarks>Who may revoke which grant: <see cref="IOAuthGrantService.RevokeOwnAppGrantAsync"/>.</remarks>
    [HttpDelete("{grantId}")]
    [RequireInteractiveSession]
    [RemoteCommand(Invalidates = ["List", "Services_GetConnections"])]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> Revoke(Guid grantId, CancellationToken ct)
    {
        var subjectId = HttpContext.GetSubjectId();
        if (subjectId is null)
        {
            return Unauthorized();
        }

        var grant = await _grantService.RevokeOwnAppGrantAsync(grantId, subjectId.Value, ct);
        if (grant is null)
        {
            return NotFound();
        }

        _logger.LogInformation(
            "Connected app revoked: grant_id={GrantId} subject_id={SubjectId} client_id={ClientId}",
            grantId, subjectId, grant.ClientId);

        return NoContent();
    }
}

/// <summary>
/// Connected app DTO returned by GET /api/v4/account/connected-apps.
/// </summary>
public class ConnectedAppDto
{
    [JsonPropertyName("grantId")]
    public Guid GrantId { get; set; }

    [JsonPropertyName("clientId")]
    public string ClientId { get; set; } = "";

    [JsonPropertyName("clientName")]
    public string? ClientName { get; set; }

    [JsonPropertyName("clientUri")]
    public string? ClientUri { get; set; }

    [JsonPropertyName("logoUri")]
    public string? LogoUri { get; set; }

    /// <inheritdoc cref="OAuthGrantInfo.ClientIdentity"/>
    [JsonPropertyName("identity")]
    public OAuthClientIdentity Identity { get; set; }

    [JsonPropertyName("scopes")]
    public List<string> Scopes { get; set; } = [];

    [JsonPropertyName("label")]
    public string? Label { get; set; }

    [JsonPropertyName("createdAt")]
    public DateTime CreatedAt { get; set; }

    [JsonPropertyName("lastUsedAt")]
    public DateTime? LastUsedAt { get; set; }

    /// <summary>Devices currently paired under this grant; revoked with it.</summary>
    [JsonPropertyName("deviceCount")]
    public int DeviceCount { get; set; }
}
