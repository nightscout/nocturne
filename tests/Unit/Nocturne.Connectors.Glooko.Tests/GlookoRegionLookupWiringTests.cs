using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests;

/// <summary>
/// The token provider a sync resolves sends the region lookup on the lookup's own client. A
/// provider built without a factory sends it on the sign-in client, with that client's retries and
/// circuit breaker, so a registration that stopped passing the factory would still sign in, and
/// nothing else would show it.
/// </summary>
public class GlookoRegionLookupWiringTests
{
    [Fact]
    public async Task TheResolvedProvider_SendsTheLookupOnTheLookupClient()
    {
        var signIn = new RecordingHandler(SignInSession);
        var lookup = new RecordingHandler(() => Json(
            "{\"urls\":{\"apiBase\":\"https://eu.patient-api.glooko.com\"}}"));

        var services = new ServiceCollection();
        new GlookoConnectorInstaller().Install(services, EnabledConfiguration());
        services.AddLogging();
        services.AddSingleton(new CachedAddressResolver(
            (_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("203.0.113.1")]), TimeProvider.System));
        services.AddSingleton<ITenantAccessor>(ResolvedTenant.Accessor());
        services.AddSingleton(Mock.Of<IRetryDelayStrategy>());
        services.AddHttpClient(nameof(GlookoAuthTokenProvider)).ConfigurePrimaryHttpMessageHandler(() => signIn);
        services.AddHttpClient(GlookoAuthTokenProvider.RegionLookupClientName)
            .ConfigurePrimaryHttpMessageHandler(() => lookup);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var tokenProvider = scope.ServiceProvider.GetRequiredService<GlookoAuthTokenProvider>();

        var token = await tokenProvider.GetValidTokenAsync(new GlookoConnectorConfiguration
        {
            Email = "someone@example.com",
            Password = "hunter2",
            Server = GlookoConstants.RegionAuto,
            UseV3Api = false,
        });

        token.Should().NotBeNull();
        lookup.Hosts.Should().Equal("global.api.glooko.com");
        signIn.Hosts.Should().Equal("eu.api.glooko.com");
    }

    [Fact]
    public void TheLookupClient_GivesUpAfterTheLookupTimeout()
    {
        var services = new ServiceCollection();
        new GlookoConnectorInstaller().Install(services, EnabledConfiguration());

        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IHttpClientFactory>()
            .CreateClient(GlookoAuthTokenProvider.RegionLookupClientName);

        client.Timeout.Should().Be(GlookoConstants.RegionLookupTimeout);
    }

    private static IConfiguration EnabledConfiguration() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Parameters:Connectors:Glooko:Enabled"] = "true",
                ["Connectors:Glooko:Enabled"] = "true",
            })
            .Build();

    private static HttpResponseMessage SignInSession()
    {
        var response = Json("{\"userLogin\":{\"glookoCode\":\"blue-duke-4165\"}}");
        response.Headers.TryAddWithoutValidation(
            "Set-Cookie", $"{GlookoConstants.SessionCookieName}=session-abc; Path=/; HttpOnly");
        return response;
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private sealed class RecordingHandler(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Hosts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Hosts.Add(request.RequestUri!.Host);
            return Task.FromResult(answer());
        }
    }
}
