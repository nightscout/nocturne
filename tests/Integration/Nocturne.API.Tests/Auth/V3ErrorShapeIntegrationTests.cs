using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Authorization;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Auth;

/// <summary>Every error on a v3 path is <c>{status, message}</c>, as in Nightscout 15.0.9; no other version's changes.</summary>
[Collection(ApiIntegrationShards.Three)]
[Trait("Category", "Integration")]
public class V3ErrorShapeIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
    : ApiIntegrationTestBase(fixture, output)
{
    private static async Task ShouldBeAsync(HttpResponseMessage response, HttpStatusCode status, string message)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(status, text);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        text.Should().Be(JsonSerializer.Serialize(new { status = (int)status, message }));
    }

    /// <summary>A member who reads glucose and nothing else.</summary>
    private async Task<HttpClient> ReaderAsync()
    {
        await using var conn = await OpenPostgresAsync();
        var (_, token) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, Fixture.TenantId, "V3 Reader", [Scope.GlucoseRead]);
        return AuthTestHelpers.CreateAuthenticatedSubjectClient(Fixture, token);
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string path, string? body = null) =>
        client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"),
        });

    [Theory]
    [InlineData("POST", "/api/v3/entries", "api:entries:create")]
    [InlineData("PUT", "/api/v3/treatments/abc", "api:treatments:update")]
    [InlineData("PATCH", "/api/v3/treatments/abc", "api:treatments:update")]
    [InlineData("DELETE", "/api/v3/food/abc", "api:food:delete")]
    [InlineData("GET", "/api/v3/profile", "api:profile:read")]
    public async Task A_refused_permission_is_named_as_Nightscout_names_it(string method, string path, string permission)
    {
        using var client = await ReaderAsync();

        await ShouldBeAsync(await SendAsync(client, method, path, "{}"), HttpStatusCode.Forbidden, $"Missing permission {permission}");
    }

    [Fact]
    public async Task A_missing_credential_keeps_its_answer()
    {
        using var anonymous = CreateHttpClient(ServiceNames.NocturneApi);

        await ShouldBeAsync(
            await anonymous.GetAsync("/api/v3/entries"), HttpStatusCode.Unauthorized, "Missing or bad access token or JWT");
        await ShouldBeAsync(
            await SendAsync(anonymous, "POST", "/api/v3/entries", "{}"), HttpStatusCode.Unauthorized, "Missing or bad access token or JWT");
    }

    [Theory]
    [InlineData("GET", "/api/v3/nosuch")]
    [InlineData("PUT", "/api/v3/entries")]
    [InlineData("DELETE", "/api/v3/status")]
    public async Task A_path_or_method_with_no_route_is_a_404(string method, string path)
    {
        var response = await SendAsync(AuthenticatedClient, method, path);

        response.Content.Headers.Allow.Should().BeEmpty();
        await ShouldBeAsync(response, HttpStatusCode.NotFound, "Bad operation or collection");
    }

    [Theory]
    [InlineData("""{"eventType":"Note","mills":"x"}""", "Bad or missing mills field")]
    [InlineData("{", "Bad or missing request body")]
    [InlineData("", "Bad or missing request body")]
    public async Task A_body_that_cannot_be_read_names_the_field_and_no_type_of_the_server(string body, string message) =>
        await ShouldBeAsync(
            await SendAsync(AuthenticatedClient, "POST", "/api/v3/treatments", body), HttpStatusCode.BadRequest, message);

    [Fact]
    public async Task A_query_parameter_that_cannot_be_read_is_named() =>
        await ShouldBeAsync(
            await AuthenticatedClient.GetAsync("/api/v3/entries/history/0?limit=x"),
            HttpStatusCode.BadRequest, "Parameter limit out of tolerance");

    [Fact]
    public async Task Another_version_keeps_its_problem_details()
    {
        using var client = await ReaderAsync();

        foreach (var response in new[]
        {
            await SendAsync(client, "POST", "/api/v1/entries", "{}"),
            await AuthenticatedClient.GetAsync("/api/v4/nosuch"),
        })
        {
            (await response.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("title", out _).Should().BeTrue();
        }
    }
}
