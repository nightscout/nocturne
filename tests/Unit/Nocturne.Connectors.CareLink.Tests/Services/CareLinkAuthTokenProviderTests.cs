using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.CareLink.Configurations;
using Nocturne.Connectors.CareLink.Services;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Multitenancy;
using Xunit;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.Connectors.CareLink.Tests.Services;

public class CareLinkAuthTokenProviderTests
{
    /// <summary>
    /// A refresh token minted outside the connect flow (by an external tool, then pasted into the
    /// connector settings) arrives on its own — the settings form has no client-id or token-URL
    /// field, and both are public values in CareLink's discovery config. The provider must resolve
    /// them and redeem the token, rather than silently skipping the refresh and demanding a password.
    /// </summary>
    [Fact]
    public async Task AcquireToken_RefreshesWithOnlyARefreshToken_ResolvingClientIdFromDiscovery()
    {
        var handler = new CareLinkFakeHandler();
        var provider = CreateProvider(handler);

        var token = await provider.GetValidTokenAsync(
            new CareLinkConnectorConfiguration { Username = "user@example.com", Server = "EU", RefreshToken = "pasted-refresh-token" },
            CancellationToken.None);

        token.Should().Be("new-access-token");

        var refreshPost = handler.Requests.Should().ContainSingle(r =>
            r.Method == HttpMethod.Post && r.Url == CareLinkFakeHandler.TokenUrl).Subject;
        refreshPost.Body.Should().Contain("grant_type=refresh_token")
            .And.Contain("refresh_token=pasted-refresh-token")
            .And.Contain($"client_id={CareLinkFakeHandler.ClientId}");

        // The resolved parameters must be cached with the session so the next refresh needs no
        // second discovery round trip, and so the connector service can persist them.
        var session = await provider.GetCachedSessionAsync();
        session!.Metadata!["ClientId"].Should().Be(CareLinkFakeHandler.ClientId);
        session.Metadata["TokenUrl"].Should().Be(CareLinkFakeHandler.TokenUrl);
        session.Metadata["RefreshToken"].Should().Be("rotated-refresh-token");
    }

    [Theory]
    [InlineData("https://elsewhere.example/oauth/token")]
    [InlineData("https://minimed.eu.elsewhere.example/oauth/token")]
    [InlineData("https://notminimed.eu/oauth/token")]
    [InlineData("http://carelink-login.minimed.eu/oauth/token")]
    [InlineData("https://carelink-login.minimed.eu@elsewhere.example/oauth/token")]
    [InlineData("not an address")]
    public async Task AcquireToken_ASavedTokenAddressOutsideCareLink_GivesWayToTheDiscoveredOne(string savedTokenUrl)
    {
        var handler = new CareLinkFakeHandler();
        var provider = CreateProvider(handler);

        var token = await provider.GetValidTokenAsync(WithSavedTokenAddress(savedTokenUrl), CancellationToken.None);

        token.Should().Be("new-access-token");
        handler.Requests.Where(r => r.Method == HttpMethod.Post).Should().ContainSingle()
            .Which.Url.Should().Be(CareLinkFakeHandler.TokenUrl);
    }

    [Theory]
    [InlineData(CareLinkFakeHandler.TokenUrl)]
    [InlineData("https://carelink-login.minimed.com/oauth/token")]
    public async Task AcquireToken_ASavedCareLinkAddress_IsUsedWithoutDiscovery(string savedTokenUrl)
    {
        var handler = new CareLinkFakeHandler();
        var provider = CreateProvider(handler);

        await provider.GetValidTokenAsync(WithSavedTokenAddress(savedTokenUrl), CancellationToken.None);

        handler.Requests.Should().ContainSingle().Which.Url.Should().Be(savedTokenUrl);
    }

    private static CareLinkConnectorConfiguration WithSavedTokenAddress(string tokenUrl)
    {
        var config = new CareLinkConnectorConfiguration
        {
            Username = "user@example.com", Server = "EU", RefreshToken = "saved-refresh-token",
        };
        config.HoldStoredSecrets(new Dictionary<string, string>
        {
            ["refreshToken"] = "saved-refresh-token",
            ["client_id"] = CareLinkFakeHandler.ClientId,
            ["token_url"] = tokenUrl,
        });
        return config;
    }

    /// <summary>
    /// A sign-in used to store its token under a key of its own, beside a pasted one that it had spent.
    /// </summary>
    [Fact]
    public async Task AcquireToken_SendsTheTokenAnEarlierVersionStored_NotThePastedOneItReplaced()
    {
        var handler = new CareLinkFakeHandler();
        var provider = CreateProvider(handler);
        var config = new CareLinkConnectorConfiguration { Username = "user@example.com", Server = "EU", RefreshToken = "pasted" };
        config.HoldStoredSecrets(new Dictionary<string, string>
        {
            ["refreshToken"] = "pasted",
            ["refresh_token"] = "rotated",
            ["client_id"] = CareLinkFakeHandler.ClientId,
            ["token_url"] = CareLinkFakeHandler.TokenUrl,
        });

        await provider.GetValidTokenAsync(config, CancellationToken.None);

        handler.Requests.Should().ContainSingle().Which.Body.Should().Contain("refresh_token=rotated").And.NotContain("pasted");
    }

    [Theory]
    [InlineData("before@example.com", null, true)]
    [InlineData("USER@example.com", null, false)]
    [InlineData(null, null, false)]
    [InlineData("before@example.com", "stored-by-an-earlier-version", false)]
    public void HoldsTokenOfAnotherUsername_OnlyWhenNoTokenIsLeftToSend(string? tokenUsername, string? retired, bool expected)
    {
        var config = new CareLinkConnectorConfiguration
        {
            Username = "user@example.com", RefreshToken = "token", RefreshTokenUsername = tokenUsername,
        };
        config.HoldStoredSecrets(retired is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["refresh_token"] = retired });

        config.HoldsTokenOfAnotherUsername.Should().Be(expected);
    }

    /// <summary>
    /// With neither a refresh token nor a password there is nothing to authenticate with, so the
    /// provider must fail without reaching for discovery.
    /// </summary>
    [Fact]
    public async Task AcquireToken_WithNoCredentials_FailsWithoutCallingCareLink()
    {
        var handler = new CareLinkFakeHandler();
        var provider = CreateProvider(handler);

        var token = await provider.GetValidTokenAsync(
            new CareLinkConnectorConfiguration { Username = "user@example.com", Server = "EU" },
            CancellationToken.None);

        token.Should().BeNull();
        handler.Requests.Should().BeEmpty();
    }

    /// <summary>
    /// CareLink issues short-lived JWTs, and the session is retired early so a request in flight
    /// cannot outlive its token. The margin is the one shared by every short-lived-token connector;
    /// a narrower one is inside the round-trip time of a single call.
    /// </summary>
    [Fact]
    public async Task AcquireToken_RetiresTheSessionOnTheSharedLifetimeBuffer()
    {
        var tokenExpiry = DateTimeOffset.UtcNow.AddHours(2);
        var handler = new CareLinkFakeHandler
        {
            TokenResponseJson =
                $$"""{"access_token":"{{JwtExpiringAt(tokenExpiry)}}","refresh_token":"rotated-refresh-token"}""",
        };
        var provider = CreateProvider(handler);

        await provider.GetValidTokenAsync(
            new CareLinkConnectorConfiguration { Username = "user@example.com", Server = "EU", RefreshToken = "pasted-refresh-token" },
            CancellationToken.None);

        var session = await provider.GetCachedSessionAsync();
        session!.ExpiresAt.Should().BeCloseTo(
            tokenExpiry.UtcDateTime.AddMinutes(-DefaultTokenLifetimeBufferMinutes),
            TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// A token whose expiry cannot be read gets a one hour lifetime from the injected clock, so the
    /// session is retired on the shared buffer after that, however far real time has moved.
    /// </summary>
    [Theory]
    [InlineData("opaque-token-without-dots")]
    [InlineData("a.b.c")]
    [InlineData("header.e30.signature")]
    public async Task AcquireToken_WithAnUnreadableExpiry_FallsBackToOneHourFromTheClock(string accessToken)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var handler = new CareLinkFakeHandler
        {
            TokenResponseJson = $$"""{"access_token":"{{accessToken}}","refresh_token":"rotated-refresh-token"}""",
        };
        var provider = CreateProvider(handler, clock);

        await provider.GetValidTokenAsync(
            new CareLinkConnectorConfiguration { Username = "user@example.com", Server = "EU", RefreshToken = "pasted-refresh-token" },
            CancellationToken.None);

        var session = await provider.GetCachedSessionAsync();
        session!.ExpiresAt.Should().Be(
            clock.GetUtcNow().UtcDateTime.AddHours(1).AddMinutes(-DefaultTokenLifetimeBufferMinutes));
    }

    /// <summary>The margin <see cref="AuthTokenProviderBase{TConfig}"/> applies unless overridden.</summary>
    private const int DefaultTokenLifetimeBufferMinutes = 5;

    /// <summary>An unsigned JWT whose payload carries only the given expiry.</summary>
    private static string JwtExpiringAt(DateTimeOffset expiresAt)
    {
        static string Segment(string json) =>
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        return $"{Segment("""{"alg":"none"}""")}."
               + $"{Segment($$"""{"exp":{{expiresAt.ToUnixTimeSeconds()}}}""")}.signature";
    }

    /// <summary>
    /// The fake serves no login form, which is the WAF-block or changed-markup case: rebuilding the
    /// login cannot clear it, so it makes a single attempt however large the configured budget is.
    /// Every login begins by fetching the discovery document, so the number of discovery requests is
    /// the number of attempts.
    /// </summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(3, 1)]
    public async Task AcquireToken_DoesNotRetryAnUnreachableLoginForm(
        int maxRetryAttempts, int expectedLogins)
    {
        var handler = new CareLinkFakeHandler();
        var provider = CreateProvider(handler);

        var token = await provider.GetValidTokenAsync(
            new CareLinkConnectorConfiguration
            {
                Username = "user@example.com",
                Password = "secret",
                Server = "EU",
                MaxRetryAttempts = maxRetryAttempts,
            },
            CancellationToken.None);

        token.Should().BeNull("the fake serves no login form, so the login cannot complete");
        handler.Requests.Count(r => r.Url.Contains("/discover/", StringComparison.Ordinal))
            .Should().Be(expectedLogins);
    }

    private static TestableProvider CreateProvider(CareLinkFakeHandler handler, TimeProvider? clock = null)
    {
        clock ??= TimeProvider.System;
        var tenantAccessor = ResolvedTenant.Accessor();

        var retryDelay = new Mock<IRetryDelayStrategy>();
        retryDelay.Setup(r => r.ApplyRetryDelayAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        return new TestableProvider(
            new HttpClient(handler),
            new ConnectorTokenCache(clock),
            new ConnectorServerResolver<CareLinkConnectorConfiguration>(null, null, CareLinkConstants.Servers.Eu),
            tenantAccessor,
            NullLogger<CareLinkAuthTokenProvider>.Instance,
            retryDelay.Object,
            clock,
            handler);
    }

    /// <summary>Routes the provider's own auth-flow requests through the test handler.</summary>
    private sealed class TestableProvider(
        HttpClient httpClient,
        IConnectorTokenCache tokenCache,
        IConnectorServerResolver<CareLinkConnectorConfiguration> serverResolver,
        ITenantAccessor tenantAccessor,
        ILogger<CareLinkAuthTokenProvider> logger,
        IRetryDelayStrategy retryDelayStrategy,
        TimeProvider timeProvider,
        HttpMessageHandler handler)
        : CareLinkAuthTokenProvider(httpClient, tokenCache, serverResolver, tenantAccessor, logger, retryDelayStrategy, timeProvider)
    {
        protected override CareLinkAuthFlowService CreateAuthFlow() => new(NullLogger.Instance, handler);
    }
}
