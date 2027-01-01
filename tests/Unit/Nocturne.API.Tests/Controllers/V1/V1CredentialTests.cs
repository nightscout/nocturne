using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Nocturne.API.Tests.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Controllers.V1;

/// <summary>
/// v1 status answers 401 to a credential that did not sign the request in, which LoopFollow shows as an invalid token,
/// and to an empty one, for which it asks for a token. A request that names none gets 200. Every v1 401 has the body of Nightscout's <c>sendJSONStatus</c>.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
[Trait("Category", "Unit")]
public sealed class V1CredentialTests(AuthenticationTestFactory factory) : IClassFixture<AuthenticationTestFactory>
{
    private const string Body = """{"status":401,"message":"Unauthorized","description":"Invalid/Missing"}""";

    private static readonly string Secret = TestDatabaseSeeder.Sha1Hex(AuthenticationTestFactory.ApiSecret);

    private async Task<HttpResponseMessage> SendAsync(
        string path, HttpMethod? method = null, HttpContent? content = null, params (string Name, string Value)[] headers)
    {
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path) { Content = content };
        foreach (var (name, value) in headers)
            request.Headers.TryAddWithoutValidation(name, value).Should().BeTrue();
        return await client.SendAsync(request);
    }

    private static async Task ShouldBeNightscouts401(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Content.Headers.ContentType!.ToString().Should().Be("application/json; charset=utf-8");
        (await response.Content.ReadAsStringAsync()).Should().Be(Body);
    }

    [Theory]
    [InlineData("?token=wrong-0123456789abcdef", null, null)]
    [InlineData("?secret=wrong", null, null)]
    [InlineData("", "api-secret", "wrong")]
    [InlineData("", "api_secret", "wrong")]
    [InlineData("", "Authorization", "Bearer wrong")]
    [InlineData("", "authorization", "bearer wrong")]
    [InlineData("", "Authorization", "Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ4In0.c2ln")]
    [InlineData("?token=wrong", "Cookie", "nocturne-test=old")]
    [InlineData("?token=", null, null)]
    [InlineData("?token", null, null)]
    [InlineData("?token=%20%20", null, null)]
    [InlineData("?token=&token=wrong", null, null)]
    [InlineData("?secret=", null, null)]
    [InlineData("?secret=%20", null, null)]
    [InlineData("", "api-secret", "")]
    [InlineData("", "api-secret", "  ")]
    [InlineData("", "api_secret", "")]
    [InlineData("", "Authorization", "Bearer")]
    [InlineData("", "Authorization", "Bearer ")]
    [InlineData("", "authorization", "bearer")]
    [InlineData("?token=", "Cookie", "nocturne-test=old")]
    public async Task Status_RefusesACredentialThatDoesNotSignIn(string query, string? header, string? value)
    {
        var response = await SendAsync("/api/v1/status.json" + query, headers: header is null ? [] : [(header, value!)]);

        await ShouldBeNightscouts401(response);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Theory]
    [InlineData("", null, null)]
    [InlineData("?now=1", null, null)]
    [InlineData("", "Authorization", "")]
    [InlineData("", "Authorization", "Basic d3Jvbmc6d3Jvbmc=")]
    [InlineData("", "X-Instance-Key", "wrong")]
    public async Task Status_AnswersARequestWithNoCredentialOfItsOwn(string query, string? header, string? value) =>
        (await SendAsync("/api/v1/status.json" + query, headers: header is null ? [] : [(header, value!)]))
            .StatusCode.Should().Be(HttpStatusCode.OK);

    [Theory]
    [InlineData("wrong")]
    [InlineData("")]
    public async Task Status_IgnoresAWrongOrEmptyTokenBesideAValidSecret(string token) =>
        (await SendAsync($"/api/v1/status.json?token={token}", headers: ("api-secret", Secret)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

    [Theory]
    [InlineData("/api/v1/status")]
    [InlineData("/api/v1/status.json")]
    [InlineData("/api/v1/status.js")]
    [InlineData("/api/v1/status.txt")]
    [InlineData("/api/v1/status.html")]
    [InlineData("/api/v1/status.png")]
    [InlineData("/api/v1/status.svg")]
    [InlineData("/api/v1/status.csv")]
    [InlineData("/api/v1/status.tsv")]
    [InlineData("/api/v2/status")]
    [InlineData("/api/v2/status.json")]
    public async Task Status_RefusesInEveryFormat(string path)
    {
        await ShouldBeNightscouts401(await SendAsync(path + "?token=wrong"));
        await ShouldBeNightscouts401(await SendAsync(path + "?token="));
        (await SendAsync(path)).StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.Redirect);
    }

    /// <summary>A route the authorization policy challenges, one only its scope filter refuses, one for superusers, and Alexa.</summary>
    [Theory]
    [InlineData("GET", "/api/v1/entries")]
    [InlineData("GET", "/api/v1/entries.txt")]
    [InlineData("GET", "/api/v2/entries.json")]
    [InlineData("GET", "/api/v1/count/entries/where")]
    [InlineData("GET", "/api/v1/debug/postgresql-test")]
    [InlineData("POST", "/api/v1/alexa")]
    public async Task EveryV1Refusal_HasNightscoutsBody(string method, string path) =>
        await ShouldBeNightscouts401(await SendAsync(
            path, new HttpMethod(method),
            method == "POST" ? new StringContent("""{"request":{"type":"LaunchRequest"}}""", Encoding.UTF8, "application/json") : null));

    [Fact]
    public async Task AV1Challenge_KeepsItsHeader() =>
        (await SendAsync("/api/v1/entries")).Headers.WwwAuthenticate.Should().NotBeEmpty();

    [Fact]
    public async Task AV2RouteOfItsOwn_KeepsTheGeneralErrorBody()
    {
        var response = await SendAsync("/api/v2/authorization/subjects");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
    }

    [Fact]
    public async Task VerifyAuth_AnswersAWrongCredentialAsBefore() =>
        (await SendAsync("/api/v1/verifyauth?token=wrong")).StatusCode.Should().Be(HttpStatusCode.OK);
}
