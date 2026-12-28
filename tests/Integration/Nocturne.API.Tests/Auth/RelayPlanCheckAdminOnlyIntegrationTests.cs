using System.Net;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// The relay's "Check now" fetches a token from the relay, which spends this server's share of the
/// relay's limit on signed requests, so only a platform admin may press it: an anonymous caller and a
/// tenant's own owner are refused.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class RelayPlanCheckAdminOnlyIntegrationTests : ApiIntegrationTestBase
{
    private const string CheckEndpoint = "/api/v4/admin/relay/check";

    public RelayPlanCheckAdminOnlyIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Fact]
    public async Task An_anonymous_caller_is_refused()
    {
        using var client = Fixture.CreateHttpClient("nocturne-api", "http");

        (await client.PostAsync(CheckEndpoint, content: null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_tenant_owner_who_is_not_a_platform_admin_is_refused()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (ownerId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Relay Check Owner");
        await conn.ExecuteAsync("""
            INSERT INTO tenant_member_roles (id, tenant_member_id, tenant_role_id)
            SELECT gen_random_uuid(), id, @roleId FROM tenant_members WHERE tenant_id = @tenantId AND subject_id = @subjectId;
            """,
            ("roleId", await AuthTestHelpers.GetTenantRoleIdAsync(conn, tenantId, "owner")),
            ("tenantId", tenantId), ("subjectId", ownerId));
        using var client = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, ownerId));

        (await client.PostAsync(CheckEndpoint, content: null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_platform_admin_is_answered_with_the_outcome_and_the_status()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (adminId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Relay Check Admin");
        await conn.ExecuteAsync("UPDATE subjects SET is_platform_admin = true WHERE id = @id;", ("id", adminId));
        using var client = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, adminId));

        var response = await client.PostAsync(CheckEndpoint, content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("outcome").GetString().Should().Be("not_connected", "this server never connected to the relay");
        body.RootElement.GetProperty("status").GetProperty("phase").GetString().Should().Be("not_connected");
    }
}
