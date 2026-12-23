using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Configuration;
using Nocturne.Tests.Shared.Mocks;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

[Trait("Category", "Unit")]
public class NightscoutWriteBackUnauthorizedTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid OtherTenant = Guid.NewGuid();

    private readonly NightscoutConnectorConfiguration _config = new()
    {
        Url = "https://nightscout.example.com",
        ApiSecret = "",
        WriteBackEnabled = true,
    };

    private readonly NightscoutCircuitBreaker _breaker = new(TimeProvider.System);

    private NightscoutEntryWriteBackSink CreateSink(
        RecordingHttpMessageHandler handler,
        Guid? tenant = null,
        NightscoutConnectorConfiguration? config = null)
    {
        var loader = new Mock<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>();
        loader.Setup(l => l.LoadForTenantAsync(It.IsAny<CancellationToken>())).ReturnsAsync(config ?? _config);
        var accessor = new Mock<ITenantAccessor>();
        accessor.SetupGet(a => a.TenantId).Returns(tenant ?? Tenant);
        return new NightscoutEntryWriteBackSink(
            new HttpClient(handler) { BaseAddress = new Uri("https://nightscout.example.com") },
            loader.Object,
            _breaker,
            accessor.Object,
            NeverRetyped.Keys(),
            NullLogger<NightscoutEntryWriteBackSink>.Instance);
    }

    private static List<Entry> Entries() => [new Entry { Id = "1", Sgv = 100, DataSource = "nocturne" }];

    [Fact]
    public async Task AWriteRefusedWith401_StopsEveryLaterWrite()
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Unauthorized);
        var sut = CreateSink(handler);

        for (var i = 0; i < 10; i++)
            await sut.OnCreatedAsync(Entries());

        handler.RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task A401OnTheFirstBatch_SendsNoLaterBatchOfTheSameWrite()
    {
        _config.WriteBackBatchSize = 1;
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Unauthorized);

        await CreateSink(handler).OnCreatedAsync(
            Enumerable.Range(1, 3).Select(i => new Entry { Id = i.ToString(), Sgv = 100 + i, DataSource = "nocturne" }).ToList());

        handler.RequestCount.Should().Be(1);
    }

    [Fact]
    public async Task ABlankSecretRefusedWith401_PausesAsNeedingASecret()
    {
        var sut = CreateSink(new RecordingHttpMessageHandler(HttpStatusCode.Unauthorized));

        await sut.OnCreatedAsync(Entries());

        _breaker.Get("nightscout", Tenant).Should().Be(ConnectorWriteBackPause.NeedsApiSecret);
    }

    [Fact]
    public async Task AWrongSecretRefusedWith401_PausesAsRefused()
    {
        _config.ApiSecret = "wrong-secret-12345";
        var sut = CreateSink(new RecordingHttpMessageHandler(HttpStatusCode.Unauthorized));

        await sut.OnCreatedAsync(Entries());

        _breaker.Get("nightscout", Tenant).Should().Be(ConnectorWriteBackPause.ApiSecretRefused);
    }

    [Fact]
    public async Task APauseForOneTenant_LeavesAnotherTenantWriting()
    {
        var refused = CreateSink(new RecordingHttpMessageHandler(HttpStatusCode.Unauthorized));
        await refused.OnCreatedAsync(Entries());

        var accepted = new RecordingHttpMessageHandler();
        await CreateSink(accepted, OtherTenant).OnCreatedAsync(Entries());

        accepted.RequestCount.Should().Be(1);
        _breaker.Get("nightscout", OtherTenant).Should().BeNull();
    }

    [Fact]
    public async Task A401_IsNotCountedAgainstTheCircuitBreaker()
    {
        var sut = CreateSink(new RecordingHttpMessageHandler(HttpStatusCode.Unauthorized));

        await sut.OnCreatedAsync(Entries());

        _breaker.IsOpen(Tenant, NightscoutBreakerTraffic.WriteBack).Should().BeFalse();
    }

    [Fact]
    public async Task SavingTheConnectorConfiguration_ResumesWriteBack_WithoutSendingWhatWasPaused()
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.Unauthorized);
        var sut = CreateSink(handler);
        await sut.OnCreatedAsync(Entries());
        await sut.OnCreatedAsync(Entries());
        await sut.OnCreatedAsync(Entries());
        handler.RequestCount.Should().Be(1);

        _breaker.Invalidate("nightscout", Tenant);

        _breaker.Get("nightscout", Tenant).Should().BeNull();
        handler.RequestCount.Should().Be(1, "the writes made during the pause are not sent on resume");
        await sut.OnCreatedAsync(Entries());
        handler.RequestCount.Should().Be(2);
    }

    [Fact]
    public async Task SavingAnotherConnectorsConfiguration_DoesNotResumeWriteBack()
    {
        await CreateSink(new RecordingHttpMessageHandler(HttpStatusCode.Unauthorized)).OnCreatedAsync(Entries());

        _breaker.Invalidate("dexcom", Tenant);
        _breaker.Invalidate("nightscout", OtherTenant);

        _breaker.Get("nightscout", Tenant).Should().NotBeNull();
    }

    [Fact]
    public async Task APauseForNightscout_IsNotReportedForAnotherConnector()
    {
        await CreateSink(new RecordingHttpMessageHandler(HttpStatusCode.Unauthorized)).OnCreatedAsync(Entries());

        _breaker.Get("dexcom", Tenant).Should().BeNull();
    }

    [Fact]
    public async Task A401ThatLandsAfterASave_PausesOnlyTheSecretItWasSentWith()
    {
        _config.ApiSecret = "old-secret-12345";
        var saved = new RecordingHttpMessageHandler
        {
            RespondTo = (_, _) =>
            {
                _breaker.Invalidate("nightscout", Tenant);
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            },
        };
        var oldSecretSink = CreateSink(saved);
        await oldSecretSink.OnCreatedAsync(Entries());

        var accepted = new RecordingHttpMessageHandler();
        var newSecretSink = CreateSink(
            accepted,
            config: new NightscoutConnectorConfiguration
            {
                Url = _config.Url,
                ApiSecret = "new-secret-12345",
                WriteBackEnabled = true,
            });
        await newSecretSink.OnCreatedAsync(Entries());

        accepted.RequestCount.Should().Be(1);
        saved.RequestCount.Should().Be(1);
        _breaker.Get("nightscout", Tenant).Should().BeNull("an accepted write shows the held secret works");
    }

    [Fact]
    public async Task AReplicaThatNeverSawTheSave_StopsReportingAPauseOnceTheNewSecretWrites()
    {
        _config.ApiSecret = "old-secret-12345";
        await CreateSink(new RecordingHttpMessageHandler(HttpStatusCode.Unauthorized)).OnCreatedAsync(Entries());
        _breaker.Get("nightscout", Tenant).Should().Be(ConnectorWriteBackPause.ApiSecretRefused);

        var accepted = new RecordingHttpMessageHandler();
        await CreateSink(
            accepted,
            config: new NightscoutConnectorConfiguration
            {
                Url = _config.Url,
                ApiSecret = "new-secret-12345",
                WriteBackEnabled = true,
            }).OnCreatedAsync(Entries());

        accepted.RequestCount.Should().Be(1);
        _breaker.Get("nightscout", Tenant).Should().BeNull();
    }

    [Fact]
    public async Task APauseForTheSecretHeld_IsNotEndedByAnAcceptanceForThatSameSecret()
    {
        _config.ApiSecret = "old-secret-12345";
        await CreateSink(new RecordingHttpMessageHandler(HttpStatusCode.Unauthorized)).OnCreatedAsync(Entries());

        _breaker.ResumeUnlessPausedFor(Tenant, NightscoutCircuitBreaker.Fingerprint("old-secret-12345"));

        _breaker.Get("nightscout", Tenant).Should().NotBeNull();
    }

    [Fact]
    public async Task ATenantWhoseSecretChanged_WritesWhileAnotherTenantsPauseStands()
    {
        _config.ApiSecret = "old-secret-12345";
        await CreateSink(new RecordingHttpMessageHandler(HttpStatusCode.Unauthorized)).OnCreatedAsync(Entries());
        await CreateSink(new RecordingHttpMessageHandler(HttpStatusCode.Unauthorized), OtherTenant).OnCreatedAsync(Entries());

        var accepted = new RecordingHttpMessageHandler();
        await CreateSink(
            accepted,
            config: new NightscoutConnectorConfiguration
            {
                Url = _config.Url,
                ApiSecret = "new-secret-12345",
                WriteBackEnabled = true,
            }).OnCreatedAsync(Entries());

        accepted.RequestCount.Should().Be(1);
        _breaker.Get("nightscout", Tenant).Should().BeNull();
        _breaker.Get("nightscout", OtherTenant).Should().NotBeNull();
    }

    [Fact]
    public void TheFingerprint_IsNotTheHeaderValueTheUpstreamAccepts()
    {
        const string secret = "a-secret-1234567";
        var header = NightscoutConnectorService.ApiSecretHeaderValue(secret);

        var fingerprint = NightscoutCircuitBreaker.Fingerprint(secret);

        fingerprint.Should().NotBeEmpty().And.NotBe(header).And.NotContain(secret);
        fingerprint.Should().Be(NightscoutCircuitBreaker.Fingerprint(secret));
        NightscoutCircuitBreaker.Fingerprint("another-secret-12").Should().NotBe(fingerprint);
        NightscoutCircuitBreaker.Fingerprint("  ").Should().BeEmpty();
    }
}
