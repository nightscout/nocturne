using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Twiist.Configurations;
using Nocturne.Connectors.Twiist.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Twiist.Tests.Services;

public class TwiistRefreshTokenStoreTests
{
    [Fact]
    public async Task ARefreshTokenFromCognitoIsStoredBesideTheMembersOtherSecrets()
    {
        var store = new SecretStore(new() { ["password"] = "hunter2" });

        await SignIn(store, storedToken: null, Cognito(loginRefresh: "login-refresh"));

        store.Saved.Should().ContainSingle().Which.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["password"] = "hunter2",
            [TwiistConnectorConfiguration.RefreshTokenSecretKey] = "login-refresh",
        });
    }

    [Fact]
    public async Task ARefusedRefreshTokenIsRemovedFromTheStoreWhenTheLoginIssuesNone()
    {
        var store = new SecretStore(new()
        {
            ["password"] = "hunter2",
            [TwiistConnectorConfiguration.RefreshTokenSecretKey] = "refused-refresh",
        });

        await SignIn(store, storedToken: "refused-refresh", Cognito(refused: true));

        store.Saved.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new Dictionary<string, string> { ["password"] = "hunter2" });
    }

    [Fact]
    public async Task AStoredTokenThatStillWorksIsNotWrittenAgain()
    {
        var store = new SecretStore(new() { [TwiistConnectorConfiguration.RefreshTokenSecretKey] = "stored-refresh" });

        await SignIn(store, storedToken: "stored-refresh", Cognito());

        store.Saved.Should().BeEmpty();
    }

    [Fact]
    public async Task AStoreThatIsDownDoesNotFailTheSignIn()
    {
        var store = new SecretStore(new());
        store.Down();

        var result = await SignIn(store, storedToken: null, Cognito(loginRefresh: "login-refresh"));

        result.Message.Should().NotBe("Authentication failed");
        result.Errors.Should().NotContain(e => e.StartsWith("Authentication failed"));
    }

    [Fact]
    public void TheStoredKeyIsTheOneTheConfigurationBindsItsRefreshTokenFrom()
    {
        var config = new TwiistConnectorConfiguration();

        ConnectorConfigurationBinder.ApplySecretsToConfig(
            new Dictionary<string, string> { [TwiistConnectorConfiguration.RefreshTokenSecretKey] = "stored-refresh" },
            config);

        config.RefreshToken.Should().Be("stored-refresh");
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
        SecretStore store, string? storedToken, Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        using var authClient = new HttpClient(new FakeHttpHandler(answer));
        using var serviceClient = new HttpClient(new FakeHttpHandler());
        var resolver = new ConnectorServerResolver<TwiistConnectorConfiguration>(null, null, null);
        using var provider = new TwiistAuthTokenProvider(
            authClient,
            new ConnectorTokenCache(),
            resolver,
            ResolvedTenant.Accessor(),
            NullLogger<TwiistAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>());
        var service = new TwiistConnectorService(
            serviceClient,
            resolver,
            NullLogger<TwiistConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            provider,
            store.Service);

        return await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] },
            new TwiistConnectorConfiguration
            {
                Username = "someone@example.com",
                Password = "hunter2",
                RefreshToken = storedToken,
            },
            CancellationToken.None);
    }

    private sealed class SecretStore
    {
        private readonly Mock<IConnectorConfigurationService> _service = new();

        public SecretStore(Dictionary<string, string> secrets)
        {
            var service = _service;
            service.Setup(s => s.GetSecretsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new Dictionary<string, string>(secrets));
            service.Setup(s => s.SaveRuntimeSecretsAsync(
                    It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Callback((string _, Dictionary<string, string> saved, CancellationToken _) =>
                    Saved.Add(new Dictionary<string, string>(saved)))
                .Returns(Task.CompletedTask);
            Service = service.Object;
        }

        public IConnectorConfigurationService Service { get; }

        public void Down() => _service.Setup(s => s.GetSecretsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ConnectorStoreUnavailableException("down", new IOException()));

        public List<Dictionary<string, string>> Saved { get; } = [];
    }
}
