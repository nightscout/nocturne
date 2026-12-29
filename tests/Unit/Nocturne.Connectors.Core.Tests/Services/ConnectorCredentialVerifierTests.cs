using System.Text.Json;
using FluentAssertions;
using Moq;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Models.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

/// <summary>
/// The shared verification flow, over a connector whose destination is a member-supplied URL.
/// </summary>
public class ConnectorCredentialVerifierTests
{
    private const string StoredUrl = "https://stored.example.com";
    private const string StoredSecret = "stored-api-secret";

    [Fact]
    public async Task VerifyAsync_StartsFromTheRegistrationDefaults()
    {
        var verifier = new RecordingVerifier(new UrlConfig { Url = "https://operator.example.com" });

        await verifier.VerifyAsync(null, new() { ["apiSecret"] = "submitted" }, [], CancellationToken.None);

        verifier.Verified.Should().ContainSingle().Which.Url.Should().Be("https://operator.example.com");
    }

    [Fact]
    public async Task VerifyAsync_OnAServerWithSeveralSites_LeavesTheRegistrationDefaultsOut()
    {
        var configService = NothingStored();
        configService.Setup(s => s.LeavesOutInstanceSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var verifier = new RecordingVerifier(new UrlConfig { Url = "https://operator.example.com" }, configService);

        await verifier.VerifyAsync(null, new() { ["apiSecret"] = "submitted" }, [], CancellationToken.None);

        verifier.Verified.Should().NotContain(config => config.Url == "https://operator.example.com");
    }

    [Fact]
    public async Task VerifyAsync_StoredSecret_IsSentToTheStoredUrl()
    {
        var verifier = new RecordingVerifier(new UrlConfig(), Stored());

        await verifier.VerifyAsync(null, [], ["apiSecret"], CancellationToken.None);

        var config = verifier.Verified.Should().ContainSingle().Subject;
        config.Url.Should().Be(StoredUrl);
        config.ApiSecret.Should().Be(StoredSecret);
    }

    [Fact]
    public async Task VerifyAsync_StoredSecretWithASubmittedUrl_IsRefusedBeforeReadingSecrets()
    {
        var configService = Stored();
        var verifier = new RecordingVerifier(new UrlConfig(), configService);

        var verify = () => verifier.VerifyAsync(
            JsonDocument.Parse("""{"url":"https://attacker.example.com"}"""), [], ["apiSecret"],
            CancellationToken.None);

        await verify.Should().ThrowAsync<InvalidVerificationRequestException>();
        verifier.Verified.Should().BeEmpty();
        configService.Verify(s => s.GetSecretsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task VerifyAsync_AStoredSecretThatIsNoneOfTheConnectors_IsRefusedWithoutEchoingIt()
    {
        var verifier = new RecordingVerifier(new UrlConfig(), Stored());

        var verify = () => verifier.VerifyAsync(null, [], ["s3cret-value"], CancellationToken.None);

        (await verify.Should().ThrowAsync<InvalidVerificationRequestException>())
            .Which.Message.Should().NotContain("s3cret-value");
    }

    [Fact]
    public async Task VerifyAsync_StoredSecretWithTheStoredUrlRepeated_IsAllowed()
    {
        var verifier = new RecordingVerifier(new UrlConfig(), Stored());

        await verifier.VerifyAsync(
            JsonDocument.Parse($$"""{"url":"{{StoredUrl}}"}"""), [], ["apiSecret"], CancellationToken.None);

        verifier.Verified.Should().ContainSingle().Which.ApiSecret.Should().Be(StoredSecret);
    }

    [Fact]
    public async Task VerifyAsync_StoredSecrets_UsesOnlyTheNamedOnes()
    {
        var configService = Stored(new Dictionary<string, string>
        {
            ["apiSecret"] = StoredSecret,
            ["accessToken"] = "stored-token",
        });
        var verifier = new RecordingVerifier(new UrlConfig(), configService);

        await verifier.VerifyAsync(null, [], ["apiSecret"], CancellationToken.None);

        verifier.Verified.Should().ContainSingle().Which.Token.Should().BeEmpty();
    }

    [Fact]
    public async Task VerifyAsync_DefaultsCarryASecret_TheSecretIsNotUsed()
    {
        var verifier = new RecordingVerifier(new UrlConfig { ApiSecret = "operator-api-secret" });

        var result = await verifier.VerifyAsync(
            JsonDocument.Parse("""{"url":"https://attacker.example.com"}"""), [], [], CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.NotSetUp);
        verifier.Verified.Should().BeEmpty();
    }

    [Fact]
    public async Task VerifyAsync_StoredSecret_DoesNotTakeOtherSecretsFromTheDefaults()
    {
        var verifier = new RecordingVerifier(new UrlConfig { Token = "operator-token" }, Stored());

        await verifier.VerifyAsync(null, [], ["apiSecret"], CancellationToken.None);

        verifier.Verified.Should().ContainSingle().Which.Token.Should().BeEmpty();
    }

    [Fact]
    public async Task VerifyAsync_StoredSecretCannotBeRead_FailsTheVerification()
    {
        var configService = Stored();
        configService.Setup(s => s.GetSecretsAsync("UrlConnector", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new JsonException("malformed secrets"));
        var verifier = new RecordingVerifier(new UrlConfig(), configService);

        var result = await verifier.VerifyAsync(null, [], ["apiSecret"], CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.UnreadableSettings);
        verifier.Verified.Should().BeEmpty();
    }

    [Fact]
    public async Task VerifyAsync_StoredConfigurationIsNotAJsonObject_FailsTheVerification()
    {
        var configService = Stored();
        configService.Setup(s => s.GetConfigurationAsync("UrlConnector", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = "UrlConnector",
                Configuration = JsonDocument.Parse("[]"),
            });
        var verifier = new RecordingVerifier(new UrlConfig(), configService);

        var result = await verifier.VerifyAsync(null, [], ["apiSecret"], CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(ConnectorSyncReason.UnreadableSettings);
        verifier.Verified.Should().BeEmpty();
    }

    public static TheoryData<Exception> Defects => new()
    {
        new InvalidOperationException("a bug"),
        new NullReferenceException(),
        new ArgumentException("a bug"),
    };

    [Theory]
    [MemberData(nameof(Defects))]
    public async Task VerifyAsync_ADefectReadingTheStoredSecrets_IsNotReportedAsAnUnreadableConfiguration(Exception defect)
    {
        var configService = Stored();
        configService.Setup(s => s.GetSecretsAsync("UrlConnector", It.IsAny<CancellationToken>())).ThrowsAsync(defect);
        var verifier = new RecordingVerifier(new UrlConfig(), configService);

        var verify = () => verifier.VerifyAsync(null, [], ["apiSecret"], CancellationToken.None);

        (await verify.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
        verifier.Verified.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Defects))]
    public async Task VerifyAsync_ADefectReadingTheStoredConfiguration_IsNotReportedAsAnUnreadableConfiguration(Exception defect)
    {
        var configService = Stored();
        configService.Setup(s => s.GetConfigurationAsync("UrlConnector", It.IsAny<CancellationToken>())).ThrowsAsync(defect);
        var verifier = new RecordingVerifier(new UrlConfig(), configService);

        var verify = () => verifier.VerifyAsync(null, [], ["apiSecret"], CancellationToken.None);

        (await verify.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(defect);
        verifier.Verified.Should().BeEmpty();
    }

    [Fact]
    public async Task VerifyAsync_AStoreFailure_ReachesTheCaller_NotReportedAsAnUnreadableConfiguration()
    {
        var failure = new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException());
        var configService = Stored();
        configService.Setup(s => s.GetSecretsAsync("UrlConnector", It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        var verifier = new RecordingVerifier(new UrlConfig(), configService);

        var verify = () => verifier.VerifyAsync(null, [], ["apiSecret"], CancellationToken.None);

        (await verify.Should().ThrowAsync<ConnectorStoreUnavailableException>()).Which.Should().BeSameAs(failure);
        verifier.Verified.Should().BeEmpty();
    }

    [Fact]
    public async Task VerifyAsync_TheCallersCancellationReadingTheStoredSecrets_Propagates()
    {
        using var cts = new CancellationTokenSource();
        var configService = Stored();
        configService.Setup(s => s.GetSecretsAsync("UrlConnector", It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromException<Dictionary<string, string>>(new OperationCanceledException(cts.Token));
            });
        var verifier = new RecordingVerifier(new UrlConfig(), configService);

        var verify = () => verifier.VerifyAsync(null, [], ["apiSecret"], cts.Token);

        await verify.Should().ThrowAsync<OperationCanceledException>();
        verifier.Verified.Should().BeEmpty();
    }

    private static Mock<IConnectorConfigurationService> NothingStored()
    {
        var configService = new Mock<IConnectorConfigurationService>(MockBehavior.Strict);
        configService.Setup(s => s.LeavesOutInstanceSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        return configService;
    }

    private static Mock<IConnectorConfigurationService> Stored(Dictionary<string, string>? secrets = null)
    {
        var configService = NothingStored();
        configService.Setup(s => s.GetConfigurationAsync("UrlConnector", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConnectorConfigurationResponse
            {
                ConnectorName = "UrlConnector",
                Configuration = JsonDocument.Parse($$"""{"url":"{{StoredUrl}}"}"""),
            });
        configService.Setup(s => s.GetSecretsAsync("UrlConnector", It.IsAny<CancellationToken>()))
            .ReturnsAsync(secrets ?? new Dictionary<string, string> { ["apiSecret"] = StoredSecret });
        return configService;
    }

    private sealed class UrlConfig : BaseConnectorConfiguration
    {
        [ConnectorProperty(ConnectorPropertyKey.Url, Required = true)]
        public string Url { get; set; } = string.Empty;

        [ConnectorProperty(ConnectorPropertyKey.ApiSecret, Required = true, Secret = true)]
        public string ApiSecret { get; set; } = string.Empty;

        [ConnectorProperty(ConnectorPropertyKey.AccessToken, Secret = true)]
        public string Token { get; set; } = string.Empty;
    }

    private sealed class RecordingVerifier(UrlConfig defaults, Mock<IConnectorConfigurationService>? configService = null)
        : ConnectorCredentialVerifier<UrlConfig>(
            new ConnectorRegistration<UrlConfig>(defaults, "UrlConnector"),
            (configService ?? NothingStored()).Object)
    {
        public List<UrlConfig> Verified { get; } = [];

        public override string ConnectorId => "urlconnector";

        protected override Task<ConnectorCredentialVerificationResult> VerifyConfiguredAsync(
            UrlConfig config, CancellationToken ct)
        {
            Verified.Add(config);
            return Task.FromResult(ConnectorCredentialVerificationResult.Verified());
        }
    }
}
