using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Core.Services.ResponseCapture;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Infrastructure.Outbound;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

/// <summary>What Glooko's 422 tells the shared pace of the connectors (<see cref="SourcePace"/>).</summary>
public sealed class GlookoSourcePaceTests : IDisposable
{
    private static readonly Guid Tenant = new(1, 0, 0, new byte[8]);
    private static readonly Guid Another = new(2, 0, 0, new byte[8]);

    private readonly ServiceProvider _services;
    private readonly HttpClient _client;
    private HttpMessageHandler _glooko = new FakeHttpHandler(_ => FakeHttpHandler.Status(HttpStatusCode.OK));

    public GlookoSourcePaceTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new CachedAddressResolver(
            (_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("203.0.113.1")]), TimeProvider.System));
        services.AddHttpClient("glooko")
            .ConfigureConnectorClient(null)
            .ConfigurePrimaryHttpMessageHandler(() => new Glooko(this));
        _services = services.BuildServiceProvider();
        _client = _services.GetRequiredService<IHttpClientFactory>().CreateClient("glooko");
    }

    public void Dispose()
    {
        _client.Dispose();
        _services.Dispose();
    }

    private static IDisposable SyncOf(Guid tenant, GlookoConnectorConfiguration config) =>
        ConnectorCall.Enter(tenant, config, scheduled: true);

    private DateTimeOffset? TurnAfterALimit() => _services.GetRequiredService<SourcePace>().RetryAt(new SourceConnection(
        Tenant, ConnectorRegistrationAttribute.DeclaredOn(typeof(GlookoConnectorConfiguration)).ConnectorId));

    private async Task ShareTheAddressAsync(GlookoConnectorConfiguration config)
    {
        using (SyncOf(Another, config))
            await _client.GetAsync($"{GlookoConstants.ResolveBaseUrl(config.Server)}/");
    }

    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 3)]
    [InlineData(false, false, 3)]
    public async Task ALimitOnData_GivesTheSyncATurn_WhenAnotherSiteAsksGlookoToo(bool shared, bool useV3Api, int asked)
    {
        var config = GlookoSyncHarness.Config(useV3Api);
        var path = useV3Api ? GlookoConstants.V3GraphDataPath : GlookoConstants.CgmReadingsPath;
        if (shared)
            await ShareTheAddressAsync(config);
        var glooko = new GlookoEndpointHandler(failingPaths: [path], failingStatus: HttpStatusCode.UnprocessableEntity);
        _glooko = glooko;
        var service = new RecordingGlookoConnectorService(_client, new StaticGlookoTokenProvider(null), rejected: null);

        SyncResult result;
        using (SyncOf(Tenant, config))
            result = await service.SyncDataAsync(
                new SyncRequest { DataTypes = [SyncDataType.Glucose], From = DateTime.UtcNow.AddDays(-3) }, config, CancellationToken.None);

        result.Reason.Should().Be(ConnectorSyncReason.RateLimited);
        (TurnAfterALimit() is not null).Should().Be(shared);
        glooko.RequestsFor(path).Should().Be(asked);
    }

    /// <summary>A sign-in gets a 422 for right credentials too, so it says nothing of a limit.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASignInAnsweredWith422_IsNoLimit(bool useV3Api)
    {
        var config = GlookoSyncHarness.Config(useV3Api);
        await ShareTheAddressAsync(config);
        _glooko = new FakeHttpHandler(_ => FakeHttpHandler.Status(HttpStatusCode.UnprocessableEntity));

        (await SignInAsync(config)).Should().BeNull();

        TurnAfterALimit().Should().BeNull();
    }

    /// <summary>The password was accepted by then, so a 422 to the profile says nothing of it.</summary>
    [Theory]
    [InlineData(true, HttpStatusCode.UnprocessableEntity, true)]
    [InlineData(false, HttpStatusCode.UnprocessableEntity, false)]
    [InlineData(true, HttpStatusCode.Forbidden, false)]
    public async Task ALimitOnTheProfileOfASignIn_GivesTheSyncATurn_WhenAnotherSiteAsksGlookoToo(
        bool shared, HttpStatusCode profileStatus, bool turn)
    {
        var config = GlookoSyncHarness.Config(useV3Api: true);
        if (shared)
            await ShareTheAddressAsync(config);
        var asked = new List<(HttpMethod Method, string Path)>();
        _glooko = new FakeHttpHandler(request =>
        {
            asked.Add((request.Method, request.RequestUri!.AbsolutePath));
            if (request.Method != HttpMethod.Post)
                return FakeHttpHandler.Status(profileStatus);

            var session = FakeHttpHandler.Json("""{"success":true,"two_fa_required":false}""");
            session.Headers.TryAddWithoutValidation("Set-Cookie", $"{GlookoConstants.SessionCookieName}=session; Path=/");
            return session;
        });

        (await SignInAsync(config)).Should().BeNull();

        (TurnAfterALimit() is not null).Should().Be(turn);
        asked.Should().Equal((HttpMethod.Post, GlookoConstants.V3SignInPath), (HttpMethod.Get, GlookoConstants.V3UsersPath));
    }

    private async Task<string?> SignInAsync(GlookoConnectorConfiguration config)
    {
        var provider = new GlookoAuthTokenProvider(
            _client, new ConnectorTokenCache(TimeProvider.System),
            new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null), ResolvedTenant.Accessor(),
            NullLogger<GlookoAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), TimeProvider.System);

        using (SyncOf(Tenant, config))
            return await provider.GetValidTokenAsync(config, CancellationToken.None);
    }

    /// <summary>Hands each request to what the test has Glooko answer now.</summary>
    private sealed class Glooko(GlookoSourcePaceTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            new HttpMessageInvoker(test._glooko).SendAsync(request, cancellationToken);
    }
}
