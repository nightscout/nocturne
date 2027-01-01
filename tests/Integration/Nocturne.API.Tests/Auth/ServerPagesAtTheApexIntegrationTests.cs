using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// A platform administrator's session works the server's own pages on the address that names no site, and an
/// access request is answered for the site it was made on, whichever address the answer comes from.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class ServerPagesAtTheApexIntegrationTests : ApiIntegrationTestBase
{
    private readonly string _run = Guid.NewGuid().ToString("N")[..8];
    private Guid _ben;
    private Guid _mia;
    private Guid _admin;

    public ServerPagesAtTheApexIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private string BenSlug => $"ben-{_run}";

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        _ben = await AuthTestHelpers.SeedTenantAsync(Fixture, BenSlug, "Ben");
        _mia = await AuthTestHelpers.SeedTenantAsync(Fixture, $"mia-{_run}", "Mia");
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(_ben);
        (_admin, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, _ben, $"Alex {_run}");
        await conn.ExecuteAsync("UPDATE subjects SET is_platform_admin = true WHERE id = @id;", ("id", _admin));
    }

    public override async Task DisposeAsync()
    {
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.ExecuteAsync("UPDATE subjects SET is_platform_admin = false WHERE id = @id;", ("id", _admin));
            await conn.ExecuteAsync("DELETE FROM tenants WHERE id = ANY(@ids);", ("ids", new[] { _ben, _mia }));
        }

        await base.DisposeAsync();
    }

    [Theory]
    [InlineData("/api/v4/admin/access-requests")]
    [InlineData("/api/v4/admin/database-capacity")]
    [InlineData("/api/v4/admin/jobs")]
    [InlineData("/api/v4/admin/oidc-providers")]
    [InlineData("/api/v4/admin/oidc-providers/config-managed")]
    [InlineData("/api/v4/admin/platform-settings")]
    [InlineData("/api/v4/admin/relay")]
    [InlineData("/api/v4/admin/telemetry/usage-report")]
    [InlineData("/api/v4/admin/tenant-invites")]
    [InlineData("/api/v4/admin/platform-policy")]
    [InlineData("/api/v4/admin/tenants")]
    [InlineData("/api/v4/platform/transition-status")]
    [InlineData("/api/v4/me/tenants/validate-slug?slug=a-free-name")]
    public async Task Each_read_of_the_server_pages_is_answered_at_the_apex(string path)
    {
        using var client = await AtTheApexAsync();

        (await client.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_connectors_of_a_site_are_read_at_the_apex()
    {
        using var client = await AtTheApexAsync();

        (await client.GetAsync($"/api/v4/admin/connectors/{_mia}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_person_who_is_no_platform_administrator_is_refused_at_the_apex()
    {
        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(_ben);
        var (plain, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, _ben, $"Plain {_run}");
        using var client = Fixture.CreateApexClient();
        client.DefaultRequestHeaders.Authorization =
            new("Bearer", await AuthTestHelpers.IssueSessionTokenAsync(Fixture, plain));

        (await client.GetAsync("/api/v4/admin/access-requests")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync("/api/v4/admin/oidc-providers")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_request_for_one_site_is_approved_into_it_from_the_apex_and_from_another_site(bool atTheApex)
    {
        await using var conn = await OpenPostgresAsync();
        var lee = await SeedRequestAsync(conn, _mia);
        using var client = atTheApex ? await AtTheApexAsync() : await AtBenAsync();

        var listed = (await client.GetFromJsonAsync<JsonElement>("/api/v4/admin/access-requests")).EnumerateArray()
            .Single(r => r.GetProperty("subjectId").GetGuid() == lee);
        listed.GetProperty("siteId").GetGuid().Should().Be(_mia);
        listed.GetProperty("siteName").GetString().Should().Be("Mia");

        var options = await client.GetFromJsonAsync<JsonElement>($"/api/v4/admin/access-requests/{lee}/roles");
        options.GetProperty("dataOnly").GetBoolean().Should().BeTrue("Alex has access to Ben's site, not to Mia's");
        await conn.PinTenantAsync(_mia);
        var viewer = await AuthTestHelpers.GetTenantRoleIdAsync(conn, _mia, RoleSeeds.Viewer);
        var admin = await AuthTestHelpers.GetTenantRoleIdAsync(conn, _mia, RoleSeeds.Admin);
        var roles = options.GetProperty("roles").EnumerateArray()
            .ToDictionary(r => r.GetProperty("id").GetGuid(), r => r.GetProperty("canGrant").GetBoolean());
        roles[viewer].Should().BeTrue();
        roles[admin].Should().BeFalse();

        (await ApproveAsync(client, lee, new { roleIds = new[] { admin } })).Should().Be(HttpStatusCode.Forbidden);
        (await ApproveAsync(client, lee, new { roleIds = new[] { viewer }, tenantId = _ben })).Should().Be(HttpStatusCode.Conflict);
        (await MembershipsAsync(conn, lee)).Should().BeEmpty();

        (await ApproveAsync(client, lee, new { roleIds = new[] { viewer } })).Should().Be(HttpStatusCode.OK);

        (await MembershipsAsync(conn, lee)).Should().Equal(_mia);
    }

    [Fact]
    public async Task An_owner_of_the_site_gives_a_role_that_runs_it_from_the_apex()
    {
        await using var conn = await OpenPostgresAsync();
        var lee = await SeedRequestAsync(conn, _ben);
        await conn.PinTenantAsync(_ben);
        var admin = await AuthTestHelpers.GetTenantRoleIdAsync(conn, _ben, RoleSeeds.Admin);
        using var client = await AtTheApexAsync();

        (await ApproveAsync(client, lee, new { roleIds = new[] { admin } })).Should().Be(HttpStatusCode.OK);

        (await MembershipsAsync(conn, lee)).Should().Equal(_ben);
    }

    [Fact]
    public async Task A_request_that_kept_no_site_takes_that_of_its_pending_row_and_otherwise_needs_one()
    {
        await using var conn = await OpenPostgresAsync();
        var filed = await SeedRequestAsync(conn, site: null);
        var unknown = await SeedRequestAsync(conn, site: null);
        await conn.PinTenantAsync(_mia);
        await conn.ExecuteAsync(
            """
            INSERT INTO membership_requests (id, tenant_id, subject_id, status, created_at)
            VALUES (gen_random_uuid(), @tenant, @subject, 'pending', now());
            """,
            ("tenant", _mia), ("subject", filed));
        using var client = await AtTheApexAsync();
        var glucose = new { directPermissions = new[] { Scope.GlucoseRead } };

        (await ApproveAsync(client, filed, glucose)).Should().Be(HttpStatusCode.OK);
        (await ApproveAsync(client, unknown, glucose)).Should().Be(HttpStatusCode.BadRequest);
        (await ApproveAsync(client, unknown, new { glucose.directPermissions, tenantId = _ben })).Should().Be(HttpStatusCode.OK);

        (await MembershipsAsync(conn, filed)).Should().Equal(_mia);
        (await MembershipsAsync(conn, unknown)).Should().Equal(_ben);
    }

    [Fact]
    public async Task A_provider_request_that_still_names_default_roles_works_and_its_answer_has_none()
    {
        using var client = await AtTheApexAsync();

        using var created = await client.PostAsJsonAsync("/api/v4/admin/oidc-providers", new
        {
            name = $"Old client {_run}", issuerUrl = $"https://old-{_run}.example", clientId = "c", isEnabled = false,
            defaultRoles = new[] { "admin" },
        });

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var provider = await created.Content.ReadFromJsonAsync<JsonElement>();
        provider.TryGetProperty("defaultRoles", out _).Should().BeFalse();
        var id = provider.GetProperty("id").GetGuid();
        await using var conn = await OpenPostgresAsync();
        (await conn.ScalarAsync<string>("SELECT default_roles::text FROM oidc_providers WHERE id = @id;", ("id", id)))
            .Should().Be("[]", "an older version beside this one reads the column");
        (await client.DeleteAsync($"/api/v4/admin/oidc-providers/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private async Task<HttpClient> AtTheApexAsync()
    {
        var client = Fixture.CreateApexClient();
        client.DefaultRequestHeaders.Authorization =
            new("Bearer", await AuthTestHelpers.IssueSessionTokenAsync(Fixture, _admin));
        return client;
    }

    private async Task<HttpClient> AtBenAsync() =>
        AuthTestHelpers.CreateTenantBearerClient(
            Fixture, BenSlug, AuthTestHelpers.GetBaseDomain(ApiClient), await AuthTestHelpers.IssueSessionTokenAsync(Fixture, _admin));

    private static async Task<HttpStatusCode> ApproveAsync(HttpClient client, Guid subject, object body)
    {
        using var response = await client.PostAsJsonAsync($"/api/v4/admin/access-requests/{subject}/approve", body);
        return response.StatusCode;
    }

    private async Task<Guid> SeedRequestAsync(NpgsqlConnection conn, Guid? site)
    {
        var id = Guid.CreateVersion7();
        await conn.ExecuteAsync(
            """
            INSERT INTO subjects (id, name, is_active, is_system_subject, created_at, updated_at, approval_status, access_request_tenant_id)
            VALUES (@id, @name, false, false, now(), now(), 'Pending', @site);
            """,
            ("id", id), ("name", $"Lee {id:N}"), ("site", (object?)site ?? DBNull.Value));
        await conn.ExecuteAsync(
            """
            INSERT INTO passkey_credentials (id, subject_id, credential_id, public_key, sign_count, transports, created_at)
            VALUES (gen_random_uuid(), @subject, @credential, @credential, 0, '{}', now());
            """,
            ("subject", id), ("credential", id.ToByteArray()));
        return id;
    }

    private async Task<List<Guid>> MembershipsAsync(NpgsqlConnection conn, Guid subject)
    {
        var found = new List<Guid>();
        foreach (var tenant in new[] { _ben, _mia })
        {
            await conn.PinTenantAsync(tenant);
            if (await conn.ScalarAsync<long>(
                    "SELECT count(*) FROM tenant_members WHERE tenant_id = @tenant AND subject_id = @subject;",
                    ("tenant", tenant), ("subject", subject)) > 0)
                found.Add(tenant);
        }

        return found;
    }
}
