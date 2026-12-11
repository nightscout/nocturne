using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// A connector's raw response capture is the instance operator's alone: a tenant's own owner and an
/// anonymous caller are refused every endpoint, and the operator's arming and downloads are audited
/// while the captures themselves stay out of the database.
/// </summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class ConnectorCaptureOperatorOnlyIntegrationTests : ApiIntegrationTestBase
{
    private const string Connector = "carelink";
    private const string BodyMarker = "capture-body-marker-4834";

    public ConnectorCaptureOperatorOnlyIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public enum Caller
    {
        Anonymous,
        TenantOwner,
    }

    [Theory]
    [InlineData(Caller.Anonymous)]
    [InlineData(Caller.TenantOwner)]
    public async Task Every_capture_endpoint_refuses_a_caller_who_is_not_the_operator(Caller caller)
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var capture = Store.Add(tenantId, Connector, "GET", "https://carelink.example/", 200, null, "{}");
        using var client = caller == Caller.Anonymous
            ? Fixture.CreateHttpClient("nocturne-api", "http")
            : AuthTestHelpers.CreateBearerClient(
                Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, await OwnerAsync(conn, tenantId)));

        var expected = caller == Caller.Anonymous ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden;
        var root = Root(tenantId);

        (await client.PostAsJsonAsync($"{root}/arm", new { maxResponses = 1 })).StatusCode.Should().Be(expected);
        (await client.DeleteAsync($"{root}/arm")).StatusCode.Should().Be(expected);
        (await client.GetAsync(root)).StatusCode.Should().Be(expected);
        (await client.GetAsync($"{root}/{capture.Id}")).StatusCode.Should().Be(expected);
        (await client.DeleteAsync(root)).StatusCode.Should().Be(expected);

        Store.GetArm(tenantId, Connector).Should().BeNull();
        Store.Get(tenantId, Connector, capture.Id).Should().NotBeNull();
    }

    [Fact]
    public async Task The_operator_arms_and_downloads_with_an_audit_row_each_and_the_body_stays_out_of_the_database()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (operatorId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Capture Operator");
        await conn.ExecuteAsync("UPDATE subjects SET is_platform_admin = true WHERE id = @id;", ("id", operatorId));
        using var client = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, operatorId));
        var root = Root(tenantId);

        var armed = await client.PostAsJsonAsync($"{root}/arm", new { maxResponses = 2 });
        armed.StatusCode.Should().Be(HttpStatusCode.OK, await armed.Content.ReadAsStringAsync());

        var capture = Store.Add(
            tenantId, Connector, "GET", "https://carelink.example/", 200, "application/json", $"{{\"note\":\"{BodyMarker}\"}}");
        var downloaded = await client.GetAsync($"{root}/{capture.Id}");
        downloaded.StatusCode.Should().Be(HttpStatusCode.OK);
        (await downloaded.Content.ReadAsStringAsync()).Should().Contain(BodyMarker);

        (await client.GetAsync($"{root}/{Guid.CreateVersion7()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync(root)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.DeleteAsync($"{root}/arm")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var withDefaults = await client.PostAsync($"{root}/arm", content: null);
        withDefaults.StatusCode.Should().Be(HttpStatusCode.OK, await withDefaults.Content.ReadAsStringAsync());
        (await client.DeleteAsync($"{root}/arm")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await AuditRowsAsync(conn, AuthAuditEventType.ConnectorCaptureArmed, operatorId, tenantId)).Should().Be(2);
        (await AuditRowsAsync(conn, AuthAuditEventType.ConnectorCaptureDownloaded, operatorId, tenantId)).Should().Be(1);
        (await conn.ScalarAsync<long>(
            "SELECT count(*) FROM auth_audit_log WHERE details::text LIKE @marker",
            ("marker", $"%{BodyMarker}%"))).Should().Be(0);
    }

    private ConnectorResponseCaptureStore Store => Fixture.Services.GetRequiredService<ConnectorResponseCaptureStore>();

    private static string Root(Guid tenantId) => $"/api/v4/admin/connectors/{tenantId}/{Connector}/captures";

    private static Task<long> AuditRowsAsync(NpgsqlConnection conn, string eventType, Guid operatorId, Guid tenantId) =>
        conn.ScalarAsync<long>(
            "SELECT count(*) FROM auth_audit_log WHERE event_type = @type AND actor_subject_id = @actor " +
            "AND tenant_id = @tenant AND details->>'connector' = @connector",
            ("type", eventType), ("actor", operatorId), ("tenant", tenantId), ("connector", Connector));

    /// <summary>A member holding the tenant's owner role, who is not a platform admin.</summary>
    private static async Task<Guid> OwnerAsync(NpgsqlConnection conn, Guid tenantId)
    {
        var (ownerId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Capture Tenant Owner");
        await conn.ExecuteAsync("""
            INSERT INTO tenant_member_roles (id, tenant_member_id, tenant_role_id)
            SELECT gen_random_uuid(), id, @roleId FROM tenant_members WHERE tenant_id = @tenantId AND subject_id = @subjectId;
            """,
            ("roleId", await AuthTestHelpers.GetTenantRoleIdAsync(conn, tenantId, "owner")),
            ("tenantId", tenantId), ("subjectId", ownerId));
        return ownerId;
    }
}
