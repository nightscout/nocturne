using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// A session caller mints a credential only while its session is live, and a caller whose session
/// has ended is answered as an anonymous caller is.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public partial class SessionLivenessCredentialIntegrationTests : ApiIntegrationTestBase
{
    private static readonly object DirectGrantBody = new { label = "minted", scopes = new[] { "glucose.read" } };

    public SessionLivenessCredentialIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Fact]
    public async Task A_session_ended_from_the_sessions_list_mints_no_direct_grant_and_is_answered_as_an_anonymous_caller_is()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Ending Member");
        var ended = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        var other = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        using var endedClient = AuthTestHelpers.CreateBearerClient(Fixture, ended);
        using var otherClient = AuthTestHelpers.CreateBearerClient(Fixture, other);
        using var anonymousClient = Fixture.CreateHttpClient(ServiceNames.NocturneApi);
        var anonymous = await ShapeOfAsync(await anonymousClient.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody));

        (await otherClient.DeleteAsync($"/api/v4/account/sessions/{SessionIdOf(ended)}")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);
        var grantsBefore = await CountDirectGrantsOfAsync(conn, subjectId);

        (await ShapeOfAsync(await endedClient.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody)))
            .Should().Be(anonymous);
        (await CountDirectGrantsOfAsync(conn, subjectId)).Should().Be(grantsBefore);

        (await otherClient.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody)).StatusCode
            .Should().Be(HttpStatusCode.OK, "the session that ended the other is still live");
    }

    [Fact]
    public async Task Only_a_session_reads_or_ends_the_persons_sessions()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Listing Member");
        using var scope = Fixture.Services.CreateScope();
        var signedIn = await scope.ServiceProvider.GetRequiredService<ISessionService>()
            .IssueSessionAsync(subjectId, new SessionContext(DeviceDescription: "integration-test"));
        var other = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        using var session = AuthTestHelpers.CreateBearerClient(Fixture, signedIn.AccessToken);
        var minted = await session.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody);
        minted.StatusCode.Should().Be(HttpStatusCode.OK, await minted.Content.ReadAsStringAsync());
        var token = JsonSerializer.Deserialize<JsonElement>(await minted.Content.ReadAsStringAsync()).GetProperty("token").GetString()!;
        var clientId = await AuthTestHelpers.RegisterOAuthClientAsync(session);
        var app = await AuthTestHelpers.ExecutePkceFlowAsync(session, clientId);

        foreach (var (name, bearer) in new[] { ("direct grant", token), ("app token", app.AccessToken) })
        {
            using var client = AuthTestHelpers.CreateBearerClient(Fixture, bearer);

            (await client.GetAsync("/api/v4/account/sessions")).StatusCode.Should().Be(HttpStatusCode.Forbidden, name);
            (await client.DeleteAsync($"/api/v4/account/sessions/{SessionIdOf(other)}")).StatusCode.Should().Be(HttpStatusCode.Forbidden, name);
            (await client.PostAsync("/api/v4/account/sessions/revoke-others", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden, name);
        }

        (await IsLiveAsync(subjectId, SessionIdOf(other))).Should().BeTrue();
        var listed = await session.GetFromJsonAsync<JsonElement>("/api/v4/account/sessions");
        listed.EnumerateArray().Select(s => s.GetProperty("sessionId").GetString())
            .Should().BeEquivalentTo([SessionIdOf(signedIn.AccessToken), SessionIdOf(other)]);
        session.DefaultRequestHeaders.Add("Cookie", $"{RefreshCookie}={signedIn.RefreshToken}");
        (await session.PostAsync("/api/v4/account/sessions/revoke-others", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await IsLiveAsync(subjectId, SessionIdOf(other))).Should().BeFalse();
    }

    [Fact]
    public async Task A_cookie_session_ended_from_the_sessions_list_mints_no_direct_grant_and_is_answered_as_an_anonymous_caller_is()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Ending Cookie Member");
        var ended = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        var other = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        using var endedClient = CookieClient(ended);
        using var otherClient = CookieClient(other);
        using var anonymousClient = Fixture.CreateHttpClient(ServiceNames.NocturneApi);
        var anonymous = await ShapeOfAsync(await anonymousClient.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody));

        (await otherClient.DeleteAsync($"/api/v4/account/sessions/{SessionIdOf(ended)}")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);
        var grantsBefore = await CountDirectGrantsOfAsync(conn, subjectId);

        (await ShapeOfAsync(await endedClient.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody)))
            .Should().Be(anonymous);
        (await CountDirectGrantsOfAsync(conn, subjectId)).Should().Be(grantsBefore);

        var live = await otherClient.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody);
        live.StatusCode.Should().Be(HttpStatusCode.OK, await live.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_session_ended_from_the_sessions_list_starts_no_passkey_enrolment_and_is_answered_as_an_anonymous_caller_is()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Enrolling Member");
        var ended = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        var other = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        using var endedClient = AuthTestHelpers.CreateBearerClient(Fixture, ended);
        using var otherClient = AuthTestHelpers.CreateBearerClient(Fixture, other);
        using var anonymousClient = Fixture.CreateHttpClient(ServiceNames.NocturneApi);
        object body = new { username = "enrolling-member" };
        const string path = "/api/auth/passkey/register/options";
        var anonymous = await ShapeOfAsync(await anonymousClient.PostAsJsonAsync(path, body));

        (await otherClient.DeleteAsync($"/api/v4/account/sessions/{SessionIdOf(ended)}")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);

        var refused = await endedClient.PostAsJsonAsync(path, body);
        (await ShapeOfAsync(refused)).Should().Be(anonymous);
        (await refused.Content.ReadAsStringAsync()).Should().NotContain("challengeToken");

        var live = await otherClient.PostAsJsonAsync(path, body);
        live.StatusCode.Should().Be(HttpStatusCode.OK, await live.Content.ReadAsStringAsync());
        (await live.Content.ReadAsStringAsync()).Should().Contain("challengeToken");
    }

    [Fact]
    public async Task A_session_ended_from_the_sessions_list_regenerates_no_recovery_codes()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Recovering Member");
        var ended = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        var other = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        using var endedClient = AuthTestHelpers.CreateBearerClient(Fixture, ended);
        using var otherClient = AuthTestHelpers.CreateBearerClient(Fixture, other);
        const string path = "/api/auth/passkey/recovery/regenerate";
        var first = await otherClient.PostAsync(path, null);
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        var codesBefore = await UsableRecoveryCodesOfAsync(conn, subjectId);
        codesBefore.Should().NotBeEmpty();

        (await otherClient.DeleteAsync($"/api/v4/account/sessions/{SessionIdOf(ended)}")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);

        var refused = await endedClient.PostAsync(path, null);
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await refused.Content.ReadAsStringAsync()).Should().NotContain("codes");
        (await UsableRecoveryCodesOfAsync(conn, subjectId)).Should().Equal(codesBefore, "the codes the live session made still stand");

        var live = await otherClient.PostAsync(path, null);
        live.StatusCode.Should().Be(HttpStatusCode.OK, await live.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Signing_out_with_a_rotated_out_refresh_token_ends_its_whole_session_and_no_other()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Signing Out Member");
        using var scope = Fixture.Services.CreateScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionService>();
        var signedOut = await sessions.IssueSessionAsync(subjectId, new SessionContext(DeviceDescription: "integration-test"));
        var successor = await sessions.RotateSessionAsync(signedOut.RefreshToken, new SessionContext());
        successor.Should().NotBeNull();
        var other = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        using var anonymousClient = Fixture.CreateHttpClient(ServiceNames.NocturneApi);
        var anonymous = await ShapeOfAsync(await anonymousClient.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody));

        using var signingOut = Fixture.CreateHttpClient(ServiceNames.NocturneApi);
        signingOut.DefaultRequestHeaders.Add(
            "Cookie", $"{AccessCookie}={signedOut.AccessToken}; {RefreshCookie}={signedOut.RefreshToken}");
        var logout = await signingOut.PostAsync("/api/auth/oidc/logout", null);
        logout.StatusCode.Should().Be(HttpStatusCode.OK, await logout.Content.ReadAsStringAsync());

        (await IsLiveAsync(subjectId, SessionIdOf(signedOut.AccessToken))).Should().BeFalse();
        using var successorClient = AuthTestHelpers.CreateBearerClient(Fixture, successor!.AccessToken);
        (await ShapeOfAsync(await successorClient.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody)))
            .Should().Be(anonymous, "the successor the rotation made belongs to the session that was signed out of");
        (await IsLiveAsync(subjectId, SessionIdOf(other))).Should().BeTrue();
        using var otherClient = AuthTestHelpers.CreateBearerClient(Fixture, other);
        (await otherClient.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody)).StatusCode
            .Should().Be(HttpStatusCode.OK, "the subject's other session is not signed out");
    }

    [Fact]
    public async Task Signing_out_with_one_sessions_rotated_out_refresh_token_and_another_sessions_access_token_ends_both_and_no_third()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Split Pair Member");
        using var scope = Fixture.Services.CreateScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionService>();
        var presented = await sessions.IssueSessionAsync(subjectId, new SessionContext(DeviceDescription: "integration-test"));
        var successor = await sessions.RotateSessionAsync(presented.RefreshToken, new SessionContext());
        successor.Should().NotBeNull();
        var signedIn = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        var third = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        SessionIdOf(signedIn).Should().NotBe(SessionIdOf(presented.AccessToken));

        using var signingOut = Fixture.CreateHttpClient(ServiceNames.NocturneApi);
        signingOut.DefaultRequestHeaders.Add(
            "Cookie", $"{AccessCookie}={signedIn}; {RefreshCookie}={presented.RefreshToken}");
        var logout = await signingOut.PostAsync("/api/auth/oidc/logout", null);
        logout.StatusCode.Should().Be(HttpStatusCode.OK, await logout.Content.ReadAsStringAsync());

        (await IsLiveAsync(subjectId, SessionIdOf(presented.AccessToken))).Should().BeFalse(
            "the rotated-out refresh token is found and its session ends, though the access token names another");
        (await IsLiveAsync(subjectId, SessionIdOf(signedIn))).Should().BeFalse();
        (await IsLiveAsync(subjectId, SessionIdOf(third))).Should().BeTrue();
        using var thirdClient = AuthTestHelpers.CreateBearerClient(Fixture, third);
        (await thirdClient.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody)).StatusCode
            .Should().Be(HttpStatusCode.OK, "a session neither credential names is not signed out");
    }

    // An operator ends a member's session at the apex from its own server, with the browser's
    // cookies. A site owner holds no global role, and an apex that serves more than one site
    // resolves no tenant, so it grants no member permissions; with only the refresh cookie the
    // session is rotated before sign-out runs, and the rotated token must not outlive the response.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_member_with_no_global_role_signs_out_at_the_apex_with_only_session_cookies(bool withAccessCookie)
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, tenantId, withAccessCookie ? "Apex Pair Member" : "Apex Refresh Member");
        await conn.ExecuteAsync("DELETE FROM subject_roles WHERE subject_id = @id;", ("id", subjectId));
        await AuthTestHelpers.SeedTenantAsync(Fixture, $"second-{Guid.NewGuid():N}"[..20], "Second Site");
        using var scope = Fixture.Services.CreateScope();
        var signedOut = await scope.ServiceProvider.GetRequiredService<ISessionService>()
            .IssueSessionAsync(subjectId, new SessionContext(DeviceDescription: "integration-test"));
        var other = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);

        using var apex = Fixture.CreateApexClient();
        apex.DefaultRequestHeaders.Add("Cookie", withAccessCookie
            ? $"{AccessCookie}={signedOut.AccessToken}; {RefreshCookie}={signedOut.RefreshToken}"
            : $"{RefreshCookie}={signedOut.RefreshToken}");
        var logout = await apex.PostAsync("/api/auth/oidc/logout", null);

        logout.StatusCode.Should().Be(HttpStatusCode.OK, await logout.Content.ReadAsStringAsync());
        (await IsLiveAsync(subjectId, SessionIdOf(signedOut.AccessToken))).Should().BeFalse();
        (await IsLiveAsync(subjectId, SessionIdOf(other))).Should().BeTrue();
        var lastWrites = logout.Headers.GetValues("Set-Cookie")
            .Select(header => header.Split(';').Select(part => part.Trim()).ToList())
            .GroupBy(parts => (
                Name: parts[0].Split('=')[0],
                Domain: parts.FirstOrDefault(p => p.StartsWith("domain=", StringComparison.OrdinalIgnoreCase))))
            .ToDictionary(group => group.Key, group => group.Last());
        lastWrites.Keys.Select(key => key.Name).Should().Contain([AccessCookie, RefreshCookie]);
        lastWrites.Where(write => write.Key.Name is AccessCookie or RefreshCookie)
            .Should().OnlyContain(
                write => write.Value[0].EndsWith('=')
                    && write.Value.Any(p => p.StartsWith("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase)),
                "the browser keeps the last write of each cookie, so every session cookie must end deleted");
    }

    [Fact]
    public async Task Signing_out_with_no_refresh_token_ends_the_session_the_caller_is_signed_in_with_and_no_other()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Bearer Signing Out");
        var signedOut = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        var other = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        using var anonymousClient = Fixture.CreateHttpClient(ServiceNames.NocturneApi);
        var anonymous = await ShapeOfAsync(await anonymousClient.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody));
        using var signedOutClient = AuthTestHelpers.CreateBearerClient(Fixture, signedOut);

        var logout = await signedOutClient.PostAsync("/api/auth/oidc/logout", null);
        logout.StatusCode.Should().Be(HttpStatusCode.OK, await logout.Content.ReadAsStringAsync());

        (await IsLiveAsync(subjectId, SessionIdOf(signedOut))).Should().BeFalse();
        (await ShapeOfAsync(await signedOutClient.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody)))
            .Should().Be(anonymous);
        (await IsLiveAsync(subjectId, SessionIdOf(other))).Should().BeTrue();
        using var otherClient = AuthTestHelpers.CreateBearerClient(Fixture, other);
        (await otherClient.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody)).StatusCode
            .Should().Be(HttpStatusCode.OK, "the subject's other session is not signed out");
    }

    [Fact]
    public async Task A_platform_admin_session_ended_from_the_sessions_list_mints_no_tenant_direct_grant()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (adminId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Ending Operator");
        var (memberId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Granted Member");
        await SetPlatformAdminAsync(conn, adminId, true);
        try
        {
            var ended = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, adminId);
            var other = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, adminId);
            var path = $"/api/v4/admin/tenants/{tenantId}/direct-grants";
            object body = new { subjectId = memberId, label = "minted", scopes = new[] { "glucose.read" } };
            using var anonymousClient = Fixture.CreateApexClient();
            var anonymous = await ShapeOfAsync(await anonymousClient.PostAsJsonAsync(path, body));

            using var otherClient = AuthTestHelpers.CreateBearerClient(Fixture, other);
            (await otherClient.DeleteAsync($"/api/v4/account/sessions/{SessionIdOf(ended)}")).StatusCode
                .Should().Be(HttpStatusCode.NoContent);
            var grantsBefore = await CountDirectGrantsOfAsync(conn, memberId);

            using var endedAdmin = Fixture.CreateApexClient();
            endedAdmin.DefaultRequestHeaders.Add("Authorization", $"Bearer {ended}");
            (await ShapeOfAsync(await endedAdmin.PostAsJsonAsync(path, body))).Should().Be(anonymous);
            (await CountDirectGrantsOfAsync(conn, memberId)).Should().Be(grantsBefore);

            using var otherAdmin = Fixture.CreateApexClient();
            otherAdmin.DefaultRequestHeaders.Add("Authorization", $"Bearer {other}");
            var live = await otherAdmin.PostAsJsonAsync(path, body);
            live.StatusCode.Should().Be(HttpStatusCode.OK, await live.Content.ReadAsStringAsync());
        }
        finally
        {
            await SetPlatformAdminAsync(conn, adminId, false);
        }
    }

    [Fact]
    public async Task A_platform_admin_session_ended_from_the_sessions_list_gives_nobody_a_way_in_or_the_admin_right()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (adminId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Ending Administrator");
        var (memberId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Unchanged Member");
        await conn.ExecuteAsync(
            """
            INSERT INTO tenant_member_roles (id, tenant_member_id, tenant_role_id)
            SELECT gen_random_uuid(), id, @roleId FROM tenant_members WHERE tenant_id = @tenantId AND subject_id = @adminId;
            """,
            ("roleId", await AuthTestHelpers.GetTenantRoleIdAsync(conn, tenantId, "owner")), ("tenantId", tenantId), ("adminId", adminId));
        await SetPlatformAdminAsync(conn, adminId, true);
        try
        {
            var ended = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, adminId);
            var other = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, adminId);
            using var endedAdmin = AuthTestHelpers.CreateBearerClient(Fixture, ended);
            using var otherAdmin = AuthTestHelpers.CreateBearerClient(Fixture, other);
            (await otherAdmin.DeleteAsync($"/api/v4/account/sessions/{SessionIdOf(ended)}")).StatusCode
                .Should().Be(HttpStatusCode.NoContent);

            var unknown = Guid.CreateVersion7();
            var writes = new (string Name, Func<HttpClient, Task<HttpResponseMessage>> Send)[]
            {
                ("identity", c => c.PostAsJsonAsync($"/api/v4/admin/tenants/{tenantId}/members/{memberId}/credentials/oidc",
                    new { providerId = unknown, oidcSubjectId = "x", issuer = "https://issuer.example" })),
                ("admin right", c => c.PutAsJsonAsync($"/api/v4/admin/subjects/{unknown}/platform-admin", new { isPlatformAdmin = true })),
                ("provider change", c => c.PutAsJsonAsync($"/api/v4/admin/oidc-providers/{unknown}",
                    new { name = "x", issuerUrl = "https://issuer.example", clientId = "x", isEnabled = true })),
                ("provider enable", c => c.PostAsync($"/api/v4/admin/oidc-providers/{unknown}/enable", null)),
            };
            var answered = new List<(string Name, HttpStatusCode Ended)>();
            foreach (var (name, send) in writes)
            {
                answered.Add((name, (await send(endedAdmin)).StatusCode));
                (await send(otherAdmin)).StatusCode.Should().BeOneOf([HttpStatusCode.NotFound, HttpStatusCode.BadRequest], name);
            }

            answered.Should().OnlyContain(a => a.Ended == HttpStatusCode.Unauthorized);
        }
        finally
        {
            await SetPlatformAdminAsync(conn, adminId, false);
        }
    }

    [Fact]
    public async Task Platform_access_lasts_no_longer_than_the_session_it_was_asked_with_and_asks_for_no_other()
    {
        const string superuserRead = "/api/v2/authorization/subjects";
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (adminId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Visiting Operator");
        await SetPlatformAdminAsync(conn, adminId, true);
        try
        {
            var asking = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, adminId);
            await AuthTestHelpers.IssueSessionTokenAsync(Fixture, adminId);
            var access = $"/api/auth/platform-access?tenant={ApiIntegrationTestFixture.TenantSlug}";

            using var askingClient = Unfollowing(("Authorization", $"Bearer {asking}"));
            var granted = await askingClient.GetAsync(access);
            granted.StatusCode.Should().Be(HttpStatusCode.Redirect, await granted.Content.ReadAsStringAsync());
            var cookie = PlatformAccessCookieOf(granted);
            cookie.Should().NotBeNullOrEmpty();

            using var visitor = Unfollowing(("Cookie", $"{PlatformAccessCookie}={cookie}"));
            (await visitor.GetAsync(superuserRead)).StatusCode.Should().Be(HttpStatusCode.OK);

            var renewed = await visitor.GetAsync(access);
            renewed.StatusCode.Should().Be(HttpStatusCode.Redirect);
            PlatformAccessCookieOf(renewed).Should().BeEmpty("the visit is given up, and the session is asked again");
            renewed.Headers.Location!.ToString().Should().EndWith(access);

            await conn.ExecuteAsync(
                "UPDATE refresh_tokens SET revoked_at = now() WHERE oidc_session_id = @id;", ("id", SessionIdOf(asking)));

            (await visitor.GetAsync(superuserRead)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
        finally
        {
            await SetPlatformAdminAsync(conn, adminId, false);
        }
    }

    private const string PlatformAccessCookie = ".Nocturne.PlatformAccess";

    /// <summary>A client on the tenant's host that shows a redirect rather than follow it, and sends <paramref name="header"/>.</summary>
    private HttpClient Unfollowing((string Name, string Value) header)
    {
        var client = Fixture.CreateHttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        client.DefaultRequestHeaders.Add(header.Name, header.Value);
        return client;
    }

    /// <summary>The platform-access cookie <paramref name="response"/> sets: empty when it deletes it, null when it sets none.</summary>
    private static string? PlatformAccessCookieOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? cookies.LastOrDefault(c => c.StartsWith($"{PlatformAccessCookie}=", StringComparison.Ordinal))
                ?[(PlatformAccessCookie.Length + 1)..].Split(';')[0]
            : null;

    [Fact]
    public async Task An_access_token_reads_no_more_than_its_grant_does_once_the_grant_is_narrowed()
    {
        const string glucose = "/api/v4/glucose/sensor?limit=1";
        const string alerts = "/api/v4/alerts/active";
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Narrowing Member");
        using var sessionClient = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId));
        var clientId = await AuthTestHelpers.RegisterOAuthClientAsync(sessionClient);
        var oauth = await AuthTestHelpers.ExecutePkceFlowAsync(
            sessionClient, clientId, scope: $"{Scope.GlucoseRead} {Scope.AlertsRead}");
        using var app = Fixture.CreateHttpClient(ServiceNames.NocturneApi);
        app.DefaultRequestHeaders.Add("Authorization", $"Bearer {oauth.AccessToken}");
        foreach (var path in new[] { glucose, alerts })
            (await app.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.OK, path);

        await conn.PinTenantAsync(tenantId);
        await conn.ExecuteAsync(
            "UPDATE oauth_grants SET scopes = ARRAY['alerts.read'] WHERE subject_id = @id AND grant_type = 'app';", ("id", subjectId));

        (await app.GetAsync(alerts)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.GetAsync(glucose)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_session_refreshed_while_its_old_access_token_is_in_flight_is_still_live()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Refreshing Member");
        using var scope = Fixture.Services.CreateScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionService>();
        var issued = await sessions.IssueSessionAsync(subjectId, new SessionContext(DeviceDescription: "integration-test"));

        var rotated = await sessions.RotateSessionAsync(issued.RefreshToken, new SessionContext());

        rotated.Should().NotBeNull();
        SessionIdOf(rotated!.AccessToken).Should().Be(SessionIdOf(issued.AccessToken));
        (await CountRefreshTokensAsync(conn, subjectId, revoked: true)).Should().Be(1, "the old token was rotated out");
        foreach (var token in new[] { issued.AccessToken, rotated.AccessToken })
        {
            using var client = AuthTestHelpers.CreateBearerClient(Fixture, token);
            var response = await client.PostAsJsonAsync("/api/auth/direct-grants", DirectGrantBody);
            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Credentials_that_are_not_sessions_still_mint_once_the_subjects_session_has_ended()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Delegating Member");
        var session = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId);
        using var sessionClient = AuthTestHelpers.CreateBearerClient(Fixture, session);
        var clientId = await AuthTestHelpers.RegisterOAuthClientAsync(sessionClient);
        var oauth = await AuthTestHelpers.ExecutePkceFlowAsync(sessionClient, clientId, scope: Scope.AlertsReadWrite);
        var minted = await sessionClient.PostAsJsonAsync(
            "/api/auth/direct-grants", new { label = "uploader", scopes = new[] { Scope.AlertsReadWrite } });
        minted.StatusCode.Should().Be(HttpStatusCode.OK, await minted.Content.ReadAsStringAsync());
        var grantToken = JsonSerializer.Deserialize<JsonElement>(await minted.Content.ReadAsStringAsync())
            .GetProperty("token").GetString()!;
        var ruleId = await AuthTestHelpers.SeedAlertRuleAsync(Fixture, tenantId);
        var channelId = await conn.ScalarInTenantAsync<Guid>("SELECT id FROM alert_rule_channels WHERE alert_rule_id = @key;", ruleId);
        object body = new { alertRuleChannelId = channelId };
        using var anonymousClient = Fixture.CreateHttpClient(ServiceNames.NocturneApi);
        var anonymous = await ShapeOfAsync(await anonymousClient.PostAsJsonAsync("/api/v4/alert-invites", body));

        (await sessionClient.DeleteAsync($"/api/v4/account/sessions/{SessionIdOf(session)}")).StatusCode
            .Should().Be(HttpStatusCode.NoContent);
        (await ShapeOfAsync(await sessionClient.PostAsJsonAsync("/api/v4/alert-invites", body)))
            .Should().Be(anonymous, "the ended session itself mints nothing");

        var credentials = new (string Name, Action<HttpClient> Present)[]
        {
            ("oauth grant", c => c.DefaultRequestHeaders.Add("Authorization", $"Bearer {oauth.AccessToken}")),
            ("direct grant", c => c.DefaultRequestHeaders.Add("Authorization", $"Bearer {grantToken}")),
            ("api-secret", c => c.DefaultRequestHeaders.Add("api-secret", grantToken)),
            ("hashed api-secret", c => c.DefaultRequestHeaders.Add("api-secret", HashUtils.Sha1Hex(grantToken))),
        };
        foreach (var (name, present) in credentials)
        {
            using var client = Fixture.CreateHttpClient(ServiceNames.NocturneApi);
            present(client);

            var response = await client.PostAsJsonAsync("/api/v4/alert-invites", body);

            response.StatusCode.Should().Be(HttpStatusCode.Created, $"{name}: {await response.Content.ReadAsStringAsync()}");
        }
    }

    private const string AccessCookie = ".Nocturne.AccessToken";
    private const string RefreshCookie = ".Nocturne.RefreshToken";

    /// <summary>A client that presents <paramref name="accessToken"/> as the browser's session cookie.</summary>
    private HttpClient CookieClient(string accessToken)
    {
        var client = Fixture.CreateHttpClient(ServiceNames.NocturneApi);
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessCookie}={accessToken}");
        return client;
    }

    private async Task<bool> IsLiveAsync(Guid subjectId, string sessionId)
    {
        using var scope = Fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IFirstPartyTokenRepository>()
            .HasLiveSessionAsync(subjectId, sessionId, DateTime.UtcNow);
    }

    /// <summary>The hashes of the subject's unspent, unvoided recovery codes, in a stable order.</summary>
    private static async Task<List<string>> UsableRecoveryCodesOfAsync(NpgsqlConnection conn, Guid subjectId)
    {
        return await conn.QueryAsync(
            "SELECT code_hash FROM recovery_codes WHERE subject_id = @key AND used_at IS NULL AND invalidated_at IS NULL ORDER BY code_hash;",
            reader => reader.GetString(0), ("key", subjectId));
    }

    /// <summary>The <c>sid</c> a session access token names.</summary>
    private static string SessionIdOf(string accessToken)
    {
        var payload = accessToken.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        return JsonSerializer.Deserialize<JsonElement>(Encoding.UTF8.GetString(Convert.FromBase64String(payload)))
            .GetProperty("sid").GetString()!;
    }

    private static async Task SetPlatformAdminAsync(NpgsqlConnection conn, Guid subjectId, bool isPlatformAdmin)
    {
        await conn.ExecuteAsync("UPDATE subjects SET is_platform_admin = @isPlatformAdmin WHERE id = @id;", ("isPlatformAdmin", isPlatformAdmin), ("id", subjectId));
    }

    /// <summary>The status, every header but <c>Date</c>, and the body, as one string to compare.</summary>
    private static async Task<string> ShapeOfAsync(HttpResponseMessage response)
    {
        var headers = response.Headers.Concat(response.Content.Headers)
            .Where(h => h.Key != "Date")
            .OrderBy(h => h.Key, StringComparer.Ordinal)
            .Select(h => $"{h.Key}: {string.Join(", ", h.Value)}");
        var body = TraceId().Replace(await response.Content.ReadAsStringAsync(), "");
        return $"{(int)response.StatusCode}\n{string.Join("\n", headers)}\n\n{body}";
    }

    /// <summary>The per-request trace id a problem body carries, which no two responses share.</summary>
    [GeneratedRegex("\"traceId\":\"[^\"]*\"")]
    private static partial Regex TraceId();

    private static Task<long> CountRefreshTokensAsync(NpgsqlConnection conn, Guid subjectId, bool revoked) =>
        conn.ScalarInTenantAsync<long>(revoked
                ? "SELECT count(*) FROM refresh_tokens WHERE subject_id = @key AND revoked_at IS NOT NULL;"
                : "SELECT count(*) FROM refresh_tokens WHERE subject_id = @key AND revoked_at IS NULL;",
            subjectId);

    private static Task<long> CountDirectGrantsOfAsync(NpgsqlConnection conn, Guid subjectId) =>
        conn.ScalarInTenantAsync<long>("SELECT count(*) FROM oauth_grants WHERE subject_id = @key AND grant_type = 'direct';", subjectId);
}
