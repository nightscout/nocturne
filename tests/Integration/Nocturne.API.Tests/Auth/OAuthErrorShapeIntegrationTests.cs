using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>A request under <c>/api/oauth</c> that cannot be bound is <c>{error, error_description}</c> (RFC 6749); no other path's changes.</summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class OAuthErrorShapeIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private const string UnreadBody = "The request body cannot be read.";
    private const string Grant = "/api/oauth/grants/01890000-0000-7000-8000-000000000000";

    private static async Task ShouldBeInvalidRequestAsync(HttpResponseMessage response, string description)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        response.Headers.Location.Should().BeNull();
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");

        var body = JsonSerializer.Deserialize<JsonElement>(text);
        body.GetProperty("error").GetString().Should().Be("invalid_request");
        body.GetProperty("error_description").GetString().Should().Be(description);
        body.EnumerateObject().Where(property => property.Value.ValueKind != JsonValueKind.Null).Select(property => property.Name)
            .Should().BeEquivalentTo("error", "error_description");
    }

    /// <summary>A person signed in through the browser, whom every endpoint admits.</summary>
    private async Task<HttpClient> SignedInAsync()
    {
        await using var conn = await OpenPostgresAsync();
        var (subjectId, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, Fixture.TenantId, "OAuth Error Reader");
        return AuthTestHelpers.CreateAuthenticatedSubjectClient(
            Fixture, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectId));
    }

    private static Task<HttpResponseMessage> SendAsync(
        HttpClient client, string method, string path, string? body = null, string type = "application/x-www-form-urlencoded") =>
        client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = body is null ? null : new StringContent(body, Encoding.UTF8, type),
        });

    [Theory]
    [InlineData("GET", "/api/oauth/authorize?client_id=abc&redirect_uri=app:/cb&response_type=code", null, "scope")]
    [InlineData("GET", "/api/oauth/authorize?client_id=abc&redirect_uri=app:/cb&response_type=code&scope=", null, "scope")]
    [InlineData("GET", "/api/oauth/authorize?state=secret-state", null, "client_id, redirect_uri, response_type, scope")]
    [InlineData("POST", "/api/oauth/authorize", "client_id=&redirect_uri=app:/cb&approved=maybe", "approved, client_id")]
    [InlineData("POST", "/api/oauth/token", "grant_type=&client_id=abc", "grant_type")]
    [InlineData("POST", "/api/oauth/device", "scope=glucose.read", "client_id")]
    [InlineData("POST", "/api/oauth/device-approve", "user_code=&approved=true", "user_code")]
    [InlineData("POST", "/api/oauth/revoke", "token_type_hint=access_token", "token")]
    [InlineData("POST", "/api/oauth/introspect", "token_type_hint=access_token", "token")]
    [InlineData("POST", "/api/oauth/introspect", "token=", "token")]
    [InlineData("GET", "/api/oauth/device-info", null, "user_code")]
    [InlineData("GET", "/api/oauth/device-info?user_code=", null, "user_code")]
    [InlineData("GET", "/api/oauth/client-info", null, "client_id")]
    [InlineData("GET", "/API/OAuth/client-info?client_id=", null, "client_id")]
    [InlineData("DELETE", "/api/oauth/grants/not-a-guid", null, "grantId")]
    public async Task The_parameters_that_cannot_be_read_are_named_as_the_client_sends_them(
        string method, string path, string? form, string names)
    {
        using var client = await SignedInAsync();

        await ShouldBeInvalidRequestAsync(
            await SendAsync(client, method, path, form), $"Missing or invalid parameters: {names}.");
    }

    [Theory]
    [InlineData("POST", "/api/oauth/register", "{\"client_name\":")]
    [InlineData("POST", "/api/oauth/register", "")]
    [InlineData("POST", "/api/oauth/register", "null")]
    [InlineData("POST", "/api/oauth/register", """{"client_name":"x","redirect_uris":"app:/cb"}""")]
    [InlineData("POST", "/api/oauth/register", """{"client_name":"x","redirect_uris":null}""")]
    [InlineData("PATCH", Grant, "{\"label\":")]
    [InlineData("PATCH", Grant, """{"scopes":"glucose.read"}""")]
    public async Task A_json_body_that_cannot_be_read_shows_no_text_of_the_parser(string method, string path, string body)
    {
        using var client = await SignedInAsync();

        await ShouldBeInvalidRequestAsync(await SendAsync(client, method, path, body, "application/json"), UnreadBody);
    }

    [Fact]
    public async Task A_bad_id_and_a_bad_body_are_both_told()
    {
        using var client = await SignedInAsync();

        await ShouldBeInvalidRequestAsync(
            await SendAsync(client, "PATCH", "/api/oauth/grants/not-a-guid", "{", "application/json"),
            $"Missing or invalid parameters: grantId. {UnreadBody}");
    }

    [Fact]
    public async Task A_form_that_cannot_be_parsed_is_told_as_a_body()
    {
        using var client = await SignedInAsync();
        using var form = new ByteArrayContent("x"u8.ToArray());
        form.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data");

        await ShouldBeInvalidRequestAsync(await client.PostAsync("/api/oauth/authorize", form), UnreadBody);
    }

    [Fact]
    public async Task The_media_type_is_json_whatever_the_client_accepts()
    {
        using var client = CreateHttpClient(ServiceNames.NocturneApi);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/problem+json");

        await ShouldBeInvalidRequestAsync(
            await client.GetAsync("/api/oauth/client-info"), "Missing or invalid parameters: client_id.");
    }

    [Fact]
    public async Task A_token_request_with_no_grant_type_keeps_the_answer_of_the_action()
    {
        using var client = CreateHttpClient(ServiceNames.NocturneApi);

        var response = await SendAsync(client, "POST", "/api/oauth/token", "client_id=abc");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()
            .Should().Be("unsupported_grant_type");
    }

    [Fact]
    public async Task Another_path_keeps_its_answer()
    {
        var v3 = await SendAsync(AuthenticatedClient, "POST", "/api/v3/treatments", "{", "application/json");
        v3.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await v3.Content.ReadAsStringAsync()).Should().Be("""{"status":400,"message":"Bad or missing request body"}""");

        var v4 = await SendAsync(AuthenticatedClient, "POST", "/api/v4/foods", "{", "application/json");
        v4.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        v4.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var problem = await v4.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("title").GetString().Should().Be("One or more validation errors occurred.");
        problem.GetProperty("errors").EnumerateObject().Should().NotBeEmpty();
    }
}
