using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Twiist.Configurations;
using Nocturne.Connectors.Twiist.Services;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Twiist.Tests.Services;

public class TwiistRefreshTokenStoreTests
{
    private const string Token = TwiistConnectorConfiguration.RefreshTokenSecretKey;
    private const string TokenUser = AccountBoundRefreshToken.UsernameKey;

    /// <summary>The reason of a run that went on after the sign-in: <see cref="SignIn"/> answers that the account follows nobody.</summary>
    private const ConnectorSyncReason ReachedTheOverviews = ConnectorSyncReason.TwiistFollowsNobody;

    [Fact]
    public async Task ARefreshTokenFromCognitoIsStoredWithItsUsernameBesideTheMembersOtherSecrets()
    {
        var store = new ConnectorSecretStore(new() { ["password"] = "hunter2" });

        var result = await SignIn(store, storedToken: null, storedFor: null, Cognito(loginRefresh: "login-refresh"));

        result.Reason.Should().Be(ReachedTheOverviews);
        store.Saved.Should().ContainSingle().Which.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["password"] = "hunter2",
            [Token] = "login-refresh",
            [TokenUser] = "someone@example.com",
        });
    }

    [Fact]
    public async Task ARefusedRefreshTokenIsRemovedWithItsUsernameWhenTheLoginIssuesNone()
    {
        var store = new ConnectorSecretStore(new()
        {
            ["password"] = "hunter2",
            [Token] = "refused-refresh",
            [TokenUser] = "someone@example.com",
        });

        await SignIn(store, storedToken: "refused-refresh", storedFor: "someone@example.com", Cognito(refused: true));

        store.Saved.Should().NotBeEmpty();
        store.Saved.Last().Should().BeEquivalentTo(new Dictionary<string, string> { ["password"] = "hunter2" });
    }

    [Fact]
    public async Task AStoredTokenThatStillWorksIsNotWrittenAgain()
    {
        var store = new ConnectorSecretStore(new()
        {
            [Token] = "stored-refresh",
            [TokenUser] = "someone@example.com",
        });

        await SignIn(store, storedToken: "stored-refresh", storedFor: "someone@example.com", Cognito());

        store.Saved.Should().BeEmpty();
    }

    [Fact]
    public async Task ATokenStoredForAnotherAccountIsNotUsedAndIsReplacedByTheNewAccountsToken()
    {
        var requests = new List<string>();
        var store = new ConnectorSecretStore(new()
        {
            ["password"] = "hunter2",
            [Token] = "old-account-refresh",
            [TokenUser] = "old@example.com",
        });

        await SignIn(store, storedToken: "old-account-refresh", storedFor: "old@example.com",
            Cognito(loginRefresh: "new-account-refresh"), requests);

        requests.Should().NotContain(b => b.Contains("REFRESH_TOKEN_AUTH"));
        store.Saved.Should().ContainSingle().Which.Should().Contain(new Dictionary<string, string>
        {
            [Token] = "new-account-refresh",
            [TokenUser] = "someone@example.com",
        });
    }

    [Fact]
    public async Task ATokenStoredForAnotherAccountIsRemovedWhenTheLoginIssuesNone()
    {
        var store = new ConnectorSecretStore(new()
        {
            ["password"] = "hunter2",
            [Token] = "old-account-refresh",
            [TokenUser] = "old@example.com",
        });

        await SignIn(store, storedToken: "old-account-refresh", storedFor: "old@example.com", Cognito());

        store.Saved.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new Dictionary<string, string> { ["password"] = "hunter2" });
    }

    [Fact]
    public async Task ATokenStoredByTheEarlierVersionWithNoUsernameIsNotUsed()
    {
        var requests = new List<string>();
        var store = new ConnectorSecretStore(new() { [Token] = "unbound-refresh" });

        await SignIn(store, storedToken: "unbound-refresh", storedFor: null,
            Cognito(loginRefresh: "login-refresh"), requests);

        requests.Should().NotContain(b => b.Contains("REFRESH_TOKEN_AUTH"));
        store.Saved.Should().ContainSingle().Which.Should().Contain(Token, "login-refresh");
    }

    [Fact]
    public async Task ASessionOfTheUsernameTheSettingsNamedBeforeIsNotUsed()
    {
        var requests = new List<string>();
        var cache = new ConnectorTokenCache(TimeProvider.System);
        var store = new ConnectorSecretStore(new() { ["password"] = "hunter2" });
        await SignIn(store, storedToken: null, storedFor: null, Cognito(loginRefresh: "first"), requests, cache);

        await SignIn(store, storedToken: "first", storedFor: "someone@example.com",
            Cognito(loginRefresh: "second"), requests, cache, username: "other@example.com");

        requests.Should().HaveCount(2).And.NotContain(b => b.Contains("REFRESH_TOKEN_AUTH"));
        store.Current.Should().Contain(Token, "second").And.Contain(TokenUser, "other@example.com");
    }

    [Fact]
    public async Task AStoreThatIsDownDoesNotFailTheSignIn()
    {
        var store = new ConnectorSecretStore(new());
        store.Down();

        var result = await SignIn(store, storedToken: null, storedFor: null, Cognito(loginRefresh: "login-refresh"));

        result.Reason.Should().Be(ReachedTheOverviews);
    }

    [Fact]
    public void TheStoredKeysAreTheOnesTheConfigurationBindsItsRefreshTokenFrom()
    {
        var config = new TwiistConnectorConfiguration();

        ConnectorConfigurationBinder.ApplySecretsToConfig(
            new Dictionary<string, string> { [Token] = "stored-refresh", [TokenUser] = "someone@example.com" },
            config);

        config.RefreshToken.Should().Be("stored-refresh");
        config.RefreshTokenUsername.Should().Be("someone@example.com");
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> Cognito(
        string? loginRefresh = null, bool refused = false) =>
        request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (body.Contains("REFRESH_TOKEN_AUTH"))
                return refused
                    ? FakeHttpHandler.Json("{\"__type\":\"NotAuthorizedException\"}", HttpStatusCode.BadRequest)
                    : FakeHttpHandler.Json("{\"AuthenticationResult\":{\"AccessToken\":\"renewed\"}}");

            return FakeHttpHandler.Json(loginRefresh is null
                ? "{\"AuthenticationResult\":{\"AccessToken\":\"login\"}}"
                : $"{{\"AuthenticationResult\":{{\"AccessToken\":\"login\",\"RefreshToken\":\"{loginRefresh}\"}}}}");
        };

    private static async Task<SyncResult> SignIn(
        ConnectorSecretStore store,
        string? storedToken,
        string? storedFor,
        Func<HttpRequestMessage, HttpResponseMessage> answer,
        List<string>? cognitoBodies = null,
        ConnectorTokenCache? cache = null,
        string username = "someone@example.com")
    {
        using var authClient = new HttpClient(new FakeHttpHandler(request =>
        {
            cognitoBodies?.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return answer(request);
        }));
        using var serviceClient = new HttpClient(new FakeHttpHandler(_ => FakeHttpHandler.Json("[]")));
        var resolver = new ConnectorServerResolver<TwiistConnectorConfiguration>(null, null, null);
        using var provider = new TwiistAuthTokenProvider(
            authClient,
            cache ?? new ConnectorTokenCache(TimeProvider.System),
            resolver,
            ResolvedTenant.Accessor(),
            NullLogger<TwiistAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            store.Service, timeProvider: TimeProvider.System);
        var service = new TwiistConnectorService(
            serviceClient,
            resolver,
            NullLogger<TwiistConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            provider,
            store.Service, timeProvider: TimeProvider.System);

        return await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] },
            store.ReadInto(new TwiistConnectorConfiguration
            {
                Username = username,
                Password = "hunter2",
                RefreshToken = storedToken,
                RefreshTokenUsername = storedFor,
            }),
            CancellationToken.None);
    }
}
