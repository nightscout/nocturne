using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Authorization;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// Integration tests for the bare-host access contract.
///
/// As of the public-share-link feature, the bare tenant host ({slug}.{baseDomain}) is
/// <b>login-only</b>: assigning the Public system subject a read role no longer opens the bare
/// host to anonymous callers. Anonymous read is served exclusively via the rotatable share host
/// ({token}.share.{baseDomain}); its positive paths (read works, 24-hour limit, read-only,
/// unknown-token 404, rotation) are covered by the share-host integration suite added with the
/// management API/web phases, plus the AuthenticationMiddleware/TenantResolution unit tests.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class PublicAccessIntegrationTests : ApiIntegrationTestBase
{
    private Guid _tenantId;
    private Guid _adminId;
    private string _accessToken = null!;
    private HttpClient? _sharer;

    public PublicAccessIntegrationTests(
        ApiIntegrationTestFixture fixture,
        ITestOutputHelper output)
        : base(fixture, output) { }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        // Provision the tenant
        using var client = CreateAuthenticatedClient();
        var response = await client.GetAsync("/api/v1/status");
        response.StatusCode.Should().Be(HttpStatusCode.OK, "tenant provisioning request should succeed");

        // Seed an admin subject for managing public access
        await using var conn = await OpenPostgresAsync();

        _tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        (_adminId, _accessToken) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, _tenantId, "Public Access Admin");

        Log($"Seeded tenant {_tenantId}");
    }

    public override async Task DisposeAsync()
    {
        if (_sharer is not null)
        {
            using var disable = await _sharer.DeleteAsync("/api/v4/share");
            disable.EnsureSuccessStatusCode();
            _sharer.Dispose();
        }

        await base.DisposeAsync();
    }

    [Fact]
    public async Task NoPublicRole_NoAuth_Returns401()
    {
        // Default state: Public subject has no roles assigned.
        var response = await ApiClient.GetAsync("/api/v1/entries/current");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task PublicRoleAssigned_BareHost_StillReturns401()
    {
        // New contract: even with the Public subject holding a read role, the bare host is
        // login-only. Anonymous read is only served via the {token}.share host.
        await EnablePublicAccessAsync();

        var response = await ApiClient.GetAsync("/api/v1/entries/current");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "the bare host no longer serves public read — that moved to the share host");
    }

    [Fact]
    public async Task AnonymousWrite_BareHost_IsDenied()
    {
        await EnablePublicAccessAsync();

        var entry = new[]
        {
            new
            {
                type = "sgv",
                sgv = 120,
                direction = "Flat",
                date = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                dateString = DateTime.UtcNow.ToString("o"),
            }
        };

        var response = await ApiClient.PostAsJsonAsync("/api/v1/entries", entry);

        response.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AnonymousAdmin_BareHost_IsDenied()
    {
        await EnablePublicAccessAsync();

        var response = await ApiClient.GetAsync("/api/v2/authorization/subjects");

        response.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RootInfoPage_NoAuth_Returns401()
    {
        // The root info page embeds the tenant's latest entry (sgv/mbg/direction), so it
        // follows the same login-only contract as every other bare-host read.
        var response = await ApiClient.GetAsync("/");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RootInfoPage_AuthenticatedMember_Returns200()
    {
        using var client = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);

        var response = await client.GetAsync("/");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    #region Helpers

    /// <summary>Turns the share link on, which only a signed-in person may do, and gives the Public member a role.</summary>
    private async Task EnablePublicAccessAsync()
    {
        _sharer = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, _adminId));
        using (var enabled = await _sharer.PostAsync("/api/v4/share/rotate", null))
            enabled.EnsureSuccessStatusCode();

        var (publicMemberId, readableRoleId) = await GetPublicMemberAndReadableRoleAsync();

        using var adminClient = AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, _accessToken);
        var response = await adminClient.PutAsJsonAsync(
            $"/api/v4/member-invites/members/{publicMemberId}/roles",
            new { roleIds = new[] { readableRoleId } });
        response.EnsureSuccessStatusCode();

        await Task.Delay(200); // Allow cache eviction to propagate
    }

    private async Task<(Guid PublicMemberId, Guid ReadableRoleId)> GetPublicMemberAndReadableRoleAsync()
    {
        await using var conn = await OpenPostgresAsync();

        var publicMemberId = await AuthTestHelpers.GetPublicMemberIdAsync(conn, _tenantId);
        var readableRoleId = await AuthTestHelpers.GetTenantRoleIdAsync(conn, _tenantId, RoleSeeds.Viewer);

        return (publicMemberId, readableRoleId);
    }

    #endregion
}
