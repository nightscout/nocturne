using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Configuration;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// An account that belongs to another server, through the whole request pipeline: a session of it
/// is a remote person's however it was minted, is refused what only an account holder of this
/// server may do, resolves to data scopes whatever its membership row holds, and is offered no way
/// to sign in here.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class RemoteAccountIntegrationTests : ApiIntegrationTestBase
{
    private static readonly string[] AdministrativeScopes = [.. Scope.AdministrativePermissions];

    public RemoteAccountIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    /// <summary>How a session token reaches the API.</summary>
    public enum Transport
    {
        Bearer,
        Cookie,
    }

    [Theory]
    [InlineData(Transport.Bearer)]
    [InlineData(Transport.Cookie)]
    public async Task A_session_minted_by_a_path_that_knows_no_remote_account_is_a_remote_persons_session(Transport transport)
    {
        await using var conn = await OpenPostgresAsync();
        var remote = await SeedRemoteMemberAsync(conn, "Minted Elsewhere", holdsEverything: true);
        using var session = await UnawareSessionAsync(remote.SubjectId, transport);

        var permissions = await JsonAsync(await session.GetAsync("/api/v4/me/permissions"));

        var scopes = permissions.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()!).ToList();
        scopes.Should().Contain([Scope.GlucoseRead, Scope.TreatmentsReadWrite, Scope.ConnectorsReadWrite]);
        scopes.Should().NotIntersectWith(AdministrativeScopes, "its row holds the owner role and full access, and neither is read");
        permissions.GetProperty("homeServer").GetString().Should().Be(remote.HomeServer);
        (await session.GetAsync("/api/v4/member-invites/members")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await session.GetAsync("/api/v4/admin/tenants")).StatusCode.Should().Be(
            HttpStatusCode.Forbidden, "its token names the platform-admin role and its row holds the flag");
        (await session.GetAsync("/api/v1/entries/current")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_same_row_and_the_same_token_are_an_owners_for_an_account_of_this_server()
    {
        await using var conn = await OpenPostgresAsync();
        var local = await SeedLocalMemberAsync(conn, "Local Owner", holdsEverything: true);
        using var session = await UnawareSessionAsync(local, Transport.Bearer);

        var permissions = await JsonAsync(await session.GetAsync("/api/v4/me/permissions"));

        permissions.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()).Should().Contain(Scope.FullAccess);
        permissions.TryGetProperty("homeServer", out _).Should().BeFalse();
        (await session.GetAsync("/api/v4/member-invites/members")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_remote_session_is_refused_what_only_the_account_holder_may_do()
    {
        await using var conn = await OpenPostgresAsync();
        var remote = await SeedRemoteMemberAsync(conn, "Refused Follower", holdsEverything: true);
        using var session = await UnawareSessionAsync(remote.SubjectId, Transport.Bearer);

        var refusals = new Dictionary<string, HttpResponseMessage>
        {
            ["api token"] = await session.PostAsJsonAsync("/api/auth/direct-grants", new { label = "mine", scopes = new[] { "glucose.read" } }),
            ["api tokens"] = await session.GetAsync("/api/auth/direct-grants"),
            ["app consents"] = await session.GetAsync("/api/oauth/grants"),
            ["passkey"] = await session.PostAsJsonAsync("/api/auth/passkey/register/options", new { username = "mine" }),
            ["recovery codes"] = await session.PostAsync("/api/auth/passkey/recovery/regenerate", null),
            ["authenticator"] = await session.PostAsync("/api/auth/totp/setup", null),
            ["connections"] = await session.GetAsync("/api/v4/services/connections"),
            ["recovery email"] = await session.PutAsJsonAsync("/api/v4/me/recovery-email", new { email = "follower@example.test" }),
            ["new site"] = await session.PostAsJsonAsync("/api/v4/me/tenants", new { slug = $"follower-{Guid.NewGuid():N}"[..20], displayName = "Mine" }),
            ["recovery code for another member"] = await session.PostAsync($"/api/v4/member-recovery/{Fixture.OwnerSubjectId}/code", null),
            ["team"] = await session.PostAsJsonAsync("/api/v4/me/teams", new { name = "Mine" }),
            ["picture"] = await session.PostAsync("/api/v4/me/avatar", new MultipartFormDataContent()),
            ["picture removed"] = await session.DeleteAsync("/api/v4/me/avatar"),
        };

        foreach (var (what, refused) in refusals)
        {
            var body = await refused.Content.ReadAsStringAsync();
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{what} answered {body}");
            body.Should().NotContain("sign_in_required", "signing in here is not open to a remote person");
        }

        (await conn.ScalarAsync<long>("SELECT count(*) FROM passkey_credentials WHERE subject_id = @id;", ("id", remote.SubjectId))).Should().Be(0);
        (await conn.ScalarAsync<string?>("SELECT email FROM subjects WHERE id = @id;", ("id", remote.SubjectId))).Should().BeNull();
    }

    [Fact]
    public async Task A_remote_session_may_claim_a_chat_link_and_a_delegated_credential_may_not()
    {
        await using var conn = await OpenPostgresAsync();
        var remote = await SeedRemoteMemberAsync(conn, "Linking Follower", holdsEverything: false);
        using var session = await UnawareSessionAsync(remote.SubjectId, Transport.Bearer);
        var (_, grantToken) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "Delegated Member");
        using var delegated = AuthTestHelpers.CreateBearerClient(Fixture, grantToken);
        var claim = new { token = "no-such-pending-link" };

        var asRemote = await session.PostAsJsonAsync("/api/v4/chat-identity/links/claim", claim);
        var asDelegated = await delegated.PostAsJsonAsync("/api/v4/chat-identity/links/claim", claim);

        asRemote.StatusCode.Should().Be(
            HttpStatusCode.BadRequest, "the action ran and refused the token: " + await asRemote.Content.ReadAsStringAsync());
        asDelegated.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData(RoleSeeds.Viewer)]
    [InlineData(RoleSeeds.Admin)]
    public async Task An_operator_who_adds_an_account_that_does_not_exist_gets_the_refusal_of_a_remote_one(string roleSlug)
    {
        await using var conn = await OpenPostgresAsync();
        using var operatorSession = await OperatorSessionAsync(conn);
        var role = await AuthTestHelpers.GetTenantRoleIdAsync(conn, Fixture.TenantId, roleSlug);

        await ShouldRefuseAdministrationAsync(await operatorSession.PostAsJsonAsync(
            $"/api/v4/admin/tenants/{Fixture.TenantId}/members",
            new { subjectId = Guid.CreateVersion7(), roleIds = new[] { role } }));
    }

    [Fact]
    public async Task A_remote_member_is_offered_no_recovery_and_no_sign_in_an_operator_can_mint()
    {
        await using var conn = await OpenPostgresAsync();
        var remote = await SeedRemoteMemberAsync(conn, "Unrecoverable Follower", holdsEverything: false);
        var lockedOut = await SeedLocalMemberAsync(conn, "Locked Out Local", holdsEverything: false);
        using var operatorSession = await OperatorSessionAsync(conn);
        var members = $"/api/v4/admin/tenants/{Fixture.TenantId}/members";

        var listed = await JsonAsync(await operatorSession.GetAsync("/api/v4/member-recovery"));
        var lockedOutIds = listed.EnumerateArray().Select(m => m.GetProperty("subjectId").GetGuid()).ToList();
        lockedOutIds.Should().Contain(lockedOut).And.NotContain(remote.SubjectId);

        (await operatorSession.PostAsync($"/api/v4/member-recovery/{remote.SubjectId}/code", null)).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
        (await operatorSession.PostAsync($"{members}/{remote.SubjectId}/recovery-code", null)).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
        (await operatorSession.PostAsync($"{members}/{remote.SubjectId}/login-code", null)).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
        (await operatorSession.PostAsJsonAsync(
            $"/api/v4/admin/tenants/{Fixture.TenantId}/direct-grants",
            new { subjectId = remote.SubjectId, label = "for the follower", scopes = new[] { "glucose.read" } })).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);
        (await operatorSession.PostAsJsonAsync(
            $"{members}/{remote.SubjectId}/credentials/oidc",
            new { providerId = Guid.CreateVersion7(), oidcSubjectId = "sub", issuer = "https://idp.example", email = (string?)null })).StatusCode
            .Should().Be(HttpStatusCode.NotFound);
        (await operatorSession.PostAsJsonAsync(
            $"{members}/{Guid.CreateVersion7()}/credentials/oidc",
            new { providerId = Guid.CreateVersion7(), oidcSubjectId = "sub", issuer = "https://idp.example", email = (string?)null })).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "a subject with no row is not read as an account of this server");

        (await operatorSession.PostAsync($"{members}/{lockedOut}/login-code", null)).StatusCode
            .Should().Be(HttpStatusCode.OK, "the same request is answered for an account of this server");
        (await conn.ScalarInTenantAsync<long>("SELECT count(*) FROM login_codes WHERE subject_id = @key;", remote.SubjectId)).Should().Be(0);
        (await conn.ScalarInTenantAsync<long>("SELECT count(*) FROM oauth_grants WHERE subject_id = @key;", remote.SubjectId)).Should().Be(0);
        (await conn.ScalarAsync<long>("SELECT count(*) FROM subject_oidc_identities WHERE subject_id = @id;", ("id", remote.SubjectId))).Should().Be(0);
    }

    /// <summary>
    /// What no path of this server mints, written straight to the database: none of it opens anything.
    /// </summary>
    [Fact]
    public async Task A_code_a_token_or_a_passkey_a_remote_account_holds_anyway_opens_nothing()
    {
        await using var conn = await OpenPostgresAsync();
        var remote = await SeedRemoteMemberAsync(conn, "Holding Follower", holdsEverything: true);
        const string code = "a-login-code-for-a-remote-account";
        const string token = "noc_a_direct_grant_for_a_remote_account";
        await conn.PinTenantAsync(Fixture.TenantId);
        await conn.ExecuteAsync(
            """
            INSERT INTO login_codes (id, tenant_id, subject_id, code_hash, purpose, expires_at, created_at)
            VALUES (@codeId, @tenant, @subject, @codeHash, 'Login', now() + interval '5 minutes', now());
            INSERT INTO oauth_grants (id, tenant_id, subject_id, grant_type, scopes, label, token_hash, created_at)
            VALUES (@grantId, @tenant, @subject, 'direct', ARRAY['*'], 'forged', @tokenHash, now());
            """,
            ("codeId", Guid.CreateVersion7()), ("grantId", Guid.CreateVersion7()), ("tenant", Fixture.TenantId),
            ("subject", remote.SubjectId), ("codeHash", HashUtils.Sha256Hex(code)), ("tokenHash", HashUtils.Sha256Hex(token)));

        using var browser = Fixture.CreateHttpClient("nocturne-api", "http");
        (await browser.PostAsJsonAsync("/api/auth/handoff", new { code })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var holder = AuthTestHelpers.CreateBearerClient(Fixture, token);
        (await holder.GetAsync("/api/v1/entries/current")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var scope = Fixture.Services.CreateScope();
        await FluentActions
            .Awaiting(() => scope.ServiceProvider.GetRequiredService<ISessionService>()
                .IssueSessionAsync(remote.SubjectId, new SessionContext(DeviceDescription: "integration-test")))
            .Should().ThrowAsync<RemoteAccountSessionException>();
        (await conn.ScalarAsync<long>("SELECT count(*) FROM refresh_tokens WHERE subject_id = @id;", ("id", remote.SubjectId))).Should().Be(0);
    }

    [Fact]
    public async Task Giving_a_remote_member_a_role_or_permission_that_runs_the_site_is_refused_with_the_reason()
    {
        await using var conn = await OpenPostgresAsync();
        var remote = await SeedRemoteMemberAsync(conn, "Promoted Follower", holdsEverything: false);
        using var owner = await OperatorSessionAsync(conn);
        var member = $"/api/v4/member-invites/members/{remote.MemberId}";
        var admin = await AuthTestHelpers.GetTenantRoleIdAsync(conn, Fixture.TenantId, RoleSeeds.Admin);
        var ownerRole = await AuthTestHelpers.GetTenantRoleIdAsync(conn, Fixture.TenantId, RoleSeeds.Owner);
        var caretaker = await AuthTestHelpers.GetTenantRoleIdAsync(conn, Fixture.TenantId, RoleSeeds.Caretaker);

        await ShouldRefuseAdministrationAsync(await owner.PutAsJsonAsync($"{member}/roles", new { roleIds = new[] { admin } }));
        await ShouldRefuseAdministrationAsync(await owner.PutAsJsonAsync($"{member}/roles", new { roleIds = new[] { ownerRole } }));
        await ShouldRefuseAdministrationAsync(await owner.PutAsJsonAsync(
            $"{member}/permissions", new { directPermissions = new[] { Scope.GlucoseRead, Scope.MembersManage } }));

        var given = await owner.PutAsJsonAsync($"{member}/roles", new { roleIds = new[] { caretaker } });
        given.IsSuccessStatusCode.Should().BeTrue(await given.Content.ReadAsStringAsync());
        var roles = await conn.ScalarInTenantAsync<string>(
            """
            SELECT coalesce(string_agg(r.slug, ',' ORDER BY r.slug), '')
              FROM tenant_member_roles mr JOIN tenant_roles r ON r.id = mr.tenant_role_id
             WHERE mr.tenant_member_id = @key;
            """, remote.MemberId);
        roles.Should().Be(RoleSeeds.Caretaker);
    }

    [Fact]
    public async Task Widening_a_role_a_remote_member_holds_to_run_the_site_is_refused_and_a_data_edit_is_not()
    {
        await using var conn = await OpenPostgresAsync();
        var remote = await SeedRemoteMemberAsync(conn, "Role Holding Follower", holdsEverything: false);
        using var owner = await OperatorSessionAsync(conn);
        var created = await owner.PostAsJsonAsync(
            "/api/v4/roles", new { name = $"Readers {Guid.NewGuid():N}"[..16], description = (string?)null, permissions = new[] { Scope.GlucoseRead } });
        var role = (await JsonAsync(created, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var given = await owner.PutAsJsonAsync($"/api/v4/member-invites/members/{remote.MemberId}/roles", new { roleIds = new[] { role } });
        given.IsSuccessStatusCode.Should().BeTrue(await given.Content.ReadAsStringAsync());

        await ShouldRefuseAdministrationAsync(await owner.PutAsJsonAsync(
            $"/api/v4/roles/{role}",
            new { name = "Readers", description = (string?)null, permissions = new[] { Scope.GlucoseRead, Scope.MembersManage, Scope.TenantSettings } }));

        (await conn.ScalarInTenantAsync<string>("SELECT permissions::text FROM tenant_roles WHERE id = @key;", role))
            .Should().Be($"[\"{Scope.GlucoseRead}\"]");
        var widened = await owner.PutAsJsonAsync(
            $"/api/v4/roles/{role}", new { name = "Readers", description = (string?)null, permissions = new[] { Scope.GlucoseRead, Scope.TreatmentsRead } });
        widened.StatusCode.Should().Be(HttpStatusCode.OK, await widened.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// A row that gives a remote account the owner role and full access, which no writer of this
    /// server makes: no reader of the membership acts on what it stores.
    /// </summary>
    [Fact]
    public async Task A_remote_member_whose_row_runs_the_site_anyway_is_told_of_no_request_and_can_be_limited()
    {
        await using var conn = await OpenPostgresAsync();
        var remote = await SeedRemoteMemberAsync(conn, "Forced Admin Follower", holdsEverything: true);
        var requester = Guid.CreateVersion7();
        await conn.ExecuteAsync(
            """
            INSERT INTO subjects (id, name, is_active, is_system_subject, created_at, updated_at, approval_status)
            VALUES (@id, 'Requesting Visitor', true, false, now(), now(), 'Approved');
            """,
            ("id", requester));
        var message = $"Let me follow {Guid.NewGuid():N}";

        // Filed as the access-request ceremony files it, through the host's request service.
        using (var scope = Fixture.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<ITenantAccessor>().SetTenant(
                new TenantContext(Fixture.TenantId, ApiIntegrationTestFixture.TenantSlug, "Integration", true, false));
            (await scope.ServiceProvider.GetRequiredService<IMembershipRequestService>()
                    .CreateRequestAsync(Fixture.TenantId, requester, message))
                .Success.Should().BeTrue();
        }

        const string told = "SELECT count(*) FROM in_app_notifications WHERE user_id = @user AND subtitle = @message;";
        await conn.PinTenantAsync(Fixture.TenantId);
        (await conn.ScalarAsync<long>(told, ("user", Fixture.OwnerSubjectId.ToString()), ("message", message)))
            .Should().Be(1, "an owner of this server decides the request");
        (await conn.ScalarAsync<long>(told, ("user", remote.SubjectId.ToString()), ("message", message)))
            .Should().Be(0);

        using var owner = await OperatorSessionAsync(conn);
        var limited = await owner.PutAsJsonAsync(
            $"/api/v4/member-invites/members/{remote.MemberId}/limit-to-24-hours", new { limitTo24Hours = true });
        limited.StatusCode.Should().Be(HttpStatusCode.NoContent, await limited.Content.ReadAsStringAsync());
        (await conn.ScalarInTenantAsync<bool>("SELECT limit_to_24_hours FROM tenant_members WHERE id = @key;", remote.MemberId))
            .Should().BeTrue();
    }

    /// <summary>
    /// The owner role and the platform-admin flag a remote account's rows hold anyway are not shown as
    /// held: not in its own session, and not in the site's member list.
    /// </summary>
    [Fact]
    public async Task A_remote_member_whose_row_runs_the_site_anyway_is_shown_holding_no_role_or_flag_that_does()
    {
        await using var conn = await OpenPostgresAsync();
        var remote = await SeedRemoteMemberAsync(conn, "Displayed Follower", holdsEverything: true);
        using var session = await UnawareSessionAsync(remote.SubjectId, Transport.Bearer);
        using var owner = await OperatorSessionAsync(conn);

        var roles = (await JsonAsync(await session.GetAsync("/api/auth/oidc/session"))).GetProperty("roles");
        var ownerRoles = (await JsonAsync(await owner.GetAsync("/api/auth/oidc/session"))).GetProperty("roles");
        var members = (await JsonAsync(await owner.GetAsync($"/api/v4/admin/tenants/{Fixture.TenantId}")))
            .GetProperty("members").EnumerateArray().ToList();

        roles.EnumerateArray().Should().BeEmpty();
        ownerRoles.EnumerateArray().Should().NotBeEmpty("the same read names an owner's role for an account of this server");
        members.Single(m => m.GetProperty("subjectId").GetGuid() == remote.SubjectId)
            .GetProperty("isPlatformAdmin").GetBoolean().Should().BeFalse();
        members.Single(m => m.GetProperty("subjectId").GetGuid() == Fixture.OwnerSubjectId)
            .GetProperty("isPlatformAdmin").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_remote_session_may_not_register_a_device_though_it_holds_the_device_scopes()
    {
        await using var conn = await OpenPostgresAsync();
        var remote = await SeedRemoteMemberAsync(conn, "Device Follower", holdsEverything: false);
        using var session = await UnawareSessionAsync(remote.SubjectId, Transport.Bearer);

        var scopes = (await JsonAsync(await session.GetAsync("/api/v4/me/permissions")))
            .GetProperty("scopes").EnumerateArray().Select(s => s.GetString()).ToList();
        var registered = await session.PostAsJsonAsync("/api/v4/client-devices", new { installId = "follower-phone", kind = "prelude" });

        scopes.Should().Contain([Scope.DeviceNotify, Scope.DeviceActuate]);
        registered.StatusCode.Should().Be(HttpStatusCode.Forbidden, await registered.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_remote_account_cannot_be_made_a_platform_admin()
    {
        await using var conn = await OpenPostgresAsync();
        var remote = await SeedRemoteMemberAsync(conn, "Would Be Admin", holdsEverything: false);
        using var operatorSession = await OperatorSessionAsync(conn);

        var promoted = await operatorSession.PutAsJsonAsync(
            $"/api/v4/admin/subjects/{remote.SubjectId}/platform-admin", new { isPlatformAdmin = true });

        promoted.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await conn.ScalarAsync<bool>("SELECT is_platform_admin FROM subjects WHERE id = @id;", ("id", remote.SubjectId)))
            .Should().BeFalse();
    }

    [Fact]
    public async Task The_member_list_names_a_remote_members_home_server()
    {
        await using var conn = await OpenPostgresAsync();
        var remote = await SeedRemoteMemberAsync(conn, "Listed Follower", holdsEverything: false);
        using var owner = await OperatorSessionAsync(conn);

        var members = (await JsonAsync(await owner.GetAsync("/api/v4/member-invites/members"))).EnumerateArray().ToList();

        var listed = members.Single(m => m.GetProperty("subjectId").GetGuid() == remote.SubjectId);
        listed.GetProperty("homeServer").GetString().Should().Be(remote.HomeServer);
        listed.GetProperty("hasConfirmedRecoveryEmail").ValueKind.Should().Be(JsonValueKind.Null);
        members.Where(m => m.GetProperty("subjectId").GetGuid() != remote.SubjectId)
            .Should().OnlyContain(m => m.GetProperty("homeServer").ValueKind == JsonValueKind.Null);
    }

    private sealed record RemoteMember(Guid SubjectId, Guid MemberId, string HomeServer);

    /// <summary>
    /// A remote account made by the one writer, with a membership written past the membership writer:
    /// the Viewer role, or with <paramref name="holdsEverything"/> the owner role, full access and the
    /// platform-admin flag, none of which the writer would give it.
    /// </summary>
    private async Task<RemoteMember> SeedRemoteMemberAsync(NpgsqlConnection conn, string name, bool holdsEverything)
    {
        var peer = Guid.CreateVersion7();
        var homeServer = $"https://home-{peer:N}.example";
        await conn.ExecuteAsync(
            "INSERT INTO peers (id, address, first_linked_at, protocol_versions) VALUES (@id, @address, now(), ARRAY[1]);",
            ("id", peer), ("address", homeServer));
        Guid subject;
        using (var scope = Fixture.Services.CreateScope())
        {
            subject = await scope.ServiceProvider.GetRequiredService<IRemoteAccountRepository>()
                .FindOrCreateAsync(peer, Guid.CreateVersion7(), name, CancellationToken.None);
        }

        if (holdsEverything)
            await conn.ExecuteAsync("UPDATE subjects SET is_platform_admin = true WHERE id = @id;", ("id", subject));
        return new RemoteMember(subject, await ForceMembershipAsync(conn, subject, holdsEverything), homeServer);
    }

    private async Task<Guid> SeedLocalMemberAsync(NpgsqlConnection conn, string name, bool holdsEverything)
    {
        var subject = Guid.CreateVersion7();
        await conn.ExecuteAsync(
            """
            INSERT INTO subjects (id, name, is_active, is_system_subject, created_at, updated_at, approval_status)
            VALUES (@id, @name, true, false, now(), now(), 'Approved');
            """,
            ("id", subject), ("name", name));
        await ForceMembershipAsync(conn, subject, holdsEverything);
        return subject;
    }

    private async Task<Guid> ForceMembershipAsync(NpgsqlConnection conn, Guid subject, bool holdsEverything)
    {
        var member = Guid.CreateVersion7();
        await conn.PinTenantAsync(Fixture.TenantId);
        var role = await AuthTestHelpers.GetTenantRoleIdAsync(
            conn, Fixture.TenantId, holdsEverything ? RoleSeeds.Owner : RoleSeeds.Viewer);
        await conn.ExecuteAsync(
            """
            INSERT INTO tenant_members (id, tenant_id, subject_id, direct_permissions, sys_created_at, sys_updated_at, limit_to_24_hours)
            VALUES (@member, @tenant, @subject, nullif(@permissions, '')::jsonb, now(), now(), false);
            INSERT INTO tenant_member_roles (id, tenant_member_id, tenant_role_id, sys_created_at)
            VALUES (@link, @member, @role, now());
            """,
            ("member", member), ("tenant", Fixture.TenantId), ("subject", subject), ("link", Guid.CreateVersion7()), ("role", role),
            ("permissions", holdsEverything ? """["*"]""" : ""));
        return member;
    }

    /// <summary>
    /// A session of the subject made as a path that never heard of a remote account would make it:
    /// the token service and the refresh-token store asked directly, with every claim a session
    /// token can carry.
    /// </summary>
    private async Task<HttpClient> UnawareSessionAsync(Guid subjectId, Transport transport)
    {
        using var scope = Fixture.Services.CreateScope();
        var sessionId = Guid.CreateVersion7().ToString("N");
        await scope.ServiceProvider.GetRequiredService<IRefreshTokenService>()
            .CreateRefreshTokenAsync(subjectId, sessionId, "unaware path");
        var accessToken = scope.ServiceProvider.GetRequiredService<IJwtService>().GenerateAccessToken(
            new SubjectInfo { Id = subjectId, Name = "Unaware" },
            permissions: ["*"], roles: ["admin", PlatformAdminCredentials.RoleName], sessionId);
        if (transport == Transport.Bearer)
            return AuthTestHelpers.CreateBearerClient(Fixture, accessToken);

        var cookie = scope.ServiceProvider.GetRequiredService<IOptions<OidcOptions>>().Value.Cookie.AccessTokenName;
        var client = Fixture.CreateHttpClient("nocturne-api", "http");
        client.DefaultRequestHeaders.Add("Cookie", $"{cookie}={accessToken}");
        return client;
    }

    /// <summary>The seeded tenant's owner, signed in and a platform admin.</summary>
    private async Task<HttpClient> OperatorSessionAsync(NpgsqlConnection conn)
    {
        await conn.ExecuteAsync("UPDATE subjects SET is_platform_admin = true WHERE id = @id;", ("id", Fixture.OwnerSubjectId));
        return AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, Fixture.OwnerSubjectId));
    }

    private static async Task ShouldRefuseAdministrationAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        JsonSerializer.Deserialize<JsonElement>(body).GetProperty("detail").GetString()
            .Should().Be(RemoteAccountAccessException.Detail);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, body);
        return JsonSerializer.Deserialize<JsonElement>(body);
    }
}
