using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Nocturne.API.Multitenancy;
using Xunit;

namespace Nocturne.API.Tests.Multitenancy;

/// <summary>
/// The tenantless dashboard host (apex, or a reserved dashboard slug) resolves no tenant, so every
/// request it makes 404s unless the path is tenantless-allowed. These pin the paths that host
/// actually calls, and the tenant-scoped ones that must keep 404ing there.
/// </summary>
[Trait("Category", "Unit")]
public sealed class TenantlessDashboardPathsTests
{
    [Theory]
    // Called on every page load; without it the dashboard 404s before rendering.
    [InlineData("/api/auth/oidc/session")]
    // Sign-out from the dashboard.
    [InlineData("/api/auth/oidc/logout")]
    // Driven by the client's expiry timer; a 404 here signs the shell out of a live session.
    [InlineData("/api/auth/oidc/refresh")]
    // Drives the dashboard tiles.
    [InlineData("/api/v4/me/tenants/overview")]
    // Drives the review lens of the same page.
    [InlineData("/api/v4/me/tenants/overview/review")]
    // Drives the group tabs of the list.
    [InlineData("/api/v4/me/tenants/overview/groups")]
    // Drives the panel beside the list.
    [InlineData("/api/v4/me/tenants/overview/person")]
    // Drives the glucose by hour of the same panel.
    [InlineData("/api/v4/me/tenants/overview/person/review")]
    // Names the tenants whose live changes the same page hears about.
    [InlineData("/api/v4/me/overview-admission")]
    // Drives the navigation and tenant switcher.
    [InlineData("/api/v4/me/tenants")]
    // Reports the caller's own global subject-role scopes; nothing tenant-derived.
    [InlineData("/api/v4/me/permissions")]
    // The login page's provider buttons — the only sign-in affordance on a tenantless host.
    [InlineData("/api/auth/oidc/providers")]
    [InlineData("/api/v4/user/preferences")]
    // The caller's own sign-in factors and linked identities, all keyed on SubjectId.
    [InlineData("/api/auth/passkey/credentials")]
    [InlineData("/api/auth/passkey/register/options")]
    [InlineData("/api/auth/passkey/register/complete")]
    [InlineData("/api/auth/passkey/recovery/status")]
    [InlineData("/api/auth/passkey/recovery/regenerate")]
    [InlineData("/api/auth/totp")]
    [InlineData("/api/auth/totp/setup")]
    [InlineData("/api/auth/totp/verify-setup")]
    [InlineData("/api/auth/oidc/link/identities")]
    [InlineData("/api/auth/oidc/link")]
    [InlineData("/api/auth/oidc/link/callback")]
    [InlineData("/api/v4/me/avatar")]
    public void The_tenantless_dashboard_paths_are_allowed(string path)
    {
        TenantResolutionMiddleware.IsTenantlessAllowed(path).Should().BeTrue();
    }

    [Theory]
    // Tenant-scoped reads must not become reachable without a tenant.
    [InlineData("/api/v4/entries")]
    [InlineData("/api/v4/treatments")]
    [InlineData("/api/v4/chart-data/dashboard")]
    [InlineData("/api/v4/me/tenants/overview/extra")]
    [InlineData("/api/v4/me/permissions/grant")]
    // The tenant's display configuration, a different endpoint to the subject's preferences.
    [InlineData("/api/v4/ui-settings")]
    [InlineData("/api/v4/settings/glucose-processing")]
    public void Tenant_scoped_paths_stay_gated(string path)
    {
        TenantResolutionMiddleware.IsTenantlessAllowed(path).Should().BeFalse();
    }

    [Fact]
    public void The_passkey_sign_in_ceremonies_stay_gated()
    {
        foreach (var path in new[]
                 {
                     "/api/auth/passkey/login/options",
                     "/api/auth/passkey/login/complete",
                     "/api/auth/passkey/login/discoverable/options",
                 })
        {
            TenantResolutionMiddleware.IsTenantlessAllowed(path, HttpMethods.Post)
                .Should().BeFalse(path);
        }
    }

    /// <summary>
    /// The authenticator step follows a passkey, which a single-tenant apex serves as the sole
    /// tenant, and an identity provider, whose callback it serves without one. It is served as the
    /// sole tenant where there is one and tenantlessly where there is not;
    /// <c>TotpController.Login</c> reconciles the callback's binding with it.
    /// </summary>
    [Fact]
    public void The_authenticator_step_is_admitted_tenantlessly_and_as_the_sole_tenant()
    {
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/auth/totp/login", HttpMethods.Post)
            .Should().BeTrue();
        TenantResolutionMiddleware.IsSoleTenantAtApex("/api/auth/totp/login", HttpMethods.Post)
            .Should().BeTrue();
        TenantResolutionMiddleware.IsSoleTenantAtApex("/api/auth/oidc/callback", HttpMethods.Get)
            .Should().BeFalse();
    }

    [Fact]
    public void Revoking_an_authenticator_is_admitted_only_under_delete()
    {
        var totpCredential = "/api/auth/totp/0198f4a0-0000-7000-8000-000000000000";

        TenantResolutionMiddleware.IsTenantlessAllowed(totpCredential, HttpMethods.Delete)
            .Should().BeTrue();
        TenantResolutionMiddleware.IsTenantlessAllowed(totpCredential, HttpMethods.Post)
            .Should().BeFalse();
    }

    [Fact]
    public void Passkey_credentials_admit_the_id_route_and_nothing_outside_them()
    {
        TenantResolutionMiddleware
            .IsTenantlessAllowed("/api/auth/passkey/credentials/0198f4a0-0000-7000-8000-000000000000")
            .Should().BeTrue();
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/auth/passkey/recovery/verify")
            .Should().BeFalse();
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/auth/passkey/onboarding/complete")
            .Should().BeFalse();
    }

    [Theory]
    // A team belongs to no tenant, so every route of it is served on the apex and on any tenant host.
    [InlineData("/api/v4/me/teams", "GET")]
    [InlineData("/api/v4/me/teams", "POST")]
    [InlineData("/api/v4/me/teams/0195f0a0-0000-7000-8000-000000000001", "GET")]
    [InlineData("/api/v4/me/teams/0195f0a0-0000-7000-8000-000000000001", "DELETE")]
    [InlineData("/api/v4/me/teams/0195f0a0-0000-7000-8000-000000000001/name", "PUT")]
    [InlineData("/api/v4/me/teams/0195f0a0-0000-7000-8000-000000000001/managers/0195f0a0-0000-7000-8000-000000000002", "DELETE")]
    [InlineData("/api/v4/me/teams/0195f0a0-0000-7000-8000-000000000001/invites", "POST")]
    [InlineData("/api/v4/me/teams/invites/a-token", "GET")]
    [InlineData("/api/v4/me/teams/invites/a-token/accept", "POST")]
    [InlineData("/api/v4/me/teams/0195f0a0-0000-7000-8000-000000000001/access-links", "POST")]
    [InlineData("/api/v4/me/teams/0195f0a0-0000-7000-8000-000000000001/access-links/0195f0a0-0000-7000-8000-000000000003", "DELETE")]
    [InlineData("/api/v4/me/teams/0195f0a0-0000-7000-8000-000000000001/staff-invites", "POST")]
    [InlineData("/api/v4/me/teams/0195f0a0-0000-7000-8000-000000000001/staff-invites/0195f0a0-0000-7000-8000-000000000004", "DELETE")]
    [InlineData("/api/v4/me/teams/staff-invites/a-token", "GET")]
    [InlineData("/api/v4/me/teams/staff-invites/a-token/accept", "POST")]
    [InlineData("/api/v4/me/teams/0195f0a0-0000-7000-8000-000000000001/staff/0195f0a0-0000-7000-8000-000000000002", "PUT")]
    [InlineData("/api/v4/me/teams/0195f0a0-0000-7000-8000-000000000001/staff/0195f0a0-0000-7000-8000-000000000002", "DELETE")]
    [InlineData("/api/v4/me/teams/access-links/a-token", "GET")]
    [InlineData("/api/v4/me/teams/access-links/a-token/approve", "POST")]
    public void Every_team_route_is_served_without_a_tenant(string path, string method) =>
        TenantResolutionMiddleware.IsTenantlessAllowed(path, method).Should().BeTrue();

    [Theory]
    // Every request of the server's pages (Administration, All tenants, Invite people, Access requests and
    // Connector cursors) and of their dialogs.
    [InlineData("/api/v4/admin/access-requests", "GET")]
    [InlineData("/api/v4/admin/access-requests/0195f0a0-0000-7000-8000-000000000001/roles", "GET")]
    [InlineData("/api/v4/admin/access-requests/0195f0a0-0000-7000-8000-000000000001/approve", "POST")]
    [InlineData("/api/v4/admin/access-requests/0195f0a0-0000-7000-8000-000000000001/deny", "POST")]
    [InlineData("/api/v4/admin/connectors/0195f0a0-0000-7000-8000-000000000001", "GET")]
    [InlineData("/api/v4/admin/connectors/0195f0a0-0000-7000-8000-000000000001/reset-cursors", "POST")]
    [InlineData("/api/v4/admin/connectors/jobs/0195f0a0-0000-7000-8000-000000000001", "GET")]
    [InlineData("/api/v4/admin/connectors/jobs/0195f0a0-0000-7000-8000-000000000001/cancel", "POST")]
    [InlineData("/api/v4/admin/database-capacity", "GET")]
    [InlineData("/api/v4/admin/jobs", "GET")]
    [InlineData("/api/v4/admin/oidc-providers", "GET")]
    [InlineData("/api/v4/admin/oidc-providers", "POST")]
    [InlineData("/api/v4/admin/oidc-providers/config-managed", "GET")]
    [InlineData("/api/v4/admin/oidc-providers/test", "POST")]
    [InlineData("/api/v4/admin/oidc-providers/0195f0a0-0000-7000-8000-000000000001", "PUT")]
    [InlineData("/api/v4/admin/oidc-providers/0195f0a0-0000-7000-8000-000000000001", "DELETE")]
    [InlineData("/api/v4/admin/oidc-providers/0195f0a0-0000-7000-8000-000000000001/enable", "POST")]
    [InlineData("/api/v4/admin/subjects/0195f0a0-0000-7000-8000-000000000001/platform-admin", "PUT")]
    [InlineData("/api/v4/admin/tenants", "GET")]
    [InlineData("/api/v4/admin/tenants", "POST")]
    [InlineData("/api/v4/admin/tenants/0195f0a0-0000-7000-8000-000000000001", "PUT")]
    [InlineData("/api/v4/me/tenants/validate-slug", "GET")]
    [InlineData("/api/v4/admin/tenant-invites", "POST")]
    [InlineData("/api/v4/admin/platform-settings", "GET")]
    [InlineData("/api/v4/admin/platform-settings/telegram", "PUT")]
    [InlineData("/api/v4/admin/relay", "GET")]
    [InlineData("/api/v4/admin/relay/connect", "POST")]
    [InlineData("/api/v4/admin/platform-policy", "GET")]
    [InlineData("/api/v4/admin/platform-policy", "PUT")]
    [InlineData("/api/v4/admin/telemetry/usage-report", "GET")]
    [InlineData("/api/v4/platform/transition-status", "GET")]
    public void Every_request_of_the_server_pages_is_served_without_a_tenant_and_never_as_the_sole_one(string path, string method)
    {
        TenantResolutionMiddleware.IsTenantlessAllowed(path, method).Should().BeTrue();
        TenantResolutionMiddleware.IsSoleTenantAtApex(path, method).Should().BeFalse();
    }

    [Theory]
    [InlineData("/api/v4/roles", "GET")]
    [InlineData("/api/v4/admin/jobs", "POST")]
    [InlineData("/api/v4/admin/database-capacity", "POST")]
    [InlineData("/api/v4/admin/subjects/0195f0a0-0000-7000-8000-000000000001/platform-admin", "GET")]
    [InlineData("/api/v4/admin/deduplication", "GET")]
    public void Nothing_else_of_the_administration_is_served_without_a_tenant(string path, string method) =>
        TenantResolutionMiddleware.IsTenantlessAllowed(path, method).Should().BeFalse();

    [Theory]
    [InlineData("/api/v4/me/teams", "PUT")]
    [InlineData("/api/v4/me/teams/anything", "PATCH")]
    [InlineData("/api/v4/me/teamsx", "GET")]
    public void Only_the_team_verbs_and_paths_are_served_without_a_tenant(string path, string method) =>
        TenantResolutionMiddleware.IsTenantlessAllowed(path, method).Should().BeFalse();

    [Fact]
    public void The_subject_tenant_list_is_matched_exactly_not_as_a_prefix()
    {
        // "/api/v4/me/tenants" is an exact-match entry: adding it as a prefix would expose every
        // per-tenant sub-route under it (member management, settings) on a host with no tenant.
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/v4/me/tenants").Should().BeTrue();
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/v4/me/tenants/anything-else")
            .Should().BeFalse();
    }

    [Fact]
    public void The_subject_tenant_list_admits_only_the_read()
    {
        // The same path takes a POST that creates a tenant (MyTenantsController.Create).
        // Self-service provisioning affects tenants rather than reading across them, and in the
        // hosted deployment it goes through billing, so it stays off a host with no tenant.
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/v4/me/tenants", HttpMethods.Get)
            .Should().BeTrue();
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/v4/me/tenants", HttpMethods.Post)
            .Should().BeFalse();
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/v4/me/tenants", HttpMethods.Delete)
            .Should().BeFalse();
    }

    [Fact]
    public void The_session_refresh_admits_only_the_post()
    {
        // Refresh is subject-scoped — it validates the refresh token, reads global subject roles,
        // and mints an access token with no tenant pin — so it is safe without a tenant. POST is
        // the only verb the endpoint serves, and naming it keeps any future sibling verb gated.
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/auth/oidc/refresh", HttpMethods.Post)
            .Should().BeTrue();
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/auth/oidc/refresh", HttpMethods.Get)
            .Should().BeFalse();
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/auth/oidc/refresh", HttpMethods.Delete)
            .Should().BeFalse();
    }

    [Fact]
    public void The_provider_list_admits_only_the_read()
    {
        // Listing the enabled providers exposes nothing tenant-scoped — the allow-listed
        // /api/auth/oidc/login already reads the same set on a tenantless host. GET is the only
        // verb the endpoint serves, and naming it keeps any future sibling verb gated.
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/auth/oidc/providers", HttpMethods.Get)
            .Should().BeTrue();
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/auth/oidc/providers", HttpMethods.Post)
            .Should().BeFalse();
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/auth/oidc/providers", HttpMethods.Delete)
            .Should().BeFalse();
    }

    [Fact]
    public void An_unrestricted_path_admits_every_method()
    {
        // Most entries name no method, so narrowing one must not narrow the rest.
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/auth/oidc/logout", HttpMethods.Post)
            .Should().BeTrue();
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/v4/me/tenants/overview", HttpMethods.Get)
            .Should().BeTrue();
    }

    [Fact]
    public void Omitting_the_method_asks_about_the_path_under_any_method()
    {
        // The authorization coverage sweep enumerates the whole tenantless surface and has no
        // request to take a method from, so a method-restricted path must still be reported.
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/v4/me/tenants").Should().BeTrue();
    }

    [Fact]
    public void An_empty_method_is_a_method_not_an_omission()
    {
        // Only an omitted method means "any". A real request always carries one, and treating
        // the empty string as a wildcard would admit a blank-verb request to a narrowed path.
        TenantResolutionMiddleware.IsTenantlessAllowed("/api/v4/me/tenants", "").Should().BeFalse();
    }
}
