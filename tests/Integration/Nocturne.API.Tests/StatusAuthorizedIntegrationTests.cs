using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// <c>status.json?token=</c> answers <c>authorized</c> from the same exchange as
/// <c>/api/v2/authorization/request</c>, in the host's tenant only, and never from a cache.
/// </summary>
[Collection(ApiIntegrationShards.Six)]
[Trait("Category", "Integration")]
public class StatusAuthorizedIntegrationTests : ApiIntegrationTestBase
{
    private Guid _tenantId;
    private Guid _subjectId;
    private string _token = null!;

    public StatusAuthorizedIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        using var client = CreateAuthenticatedClient();
        (await client.GetAsync("/api/v1/status")).StatusCode.Should().Be(HttpStatusCode.OK);

        await using var conn = await OpenPostgresAsync();
        _tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        (_subjectId, _token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, _tenantId, "Status Dashboard");
    }

    [Fact]
    public async Task AValidToken_AnswersTheJwtTheV2ExchangeIssues()
    {
        using var anonymous = Anonymous();

        var status = await anonymous.GetAsync($"/api/v1/status.json?token={_token}");
        var exchange = await anonymous.GetAsync($"/api/v2/authorization/request/{_token}");

        var statusBody = await status.Content.ReadAsStringAsync();
        var exchangeBody = await exchange.Content.ReadAsStringAsync();
        status.StatusCode.Should().Be(HttpStatusCode.OK, statusBody);
        exchange.StatusCode.Should().Be(HttpStatusCode.OK, exchangeBody);

        var authorized = JsonSerializer.Deserialize<JsonElement>(statusBody).GetProperty("authorized");
        var exchanged = JsonSerializer.Deserialize<JsonElement>(exchangeBody);

        authorized.GetProperty("sub").GetString().Should().Be("Status Dashboard");
        authorized.GetProperty("sub").GetString().Should().Be(exchanged.GetProperty("sub").GetString());
        authorized.GetProperty("permissionGroups").GetRawText()
            .Should().Be(exchanged.GetProperty("permissionGroups").GetRawText())
            .And.Be("""[["*"]]""");
        authorized.GetProperty("iat").GetInt64().Should().BeGreaterThan(0);
        authorized.GetProperty("exp").GetInt64().Should().BeGreaterThan(authorized.GetProperty("iat").GetInt64());

        IdentityClaims(authorized.GetProperty("token").GetString()!)
            .Should().Equal(IdentityClaims(exchanged.GetProperty("token").GetString()!));
    }

    [Fact]
    public async Task AValidToken_IsMarkedNoStore()
    {
        using var anonymous = Anonymous();

        var status = await anonymous.GetAsync($"/api/v1/status.json?token={_token}");

        status.StatusCode.Should().Be(HttpStatusCode.OK);
        status.Headers.CacheControl!.NoStore.Should().BeTrue();
        status.Headers.CacheControl.Public.Should().BeFalse();
    }

    /// <summary>
    /// A stored response would still carry the JWT once the grant is revoked, and would answer a
    /// token-less request on the same path with it if the key ignored the query.
    /// </summary>
    [Fact]
    public async Task AnAuthorizedResponse_IsNotServedAgainFromACache()
    {
        using var anonymous = Anonymous();
        var url = $"/api/v1/status.json?token={_token}";

        (await AuthorizedAsync(anonymous, url)).ValueKind.Should().Be(JsonValueKind.Object);
        (await AuthorizedAsync(anonymous, "/api/v1/status.json")).ValueKind.Should().Be(JsonValueKind.Null);

        await using (var conn = await OpenPostgresAsync())
        {
            await conn.PinTenantAsync(_tenantId);
            await conn.ExecuteAsync("UPDATE oauth_grants SET revoked_at = now() WHERE subject_id = @subject;", ("subject", _subjectId));
        }

        await ShouldBeRefusedAsync(anonymous, url);
    }

    [Fact]
    public async Task AnExpiredToken_IsRefused()
    {
        await using (var conn = await OpenPostgresAsync())
        {
            await conn.PinTenantAsync(_tenantId);
            await conn.ExecuteAsync("UPDATE oauth_grants SET expires_at = now() - interval '1 minute' WHERE subject_id = @subject;", ("subject", _subjectId));
        }

        using var anonymous = Anonymous();
        await ShouldBeRefusedAsync(anonymous, $"/api/v1/status.json?token={_token}");
        await ShouldBeRefusedAsync(anonymous, $"/api/v2/status.json?token={_token}");
    }

    [Theory]
    [InlineData("?token=not-a-token", null, null)]
    [InlineData("?secret=not-a-secret", null, null)]
    [InlineData("", "api-secret", "not-a-secret")]
    [InlineData("", "Authorization", "Bearer not-a-token")]
    [InlineData("?token=", null, null)]
    [InlineData("?token=%20", null, null)]
    [InlineData("?secret=", null, null)]
    [InlineData("", "api-secret", "")]
    [InlineData("", "api_secret", "")]
    [InlineData("", "Authorization", "Bearer ")]
    public async Task ARefusedOrEmptyCredential_Answers401(string query, string? header, string? value)
    {
        using var anonymous = Anonymous();
        if (header is not null)
            anonymous.DefaultRequestHeaders.TryAddWithoutValidation(header, value);

        await ShouldBeRefusedAsync(anonymous, "/api/v1/status.json" + query);
    }

    /// <summary>An old session cookie is what a browser keeps of a login, not what its user just typed.</summary>
    [Fact]
    public async Task AnOldSessionCookieAlone_AnswersTheNormalStatus_AndDoesNotSaveAWrongToken()
    {
        using var browser = Anonymous();
        browser.DefaultRequestHeaders.Add("Cookie", ".Nocturne.AccessToken=eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ4In0.c2ln");

        (await AuthorizedAsync(browser, "/api/v1/status.json")).ValueKind.Should().Be(JsonValueKind.Null);
        await ShouldBeRefusedAsync(browser, "/api/v1/status.json?token=not-a-token");
    }

    /// <summary>A public share host reads no credential, so it refuses none.</summary>
    [Theory]
    [InlineData("", null, null)]
    [InlineData("?token=", null, null)]
    [InlineData("?token=%20", null, null)]
    [InlineData("?token=not-a-token", null, null)]
    [InlineData("?secret=", null, null)]
    [InlineData("", "api-secret", "")]
    [InlineData("", "Authorization", "Bearer ")]
    public async Task AShareHost_AnswersTheNormalStatusToAnyToken(string query, string? header, string? value)
    {
        using var sharer = AuthTestHelpers.CreateBearerClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, _subjectId));
        try
        {
            using var rotated = await sharer.PostAsync("/api/v4/share/rotate", null);
            rotated.EnsureSuccessStatusCode();
            var url = JsonSerializer.Deserialize<JsonElement>(await rotated.Content.ReadAsStringAsync()).GetProperty("url").GetString()!;

            using var share = Anonymous();
            share.DefaultRequestHeaders.Remove("X-Forwarded-Host");
            share.DefaultRequestHeaders.Add("X-Forwarded-Host", new Uri(url).Authority);
            if (header is not null)
                share.DefaultRequestHeaders.TryAddWithoutValidation(header, value);
            (await AuthorizedAsync(share, "/api/v1/status.json" + query)).ValueKind.Should().Be(JsonValueKind.Null);
        }
        finally
        {
            using var disabled = await sharer.DeleteAsync("/api/v4/share");
            disabled.EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task AnAbsentToken_AnswersTheNormalStatusWithAuthorizedNull()
    {
        using var anonymous = Anonymous();

        (await AuthorizedAsync(anonymous, "/api/v1/status.json"))
            .ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task AnotherTenantsToken_IsNotAuthorizedOnThisHost_AsTheV2ExchangeRefusesIt()
    {
        var slug = $"status-b-{Guid.NewGuid():N}"[..20];
        var otherTenant = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "Status B");
        await using var conn = await OpenPostgresAsync();
        var (_, otherToken) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, otherTenant, "Status B User");

        using var thisHost = Anonymous();
        (await thisHost.GetAsync($"/api/v2/authorization/request/{otherToken}"))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        await ShouldBeRefusedAsync(thisHost, $"/api/v1/status.json?token={otherToken}");

        using var ownHost = AuthTestHelpers.CreateTenantClient(Fixture, slug, AuthTestHelpers.GetBaseDomain(ApiClient));
        (await AuthorizedAsync(ownHost, $"/api/v1/status.json?token={otherToken}"))
            .GetProperty("sub").GetString().Should().Be("Status B User");
    }

    private HttpClient Anonymous() => Fixture.CreateHttpClient("nocturne-api", "http");

    private static async Task ShouldBeRefusedAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await response.Content.ReadAsStringAsync()).Should()
            .Be("""{"status":401,"message":"Unauthorized","description":"Invalid/Missing"}""");
    }

    private static async Task<JsonElement> AuthorizedAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonSerializer.Deserialize<JsonElement>(body).GetProperty("authorized");
    }

    /// <summary>The JWT's claims, less those that differ between two tokens minted moments apart.</summary>
    private static List<KeyValuePair<string, string>> IdentityClaims(string jwt)
    {
        var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        var claims = JsonSerializer.Deserialize<JsonElement>(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));

        return claims.EnumerateObject()
            .Where(c => c.Name is not ("iat" or "exp" or "nbf" or "jti"))
            .Select(c => KeyValuePair.Create(c.Name, c.Value.GetRawText()))
            .OrderBy(c => c.Key, StringComparer.Ordinal)
            .ToList();
    }
}
