using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Twiist.Configurations;
using Nocturne.Connectors.Twiist.Services;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Twiist.Tests.Services;

public class TwiistRefreshTokenTests
{
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AnExpiredSessionIsRenewedWithTheStoredRefreshTokenAndNotThePassword()
    {
        var handler = Cognito(refresh: Ok("renewed-access"), login: Ok("login-access", "login-refresh"));
        var (provider, clock) = ProviderFor(handler);
        var config = ConfigWith("stored-refresh");

        await provider.GetValidTokenAsync(config, CancellationToken.None);
        clock.Advance(TimeSpan.FromHours(2));
        var token = await provider.GetValidTokenAsync(config, CancellationToken.None);

        token.Should().Be("renewed-access");
        handler.Requests.Select(r => r.Body).Should().NotContain(b => b.Contains("USER_PASSWORD_AUTH"));
        handler.Requests.Should().OnlyContain(r => r.Body.Contains("REFRESH_TOKEN_AUTH")
            && r.Body.Contains("stored-refresh"));
    }

    [Fact]
    public async Task ARefreshTokenThatCognitoReturnsIsKeptInTheSessionForTheConnectorToStore()
    {
        var handler = Cognito(refresh: Ok("renewed-access", "rotated-refresh"));
        var (provider, _) = ProviderFor(handler);

        await provider.GetValidTokenAsync(ConfigWith("stored-refresh"), CancellationToken.None);

        (await provider.GetCachedSessionAsync())!.Metadata!["RefreshToken"].Should().Be("rotated-refresh");
    }

    [Fact]
    public async Task ARefreshThatReturnsNoNewTokenKeepsTheOneThatWorked()
    {
        var handler = Cognito(refresh: Ok("renewed-access"));
        var (provider, _) = ProviderFor(handler);

        await provider.GetValidTokenAsync(ConfigWith("stored-refresh"), CancellationToken.None);

        (await provider.GetCachedSessionAsync())!.Metadata!["RefreshToken"].Should().Be("stored-refresh");
    }

    [Fact]
    public async Task ARefusedRefreshTokenFallsBackToThePasswordAndIsNotKept()
    {
        var handler = Cognito(
            refresh: Refused(),
            login: Ok("login-access", "login-refresh"));
        var (provider, _) = ProviderFor(handler);

        var token = await provider.GetValidTokenAsync(ConfigWith("refused-refresh"), CancellationToken.None);

        token.Should().Be("login-access");
        (await provider.GetCachedSessionAsync())!.Metadata!["RefreshToken"].Should().Be("login-refresh");
    }

    [Fact]
    public async Task ARefusedRefreshTokenIsDroppedWhenTheLoginReturnsNone()
    {
        var handler = Cognito(
            refresh: Refused(),
            login: Ok("login-access"));
        var (provider, _) = ProviderFor(handler);

        await provider.GetValidTokenAsync(ConfigWith("refused-refresh"), CancellationToken.None);

        (await provider.GetCachedSessionAsync())!.Metadata.Should().NotContainKey("RefreshToken");
    }

    [Fact]
    public async Task APasswordLoginWithNoStoredTokenStoresTheOneCognitoIssues()
    {
        var handler = Cognito(login: Ok("login-access", "login-refresh"));
        var (provider, _) = ProviderFor(handler);

        await provider.GetValidTokenAsync(ConfigWith(null), CancellationToken.None);

        (await provider.GetCachedSessionAsync())!.Metadata!["RefreshToken"].Should().Be("login-refresh");
    }

    [Fact]
    public async Task ATokenStoredForAnotherUsernameIsNotRefreshedWith()
    {
        var handler = Cognito(login: Ok("login-access", "login-refresh"));
        var (provider, _) = ProviderFor(handler);
        var config = new TwiistConnectorConfiguration
        {
            Username = "new@example.com",
            Password = "hunter2",
            RefreshToken = "old-account-refresh",
            RefreshTokenUsername = "old@example.com",
        };

        var token = await provider.GetValidTokenAsync(config, CancellationToken.None);

        token.Should().Be("login-access");
        handler.Requests.Should().NotContain(r => r.Body.Contains("REFRESH_TOKEN_AUTH"));
    }

    [Fact]
    public async Task AUsernameThatDiffersOnlyInCaseStillUsesTheStoredToken()
    {
        var handler = Cognito(refresh: Ok("renewed-access"));
        var (provider, _) = ProviderFor(handler);
        var config = new TwiistConnectorConfiguration
        {
            Username = "Someone@Example.com",
            Password = "hunter2",
            RefreshToken = "stored-refresh",
            RefreshTokenUsername = "someone@example.com",
        };

        var token = await provider.GetValidTokenAsync(config, CancellationToken.None);

        token.Should().Be("renewed-access");
    }

    [Fact]
    public async Task ARefusedTokenIsClearedFromTheStoreEvenWhenThePasswordLoginThenFails()
    {
        var store = new ConnectorSecretStore(new()
        {
            ["password"] = "hunter2",
            [TwiistConnectorConfiguration.RefreshTokenSecretKey] = "refused-refresh",
            [AccountBoundRefreshToken.UsernameKey] = "someone@example.com",
        });
        var handler = Cognito(
            refresh: Refused(),
            login: () => FakeHttpHandler.Status(HttpStatusCode.InternalServerError));
        var (provider, _) = ProviderFor(handler, store);

        var token = await provider.GetValidTokenAsync(store.ReadInto(ConfigWith("refused-refresh")), CancellationToken.None);

        token.Should().BeNull();
        store.Saved.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new Dictionary<string, string> { ["password"] = "hunter2" });
    }

    [Fact]
    public async Task ARefreshThatFailsWithAServerErrorKeepsTheStoredToken()
    {
        var store = new ConnectorSecretStore(new()
        {
            [TwiistConnectorConfiguration.RefreshTokenSecretKey] = "stored-refresh",
            [AccountBoundRefreshToken.UsernameKey] = "someone@example.com",
        });
        var handler = Cognito(
            refresh: () => FakeHttpHandler.Status(HttpStatusCode.ServiceUnavailable),
            login: Ok("login-access", "login-refresh"));
        var (provider, _) = ProviderFor(handler, store);

        await provider.GetValidTokenAsync(store.ReadInto(ConfigWith("stored-refresh")), CancellationToken.None);

        store.Saved.Should().BeEmpty();
    }

    [Fact]
    public async Task ASecondSignInInTheSameRunDoesNotSendTheRefusedTokenAgain()
    {
        var handler = Cognito(refresh: Refused(), login: Ok("login-access"));
        var (provider, _) = ProviderFor(handler);
        var config = ConfigWith("refused-refresh");

        await provider.GetValidTokenAsync(config, CancellationToken.None);
        provider.InvalidateToken();
        await provider.GetValidTokenAsync(config, CancellationToken.None);

        handler.Requests.Count(r => r.Body.Contains("REFRESH_TOKEN_AUTH")).Should().Be(1);
    }

    [Fact]
    public async Task ARefusalDoesNotClearATokenSavedAfterTheRunLoadedItsConfiguration()
    {
        var store = new ConnectorSecretStore(new()
        {
            [TwiistConnectorConfiguration.RefreshTokenSecretKey] = "refused-refresh",
            [AccountBoundRefreshToken.UsernameKey] = "someone@example.com",
        });
        var config = store.ReadInto(ConfigWith("refused-refresh"));
        store.Current = new()
        {
            [TwiistConnectorConfiguration.RefreshTokenSecretKey] = "newer-refresh",
            [AccountBoundRefreshToken.UsernameKey] = "someone@example.com",
        };
        var handler = Cognito(refresh: Refused(), login: Ok("login-access", "login-refresh"));
        var (provider, _) = ProviderFor(handler, store);

        await provider.GetValidTokenAsync(config, CancellationToken.None);

        store.Saved.Should().BeEmpty();
        config.StoredSecretsReplaced.Should().BeTrue();
    }

    [Fact]
    public async Task ARefreshAnsweredWithNoTokensFallsBackToThePasswordAndKeepsTheStoredToken()
    {
        var store = new ConnectorSecretStore(new()
        {
            [TwiistConnectorConfiguration.RefreshTokenSecretKey] = "stored-refresh",
            [AccountBoundRefreshToken.UsernameKey] = "someone@example.com",
        });
        var handler = Cognito(
            refresh: () => FakeHttpHandler.Json("{}"),
            login: Ok("login-access", "login-refresh"));
        var (provider, _) = ProviderFor(handler, store);

        var token = await provider.GetValidTokenAsync(store.ReadInto(ConfigWith("stored-refresh")), CancellationToken.None);

        token.Should().Be("login-access");
        store.Saved.Should().BeEmpty();
    }

    private static TwiistConnectorConfiguration ConfigWith(string? refreshToken) => new()
    {
        Username = "someone@example.com",
        Password = "hunter2",
        RefreshToken = refreshToken,
        RefreshTokenUsername = refreshToken is null ? null : "someone@example.com",
    };

    private static Func<HttpResponseMessage> Ok(string access, string? refresh = null) =>
        () => FakeHttpHandler.Json(refresh is null
            ? $"{{\"AuthenticationResult\":{{\"AccessToken\":\"{access}\"}}}}"
            : $"{{\"AuthenticationResult\":{{\"AccessToken\":\"{access}\",\"RefreshToken\":\"{refresh}\"}}}}");

    private static Func<HttpResponseMessage> Refused() =>
        () => FakeHttpHandler.Json("{\"__type\":\"NotAuthorizedException\"}", HttpStatusCode.BadRequest);

    private static FakeHttpHandler Cognito(
        Func<HttpResponseMessage>? refresh = null, Func<HttpResponseMessage>? login = null) =>
        new(request =>
            request.Content!.ReadAsStringAsync().GetAwaiter().GetResult().Contains("REFRESH_TOKEN_AUTH")
                ? (refresh ?? throw new InvalidOperationException("No refresh was expected"))()
                : (login ?? throw new InvalidOperationException("No login was expected"))());

    private static (TwiistAuthTokenProvider Provider, FakeTimeProvider Clock) ProviderFor(
        FakeHttpHandler handler, ConnectorSecretStore? store = null)
    {
        var clock = new FakeTimeProvider(Start);
        var provider = new TwiistAuthTokenProvider(
            new HttpClient(handler),
            new ConnectorTokenCache(clock),
            new ConnectorServerResolver<TwiistConnectorConfiguration>(null, null, null),
            ResolvedTenant.Accessor(),
            NullLogger<TwiistAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            (store ?? new ConnectorSecretStore(new())).Service,
            clock);
        return (provider, clock);
    }
}
