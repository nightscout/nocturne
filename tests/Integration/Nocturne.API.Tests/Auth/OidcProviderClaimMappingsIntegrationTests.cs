using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>
/// A sign-in provider has no claim mappings of its own: a client that sends them is answered as if it had
/// not. The claim mappings of a plain OAuth2 provider, which its sign-in reads, are kept.
/// </summary>
[Collection(ApiIntegrationShards.Four)]
[Trait("Category", "Integration")]
public class OidcProviderClaimMappingsIntegrationTests : ApiIntegrationTestBase
{
    private const string Endpoint = "/api/v4/admin/oidc-providers";

    private readonly string _issuer = $"https://mappings-{Guid.NewGuid():N}.example";

    public OidcProviderClaimMappingsIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public override async Task DisposeAsync()
    {
        await using (var conn = await OpenPostgresAsync())
            await conn.ExecuteAsync("DELETE FROM oidc_providers WHERE issuer_url = @issuer;", ("issuer", _issuer));
        await base.DisposeAsync();
    }

    [Fact]
    public async Task Sent_claim_mappings_are_ignored_and_those_of_the_OAuth2_settings_are_kept()
    {
        using var client = await PlatformAdminAsync();

        var created = await ReadAsync(
            await client.PostAsJsonAsync(Endpoint, Provider("Created", "login")), HttpStatusCode.Created);
        var path = $"{Endpoint}/{created.GetProperty("id").GetGuid()}";
        ShouldBe(created, "Created", "login");
        ShouldBe(await ReadAsync(await client.GetAsync(path), HttpStatusCode.OK), "Created", "login");

        var updated = await ReadAsync(
            await client.PutAsJsonAsync(path, Provider("Updated", "nickname")), HttpStatusCode.OK);
        ShouldBe(updated, "Updated", "nickname");
        ShouldBe(await ReadAsync(await client.GetAsync(path), HttpStatusCode.OK), "Updated", "nickname");
    }

    private JsonObject Provider(string name, string nameClaim) => new()
    {
        ["name"] = name,
        ["issuerUrl"] = _issuer,
        ["clientId"] = $"client-{name}",
        ["scopes"] = new JsonArray("read:user"),
        ["claimMappings"] = new JsonObject { ["name"] = "display_name" },
        ["defaultRoles"] = new JsonArray("denied"),
        ["isEnabled"] = false,
        ["displayOrder"] = 7,
        ["providerType"] = "OAuth2",
        ["oAuth2"] = new JsonObject
        {
            ["authorizationEndpoint"] = $"{_issuer}/authorize",
            ["tokenEndpoint"] = $"{_issuer}/token",
            ["userInfoEndpoint"] = $"{_issuer}/user",
            ["claimMappings"] = new JsonObject { ["sub"] = "id", ["name"] = nameClaim },
        },
    };

    private void ShouldBe(JsonElement provider, string name, string nameClaim)
    {
        provider.TryGetProperty("claimMappings", out _).Should().BeFalse();
        provider.GetProperty("name").GetString().Should().Be(name);
        provider.GetProperty("issuerUrl").GetString().Should().Be(_issuer);
        provider.GetProperty("clientId").GetString().Should().Be($"client-{name}");
        provider.GetProperty("scopes").EnumerateArray().Select(s => s.GetString()).Should().Equal("read:user");
        provider.GetProperty("defaultRoles").EnumerateArray().Select(r => r.GetString()).Should().Equal("denied");
        provider.GetProperty("isEnabled").GetBoolean().Should().BeFalse();
        provider.GetProperty("displayOrder").GetInt32().Should().Be(7);
        provider.GetProperty("oAuth2").GetProperty("claimMappings").EnumerateObject()
            .ToDictionary(claim => claim.Name, claim => claim.Value.GetString())
            .Should().Equal(new Dictionary<string, string?> { ["sub"] = "id", ["name"] = nameClaim });
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(expected, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private async Task<HttpClient> PlatformAdminAsync()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (adminId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "Provider Admin");
        await conn.ExecuteAsync("UPDATE subjects SET is_platform_admin = true WHERE id = @id;", ("id", adminId));
        return AuthTestHelpers.CreateBearerClient(Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, adminId));
    }
}
