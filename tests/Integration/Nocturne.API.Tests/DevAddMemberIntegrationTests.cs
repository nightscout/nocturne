using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Nocturne.API.Controllers.V4.DevOnly;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Models.Authorization;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// <see cref="DevAdminController.AddMember"/>: the member it adds signs in by the dev login as themselves, on the one
/// tenant and with the one role asked for.
/// </summary>
[Collection(ApiIntegrationShards.Eight)]
[Trait("Category", "Integration")]
public class DevAddMemberIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    [Theory]
    [InlineData(null, HttpStatusCode.OK)]
    [InlineData(RoleSeeds.Caretaker, HttpStatusCode.OK)]
    [InlineData("VIEWER", HttpStatusCode.Forbidden)]
    public async Task A_member_signs_in_as_themselves_with_the_role_asked_for(string? role, HttpStatusCode treatments)
    {
        var site = await SeedAsync();
        var username = $"{site.Slug} Dr & co";

        using var added = await AddAsync(
            site.TenantId, role is null ? new { username } : (object)new { username, role });
        added.StatusCode.Should().Be(HttpStatusCode.OK);
        var member = (await added.Content.ReadFromJsonAsync<DevAddMemberResponse>())!;

        member.TenantId.Should().Be(site.TenantId);
        member.SubjectId.Should().NotBe(site.OwnerId);
        member.Role.Should().Be(role?.ToLowerInvariant() ?? RoleSeeds.Caretaker);
        member.LoginLink.Should().EndWith($"&username={Uri.EscapeDataString(username)}");

        using var apex = Fixture.CreateApexClient();
        using var signedIn = await apex.PostAsJsonAsync(
            "/api/v4/dev-only/auth/login", new DevLoginRequest(site.Slug, username));
        var session = (await signedIn.Content.ReadFromJsonAsync<DevLoginResponse>())!;
        session.SubjectId.Should().Be(member.SubjectId);
        (await TreatmentsAsync(site.Slug, session.AccessToken)).Should().Be(treatments);
        (await TreatmentsAsync((await SeedAsync()).Slug, session.AccessToken))
            .Should().NotBe(HttpStatusCode.OK, "the membership is of one tenant");
    }

    [Fact]
    public async Task A_name_the_dev_login_could_not_tell_apart_an_unknown_role_or_tenant_and_no_name_add_no_one()
    {
        var site = await SeedAsync();

        using (var first = await AddAsync(site.TenantId, new { username = "Sam" }))
            first.StatusCode.Should().Be(HttpStatusCode.OK);
        using (var again = await AddAsync(site.TenantId, new { username = " sam " }))
            again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using (var owner = await AddAsync(site.TenantId, new { username = $"{site.Slug}-owner" }))
            owner.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using (var role = await AddAsync(site.TenantId, new { username = "Kim", role = "nurse" }))
        {
            role.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await role.Content.ReadAsStringAsync()).Should().Contain(RoleSeeds.Clinician, "the answer lists the roles there are");
        }
        using (var blank = await AddAsync(site.TenantId, new { username = "  " }))
            blank.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using (var tooLong = await AddAsync(site.TenantId, new { username = new string('k', 101) }))
            tooLong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using (var tenant = await AddAsync(Guid.NewGuid(), new { username = "Kim" }))
            tenant.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var apex = Fixture.CreateApexClient();
        using var kim = await apex.PostAsJsonAsync("/api/v4/dev-only/auth/login", new DevLoginRequest(site.Slug, "Kim"));
        kim.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private async Task<HttpResponseMessage> AddAsync(Guid tenantId, object body)
    {
        using var apex = Fixture.CreateApexClient();
        return await apex.PostAsJsonAsync($"/api/v4/dev-only/admin/tenants/{tenantId}/members", body);
    }

    private async Task<HttpStatusCode> TreatmentsAsync(string slug, string token)
    {
        using var client = Fixture.CreateApexClient();
        client.DefaultRequestHeaders.Host = Fixture.TenantHost.Replace(
            ApiIntegrationTestFixture.TenantSlug, slug, StringComparison.Ordinal);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.GetAsync("/api/v1/treatments.json?count=1");
        return response.StatusCode;
    }

    private async Task<(Guid TenantId, string Slug, Guid OwnerId)> SeedAsync()
    {
        using var apex = Fixture.CreateApexClient();
        var slug = $"member{Random.Shared.Next(1_000_000)}";
        using var response = await apex.PostAsJsonAsync(
            "/api/v4/dev-only/admin/seed-tenant", new DevSeedTenantRequest(slug, "Members", $"{slug}-owner"));
        response.EnsureSuccessStatusCode();
        var seeded = (await response.Content.ReadFromJsonAsync<DevSeedTenantResponse>())!;
        return (seeded.TenantId, slug, seeded.SubjectId);
    }
}
