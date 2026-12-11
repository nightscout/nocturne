using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Nocturne.API.Authorization;
using Nocturne.API.Extensions;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Hubs;

/// <summary>
/// Subject-scoped SignalR hub for the cross-tenant caregiver overview: one connection receives
/// an <c>overviewUpdate</c> ping for every glucose-readable tenant of the authorized subject.
///
/// Unlike <see cref="TenantAwareHub"/> descendants this hub has no tenant at handshake — it is
/// reached from the apex (tenantless) and derives its group set from the subject's memberships
/// in <see cref="Authorize"/>, joining <c>{tenantId}:overview</c> per qualifying tenant. The
/// group set is server-derived and never client-supplied.
///
/// Group membership is lost on reconnect; clients must re-invoke <see cref="Authorize"/> after
/// every (re)connection.
///
/// Group membership persists for the connection lifetime: a membership revoked mid-connection
/// keeps receiving <c>overviewUpdate</c> pings (the payload carries only the tenant id; the
/// overview refetch re-checks authorization) until the connection ends.
///
/// <c>overviewUpdate</c> fires on every data-update broadcast (treatments, devicestatus, etc.),
/// not only glucose entries; consumers should debounce refetches.
/// </summary>
// The connection authenticates on the upgrade request and is admitted in Authorize, so the HTTP
// fallback authorization policy must not gate the handshake.
[AllowAnonymous]
public class OverviewHub : Hub
{
    /// <summary>Group name suffix; full group is <c>{tenantId}:overview</c>.</summary>
    public const string GroupName = "overview";

    private readonly ILogger<OverviewHub> _logger;
    private readonly ITenantOverviewService _overviewService;

    public OverviewHub(ILogger<OverviewHub> logger, ITenantOverviewService overviewService)
    {
        _logger = logger;
        _overviewService = overviewService;
    }

    /// <summary>
    /// Admits the upgrade request's credential under <see cref="OverviewCredential"/>, the rule the
    /// overview's HTTP reads apply, and joins the <c>{tenantId}:overview</c> group of every tenant
    /// the subject may read glucose for (<see cref="ITenantOverviewService.GetGlucoseReadTenantsAsync"/>).
    /// An empty tenant list is a valid success.
    /// </summary>
    [HubAuthenticationMethod]
    [HubTenantGroup]
    public async Task<OverviewAuthorizeResponse> Authorize(OverviewAuthorizeRequest request)
    {
        try
        {
            var authContext = Context.GetHttpContext()?.Items[AuthContextKeys.AuthContext] as AuthContext;

            if (authContext is not { IsAuthenticated: true, SubjectId: { } subjectId })
                return OverviewAuthorizeResponse.Failed("Not authenticated.");

            if (!OverviewCredential.Admits(authContext))
            {
                return OverviewAuthorizeResponse.Failed(
                    "This credential is bound to a single tenant; the overview hub requires a subject-scoped credential.");
            }

            var tenants = await _overviewService.GetGlucoseReadTenantsAsync(subjectId, Context.ConnectionAborted);

            var tenantIds = new List<Guid>(tenants.Count);
            foreach (var (tenant, _, _, _) in tenants)
            {
                await Groups.AddToGroupAsync(
                    Context.ConnectionId,
                    TenantAwareHub.FormatTenantGroup(tenant.Id.ToString(), GroupName));
                tenantIds.Add(tenant.Id);
            }

            HubAuthorizationState.GrantOverview(
                Context, new OverviewGrant(subjectId, authContext.AuthType, tenantIds, authContext.SessionId));

            _logger.LogInformation(
                "Client {ConnectionId} authorized for overview of {TenantCount} tenants",
                Context.ConnectionId, tenantIds.Count);

            return new OverviewAuthorizeResponse { Success = true, TenantIds = tenantIds };
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            _logger.LogError(
                ex, "Error during overview authorization for client {ConnectionId}",
                Context.ConnectionId);
            return OverviewAuthorizeResponse.Failed("Authorization failed.");
        }
    }
}

/// <summary>
/// The argument a client passes to <see cref="OverviewHub.Authorize"/>. It carries nothing: the hub
/// admits the credential of the connection request only.
/// </summary>
public class OverviewAuthorizeRequest;

/// <summary>Result of <see cref="OverviewHub.Authorize"/>.</summary>
public class OverviewAuthorizeResponse
{
    public bool Success { get; set; }

    /// <summary>The tenant ids the connection is now subscribed to.</summary>
    public List<Guid> TenantIds { get; set; } = new();

    public string? Error { get; set; }

    public static OverviewAuthorizeResponse Failed(string error) =>
        new() { Success = false, Error = error };
}
