using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.GoogleHealth.Configurations;
using Nocturne.Connectors.GoogleHealth.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Health;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.GoogleHealth.Tests.Services;

public class GoogleHealthSessionStoreTests : IDisposable
{
    private readonly List<HttpClient> _httpClients = [];

    public void Dispose() => _httpClients.ForEach(client => client.Dispose());

    private Dictionary<string, string> secrets = new()
    {
        ["refreshToken"] = "refresh",
        ["grantedScopes"] = "scope-a",
        ["clientId"] = TestPlatform.ClientId,
        ["clientSecret"] = "former-tenant-secret",
        ["accountKey"] = "account"
    };

    /// <summary>Whether the connector has a configuration.</summary>
    private bool stored = true;

    [Theory]
    [InlineData("tenant.apps.googleusercontent.com")]
    [InlineData(null)]
    public async Task A_session_issued_to_another_client_needs_a_new_sign_in_without_calling_google(string? sessionClientId)
    {
        var store = Store(out _);
        var configuration = new GoogleHealthConnectorConfiguration
        {
            RefreshToken = "refresh",
            GrantedScopes = "scope-a",
            SessionClientId = sessionClientId
        };

        var error = await Assert.ThrowsAsync<GoogleHealthException>(
            () => store.RefreshAsync(configuration, force: false, default));

        error.Message.Should().Be("client_changed");
        error.RequiresReconnect.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clearing_drops_the_session_its_client_and_a_former_tenant_secret(bool removeAccount)
    {
        var store = Store(out var configurations);

        await store.ClearAsync(removeAccount, Guid.NewGuid(), revoke: false, default);

        secrets.Keys.Should().BeEquivalentTo(removeAccount ? [] : new[] { "accountKey" });
        configurations.Verify(service => service.SaveConfigurationAsync(
            It.IsAny<string>(), It.IsAny<JsonDocument>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<UnreadableAddress>?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_session_is_not_given_up_while_the_instance_has_no_client()
    {
        var store = Store(out _, platform: new FixedGoogleHealthPlatformSettings(new GoogleHealthPlatformOptions()));

        var changed = await store.IssuedToAnotherClientAsync(
            new GoogleHealthConnectorConfiguration { RefreshToken = "refresh", SessionClientId = TestPlatform.ClientId });

        changed.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("refresh")]
    public async Task Only_a_stored_refresh_token_is_a_session_and_reading_it_does_not_call_google(string? refreshToken)
    {
        var store = Store(out _);

        var session = await store.CurrentAsync(new GoogleHealthConnectorConfiguration
        {
            RefreshToken = refreshToken,
            GrantedScopes = "scope-a scope-b"
        });

        if (refreshToken == "refresh")
            session.Should().BeEquivalentTo(new { RefreshToken = "refresh", Scopes = new[] { "scope-a", "scope-b" }, AccessToken = (string?)null });
        else
            session.Should().BeNull();
    }

    private readonly Guid tenantId = Guid.NewGuid();
    private readonly Mock<IGoogleHealthGrantHolders> holders = new();
    private readonly List<bool> tokenStoredWhenHeld = [];

    private GoogleHealthSessionStore Store(
        out Mock<IConnectorConfigurationService> configurations, HttpMessageHandler? handler = null,
        TimeSpan? revokeTimeout = null, TimeProvider? time = null, IGoogleHealthPlatformSettings? platform = null)
    {
        holders.Setup(value => value.HoldAsync(tenantId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => tokenStoredWhenHeld.Add(secrets.ContainsKey("refreshToken")))
            .Returns(Task.CompletedTask);
        configurations = new Mock<IConnectorConfigurationService>();
        configurations.Setup(service => service.GetSecretsAsync("GoogleHealth", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new Dictionary<string, string>(secrets));
        configurations.Setup(service => service.SaveSecretsAsync(
                "GoogleHealth", It.IsAny<Dictionary<string, string>>(), It.IsAny<string?>(), It.IsAny<Nocturne.Core.Contracts.Connectors.ConnectorSecretSaver?>(), It.IsAny<CancellationToken>()))
            .Callback<string, Dictionary<string, string>, string?, Nocturne.Core.Contracts.Connectors.ConnectorSecretSaver?, CancellationToken>((_, values, _, _, _) => secrets = values)
            .ReturnsAsync(new Nocturne.Core.Contracts.Connectors.ConnectorSecretsSaveResult());
        configurations.Setup(service => service.SaveRuntimeSecretsAsync(
                "GoogleHealth", It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IReadOnlyDictionary<string, string> read, Dictionary<string, string> values, CancellationToken _) =>
            {
                if (!stored || !secrets.OrderBy(s => s.Key).SequenceEqual(read.OrderBy(s => s.Key))) return false;
                secrets = values;
                return true;
            });
        configurations.Setup(service => service.GetConfigurationAsync("GoogleHealth", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = "GoogleHealth",
                Configuration = JsonDocument.Parse("""{"enabled":true}""")
            });
        var tenant = SettableTenantAccessor.Resolved(tenantId);
        var http = new HttpClient(handler ?? new ThrowingHandler());
        _httpClients.Add(http);
        var oauth = new GoogleHealthAuthTokenProvider(
            http,
            new ConnectorTokenCache(TimeProvider.System),
            new ConnectorServerResolver<GoogleHealthConnectorConfiguration>(null, null, null),
            tenant,
            TestPlatform.Options(),
            NullLogger<GoogleHealthAuthTokenProvider>.Instance,
            Mock.Of<IRetryDelayStrategy>(), timeProvider: TimeProvider.System);
        return new GoogleHealthSessionStore(
            configurations.Object, oauth, holders.Object, tenant, platform ?? TestPlatform.Options(),
            NullLogger<GoogleHealthSessionStore>.Instance, time ?? TimeProvider.System, revokeTimeout);
    }

    [Fact]
    public async Task Clearing_a_former_clients_session_revokes_its_token()
    {
        var revoked = new List<string>();
        var store = Store(out _, new RecordingHandler(async (request, ct) =>
        {
            revoked.Add(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}") };
        }));

        await store.ClearAsync(removeAccount: false, Guid.NewGuid(), revoke: true, default);

        revoked.Should().ContainSingle().Which.Should().Contain("token=refresh");
        secrets.Should().NotContainKey("refreshToken");
    }

    [Fact]
    public async Task Clearing_releases_the_tenants_hold_without_revoking_an_account_another_tenant_holds()
    {
        holders.Setup(value => value.SharingAsync(tenantId, "account", It.IsAny<CancellationToken>()))
            .ReturnsAsync(GoogleHealthGrantSharing.Shared);
        var store = Store(out _);

        await store.ClearAsync(removeAccount: false, Guid.NewGuid(), revoke: true, default);

        secrets.Should().NotContainKey("refreshToken");
        holders.Verify(value => value.ReleaseAsync(tenantId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task A_grant_for_an_unknown_account_is_kept(string? accountKey)
    {
        var store = Store(out _);

        var outcome = await store.RevokeAsync("refresh", accountKey, default);

        outcome.Should().Be(GoogleHealthRevocation.Undetermined);
    }

    [Fact]
    public async Task A_grant_whose_holders_cannot_be_read_is_kept()
    {
        holders.Setup(value => value.SharingAsync(tenantId, "account", It.IsAny<CancellationToken>()))
            .ReturnsAsync(GoogleHealthGrantSharing.Undetermined);
        var store = Store(out _);

        (await store.RevokeAsync("refresh", "account", default)).Should().Be(GoogleHealthRevocation.Undetermined);
    }

    [Fact]
    public async Task Clearing_releases_the_hold_before_asking_who_else_holds_the_account()
    {
        var order = new List<string>();
        holders.Setup(value => value.ReleaseAsync(tenantId, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("release")).Returns(Task.CompletedTask);
        holders.Setup(value => value.SharingAsync(tenantId, "account", It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("sharing")).ReturnsAsync(GoogleHealthGrantSharing.Shared);
        var store = Store(out _);

        await store.ClearAsync(removeAccount: false, Guid.NewGuid(), revoke: true, default);

        order.Should().Equal("release", "sharing");
    }

    public static TheoryData<string?, string?, string?> StoredSessions => new()
    {
        { "refresh", "account", "account" },
        { "refresh", null, null },
        { "refresh", "", null },
        { null, "account", null },
        { " ", "account", null },
    };

    [Theory]
    [MemberData(nameof(StoredSessions))]
    public void Only_a_stored_token_with_its_account_is_held(string? refreshToken, string? accountKey, string? held)
    {
        var stored = new Dictionary<string, string>();
        if (refreshToken is not null) stored["refreshToken"] = refreshToken;
        if (accountKey is not null) stored["accountKey"] = accountKey;

        GoogleHealthSessionStore.HeldAccount(stored).Should().Be(held);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task An_unstored_sign_in_releases_the_hold_only_when_no_token_is_stored(bool tokenStored, int releases)
    {
        if (!tokenStored) secrets.Remove("refreshToken");
        var store = Store(out _);

        await store.ReleaseUnstoredAsync(default);

        holders.Verify(value => value.ReleaseAsync(tenantId, It.IsAny<CancellationToken>()), Times.Exactly(releases));
    }

    [Fact]
    public async Task Storing_a_session_holds_its_account_before_the_token_is_saved()
    {
        secrets = new() { ["clientSecret"] = "former-tenant-secret" };
        var store = Store(out _);

        await store.StoreAsync(new("refresh", ["scope-a"]), "account", Guid.NewGuid(), default);

        tokenStoredWhenHeld.Should().Equal(false);
        secrets.Should().Equal(new Dictionary<string, string>
        {
            ["clientId"] = TestPlatform.ClientId,
            ["refreshToken"] = "refresh",
            ["grantedScopes"] = "scope-a",
            ["accountKey"] = "account"
        });
        holders.Verify(value => value.HoldAsync(tenantId, "account", It.IsAny<CancellationToken>()), Times.Once);
    }

    public static TheoryData<string> RevokeOutcomes => ["ok", "refused", "unreachable"];

    [Theory]
    [MemberData(nameof(RevokeOutcomes))]
    public async Task Revocation_is_best_effort_and_bounded(string outcome)
    {
        var store = Store(out _, new RecordingHandler(async (_, ct) =>
        {
            switch (outcome)
            {
                case "unreachable":
                    throw new HttpRequestException("unreachable");
            }
            return new HttpResponseMessage(outcome == "ok"
                ? System.Net.HttpStatusCode.OK
                : System.Net.HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
        }), revokeTimeout: TimeSpan.FromMilliseconds(100));

        var revoke = store.RevokeAsync("refresh", "account", default);

        (await revoke.WaitAsync(Eventually.DefaultPatience)).Should().Be(
            outcome == "ok" ? GoogleHealthRevocation.Revoked : GoogleHealthRevocation.Failed);
    }

    [Fact]
    public async Task A_revocation_Google_does_not_answer_in_time_fails_when_fake_time_passes_the_timeout()
    {
        var time = new FakeTimeProvider();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = Store(out _, new RecordingHandler(async (_, ct) =>
        {
            asked.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }), revokeTimeout: TimeSpan.FromSeconds(30), time: time);

        var revoke = store.RevokeAsync("refresh", "account", default);
        await asked.Task.WaitAsync(Eventually.DefaultPatience);
        revoke.IsCompleted.Should().BeFalse();
        time.Advance(TimeSpan.FromSeconds(29));
        revoke.IsCompleted.Should().BeFalse();
        time.Advance(TimeSpan.FromSeconds(1));

        (await revoke.WaitAsync(Eventually.DefaultPatience)).Should().Be(GoogleHealthRevocation.Failed);
    }

    [Fact]
    public async Task A_default_revocation_times_out_after_five_seconds()
    {
        var time = new FakeTimeProvider();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = Store(out _, new RecordingHandler(async (_, ct) =>
        {
            asked.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }), time: time);

        var revoke = store.RevokeAsync("refresh", "account", default);
        await asked.Task.WaitAsync(Eventually.DefaultPatience);
        time.Advance(TimeSpan.FromSeconds(5));

        (await revoke.WaitAsync(Eventually.DefaultPatience)).Should().Be(GoogleHealthRevocation.Failed);
    }

    [Fact]
    public async Task Revocation_stops_when_the_caller_cancels()
    {
        var store = Store(out _, new RecordingHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }), revokeTimeout: TimeSpan.FromMinutes(5), time: new FakeTimeProvider());
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.RevokeAsync("refresh", "account", cancellation.Token).WaitAsync(Eventually.DefaultPatience));
    }

    /// <summary>The configuration a run read the stored secrets into.</summary>
    private GoogleHealthConnectorConfiguration Read()
    {
        var configuration = new GoogleHealthConnectorConfiguration
        {
            RefreshToken = secrets["refreshToken"],
            GrantedScopes = secrets["grantedScopes"],
            SessionClientId = TestPlatform.ClientId,
        };
        configuration.HoldStoredSecrets(secrets);
        return configuration;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_disconnect_during_a_token_refresh_does_not_bring_the_token_back(bool deleted)
    {
        var store = Store(out _, new RecordingHandler((_, _) =>
        {
            // The person's disconnect, or their delete of the connector, lands while Google answers.
            stored = !deleted;
            secrets = new() { ["accountKey"] = "account" };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"access_token":"access","refresh_token":"rotated","expires_in":3600,"token_type":"Bearer","scope":"scope-a"}""")
            });
        }));
        var configuration = Read();

        var session = await store.RefreshAsync(configuration, force: false, default);

        session.AccessToken.Should().Be("access", "the run goes on with the token it holds");
        secrets.Should().BeEquivalentTo(new Dictionary<string, string> { ["accountKey"] = "account" });
        configuration.RefreshToken.Should().Be("refresh");
        (await store.CurrentAsync(new GoogleHealthConnectorConfiguration { RefreshToken = "rotated", GrantedScopes = "scope-a" }))!
            .AccessToken.Should().BeNull("the session is dropped from the cache");
    }

    [Fact]
    public async Task Clearing_a_refused_session_keeps_one_stored_since_and_its_hold()
    {
        var store = Store(out _);
        var configuration = Read();
        secrets = new(secrets) { ["refreshToken"] = "new-sign-in" };

        await store.ClearRefusedAsync(configuration, revoke: true, default);

        secrets.Should().Contain("refreshToken", "new-sign-in");
        holders.Verify(value => value.ReleaseAsync(tenantId, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Clearing_a_refused_session_drops_it_and_its_hold_and_keeps_the_account()
    {
        var store = Store(out _);

        await store.ClearRefusedAsync(Read(), revoke: false, default);

        secrets.Keys.Should().BeEquivalentTo("accountKey");
        holders.Verify(value => value.ReleaseAsync(tenantId, It.IsAny<CancellationToken>()), Times.Once);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            respond(request, ct);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("Google must not be called.");
    }
}
