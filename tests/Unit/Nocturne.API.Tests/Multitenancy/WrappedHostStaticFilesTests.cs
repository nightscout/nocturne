using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Nocturne.API.Tests.Infrastructure;

namespace Nocturne.API.Tests.Multitenancy;

/// <summary>
/// The public year-in-review host serves no file from wwwroot, through the real pipeline; every other
/// host still does.
/// </summary>
public sealed class WrappedHostStaticFilesTests : IClassFixture<WrappedHostStaticFilesTests.BaseDomainFactory>
{
    private const string BaseDomain = "nocturne.test";
    private const string WwwrootFile = "/scalar/nocturne-plugin.js";

    private readonly BaseDomainFactory _factory;

    public WrappedHostStaticFilesTests(BaseDomainFactory factory) => _factory = factory;

    public sealed class BaseDomainFactory : AuthenticationTestFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["BASE_DOMAIN"] = BaseDomain }));
        }
    }

    private Task<HttpResponseMessage> GetAsync(string host, string? forwardedHost = null)
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri($"http://{host}"),
        });
        var request = new HttpRequestMessage(HttpMethod.Get, WwwrootFile);
        if (forwardedHost is not null)
            request.Headers.Add("X-Forwarded-Host", forwardedHost);
        return client.SendAsync(request);
    }

    [Fact]
    public async Task AWwwrootFileOnTheWrappedHostIsA404()
    {
        var response = await GetAsync($"wrapped.{BaseDomain}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AWwwrootFileForTheWrappedHostBehindTheGatewayIsA404()
    {
        var response = await GetAsync("localhost", forwardedHost: $"wrapped.{BaseDomain}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AWwwrootFileForATenantHostBehindTheGatewayStillAnswers()
    {
        var response = await GetAsync("localhost", forwardedHost: $"default.{BaseDomain}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData($"default.{BaseDomain}")]
    [InlineData(BaseDomain)]
    public async Task AWwwrootFileOnAnyOtherHostStillAnswers(string host)
    {
        var response = await GetAsync(host);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().NotBeEmpty();
    }
}
