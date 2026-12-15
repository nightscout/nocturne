using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Nocturne.API.Multitenancy;
using Nocturne.API.Tests.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Multitenancy;

/// <summary>
/// The documentation site tests a reader's server from the reader's browser, on an origin that
/// server has never heard of. See <see cref="StatusProbeCorsPolicy"/>.
/// </summary>
public sealed class StatusProbeCorsTests : IClassFixture<AuthenticationTestFactory>
{
    private const string ForeignOrigin = "https://getnocturne.dev";

    private readonly AuthenticationTestFactory _factory;

    public StatusProbeCorsTests(AuthenticationTestFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task The_probe_is_readable_from_any_origin_without_credentials()
    {
        var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, StatusProbeCorsPolicy.Path);
        request.Headers.Add("Origin", ForeignOrigin);

        var response = await client.SendAsync(request, CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.GetValues("Access-Control-Allow-Origin").Should().ContainSingle()
            .Which.Should().Be("*");
        response.Headers.Contains("Access-Control-Allow-Credentials").Should().BeFalse();

        var body = await response.Content.ReadFromJsonAsync<Dictionary<string, string>>(CancellationToken.None);
        body.Should().NotBeNull();
        body!.Keys.Should().BeEquivalentTo(["name", "version"]);
        body["name"].Should().Be("Nocturne");
    }

    [Theory]
    [InlineData("/api/v4/status")]
    [InlineData("/api/v4/status/health")]
    public async Task The_rest_of_the_status_api_keeps_the_credentialed_policy(string path)
    {
        var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Origin", ForeignOrigin);

        var response = await client.SendAsync(request, CancellationToken.None);

        response.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse(
            "only the probe is open to every origin, not {0}", path);
    }
}
