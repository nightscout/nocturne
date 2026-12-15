using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// A platform admin's own session reaches the platform-admin endpoints, and a member who is not a
/// platform admin is refused on each.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class PlatformAdminSessionIntegrationTests : ApiIntegrationTestBase
{
    private Guid _tenantId;
    private Guid _admin;
    private Guid _member;

    public PlatformAdminSessionIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        await using var conn = await OpenPostgresAsync();
        _tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        (_admin, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, _tenantId, "Session Platform Admin");
        (_member, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, _tenantId, "Session Plain Member");
        await conn.ExecuteAsync("UPDATE subjects SET is_platform_admin = true WHERE id = @id;", ("id", _admin));
    }

    public override async Task DisposeAsync()
    {
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.ExecuteAsync("UPDATE subjects SET is_platform_admin = false WHERE id = @id;", ("id", _admin));
        }

        await base.DisposeAsync();
    }

    [Fact]
    public async Task A_platform_admins_session_mints_a_direct_grant_on_a_tenant_and_a_plain_members_is_refused()
    {
        var path = $"/api/v4/admin/tenants/{_tenantId}/direct-grants";
        object Body() => new { subjectId = _member, label = "session", scopes = new[] { "glucose.read" } };

        var asAdmin = await SendAsync(_admin, c => c.PostAsJsonAsync(path, Body()));
        var asMember = await SendAsync(_member, c => c.PostAsJsonAsync(path, Body()));

        asAdmin.Should().Be(HttpStatusCode.OK);
        asMember.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_platform_admins_session_makes_a_subject_a_platform_admin_and_a_plain_members_is_refused()
    {
        var path = $"/api/v4/admin/subjects/{_admin}/platform-admin";
        object Body() => new { isPlatformAdmin = true };

        var asMember = await SendAsync(_member, c => c.PutAsJsonAsync(path, Body()));
        var asAdmin = await SendAsync(_admin, c => c.PutAsJsonAsync(path, Body()));

        asMember.Should().Be(HttpStatusCode.Forbidden);
        asAdmin.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_platform_admins_session_reaches_the_platform_access_lookup_and_a_plain_members_is_refused()
    {
        var path = $"/api/auth/platform-access?tenant=session-{Guid.NewGuid():N}";

        var asAdmin = await SendAsync(_admin, c => c.GetAsync(path));
        var asMember = await SendAsync(_member, c => c.GetAsync(path));

        asMember.Should().Be(HttpStatusCode.Forbidden);
        asAdmin.Should().NotBe(HttpStatusCode.Forbidden);
        asAdmin.Should().Be(HttpStatusCode.NotFound, "a platform admin passes the check and reaches the slug lookup");
    }

    private async Task<HttpStatusCode> SendAsync(Guid subjectId, Func<HttpClient, Task<HttpResponseMessage>> send)
    {
        using var client = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId));
        using var response = await send(client);
        return response.StatusCode;
    }
}
