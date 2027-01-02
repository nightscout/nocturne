// Target project: tests/Integration/Nocturne.API.Tests (put in Auth/)
using System.Net.Http.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Authorization;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>One person who belongs to two tenants stores the same coach mark on both.</summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class TenancyCoachMarkSecondTenantTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    [Fact]
    public async Task A_mark_seen_on_one_site_can_be_stored_on_another()
    {
        await using var conn = await OpenPostgresAsync();
        var (subject, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, Fixture.TenantId, "Two Sites", [Scope.GlucoseRead]);
        var second = await AuthTestHelpers.SeedTenantAsync(Fixture, "second-site", "Second");
        // A tenant nobody can sign in to answers only with the setup gate, so it gets an owner with a passkey.
        await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, second, "Second Owner");
        await conn.ExecuteAsync("""
            INSERT INTO tenant_members (id, tenant_id, subject_id, direct_permissions, sys_created_at, sys_updated_at, limit_to_24_hours)
            VALUES (gen_random_uuid(), @tenant, @subject, '["glucose.read"]'::jsonb, now(), now(), false);
            """, ("tenant", second), ("subject", subject));
        var token = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subject);
        using var onFirst = AuthTestHelpers.CreateBearerClient(Fixture, token);
        using var onSecond = AuthTestHelpers.CreateTenantBearerClient(
            Fixture, "second-site", AuthTestHelpers.GetBaseDomain(ApiClient), token);

        var first = await onFirst.PatchAsJsonAsync("/api/v4/coach-marks/tour.step", new { status = "completed" });
        first.IsSuccessStatusCode.Should().BeTrue(await first.Content.ReadAsStringAsync());
        var again = await onSecond.PatchAsJsonAsync("/api/v4/coach-marks/tour.step", new { status = "completed" });

        again.IsSuccessStatusCode.Should().BeTrue(await again.Content.ReadAsStringAsync());
    }
}
