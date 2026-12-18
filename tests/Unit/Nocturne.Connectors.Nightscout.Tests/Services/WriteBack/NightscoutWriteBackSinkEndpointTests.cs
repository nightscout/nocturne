using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services.WriteBack;

/// <summary>
/// One pass over every concrete sink: the v1 endpoint it targets, whether it filters
/// connector-sourced records, and the blast radius of the shared circuit breaker.
/// A wrong endpoint or a missing skip rule shows up as duplicated or missing data in
/// the tenant's legacy instance while both systems are live.
/// </summary>
[Trait("Category", "Unit")]
public class NightscoutWriteBackSinkEndpointTests
{
    private readonly NightscoutConnectorConfiguration _config = new()
    {
        Url = "https://nightscout.example.com",
        ApiSecret = "test-secret-12345",
        WriteBackEnabled = true,
        WriteBackBatchSize = 50
    };

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    private readonly NightscoutCircuitBreaker _breaker;

    public NightscoutWriteBackSinkEndpointTests()
    {
        _breaker = new NightscoutCircuitBreaker(_time);
    }

    private static IConnectorConfigurationLoader<NightscoutConnectorConfiguration> LoaderFor(
        NightscoutConnectorConfiguration config)
    {
        var loader = new Mock<IConnectorConfigurationLoader<NightscoutConnectorConfiguration>>();
        loader.Setup(l => l.LoadForTenantAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);
        return loader.Object;
    }

    private HttpClient Client(RecordingHttpMessageHandler handler)
        => new(handler) { BaseAddress = new Uri(_config.Url) };

    private NightscoutEntryWriteBackSink EntrySink(
        RecordingHttpMessageHandler h, NightscoutConnectorConfiguration? c = null, Guid tenantId = default)
        => new(Client(h), LoaderFor(c ?? _config), _breaker, TenantAccessor(tenantId), NullLogger<NightscoutEntryWriteBackSink>.Instance);

    private static ITenantAccessor TenantAccessor(Guid tenantId)
    {
        var accessor = new Mock<ITenantAccessor>();
        accessor.SetupGet(a => a.TenantId).Returns(tenantId);
        return accessor.Object;
    }

    private NightscoutTreatmentWriteBackSink TreatmentSink(RecordingHttpMessageHandler h)
        => new(Client(h), LoaderFor(_config), _breaker, Mock.Of<ITenantAccessor>(), Mock.Of<IWriteBackSentRecords>(), NullLogger<NightscoutTreatmentWriteBackSink>.Instance);

    private NightscoutDeviceStatusWriteBackSink DeviceStatusSink(RecordingHttpMessageHandler h)
        => new(Client(h), LoaderFor(_config), _breaker, Mock.Of<ITenantAccessor>(), NullLogger<NightscoutDeviceStatusWriteBackSink>.Instance);

    private NightscoutProfileWriteBackSink ProfileSink(RecordingHttpMessageHandler h)
        => new(Client(h), LoaderFor(_config), _breaker, Mock.Of<ITenantAccessor>(), NullLogger<NightscoutProfileWriteBackSink>.Instance);

    private NightscoutFoodWriteBackSink FoodSink(RecordingHttpMessageHandler h)
        => new(Client(h), LoaderFor(_config), _breaker, Mock.Of<ITenantAccessor>(), NullLogger<NightscoutFoodWriteBackSink>.Instance);

    private NightscoutActivityWriteBackSink ActivitySink(RecordingHttpMessageHandler h)
        => new(Client(h), LoaderFor(_config), _breaker, Mock.Of<ITenantAccessor>(), NullLogger<NightscoutActivityWriteBackSink>.Instance);

    /// <summary>
    /// A tenant may store a bare host, and one whose name opens with the scheme's letters must
    /// still be read as a host: taken for an absolute URL it becomes a relative request and the
    /// write-back lands somewhere other than the tenant's instance.
    /// </summary>
    [Fact]
    public async Task EntrySink_SchemelessHostNamedLikeAScheme_PostsToThatHost()
    {
        var handler = new RecordingHttpMessageHandler();
        var config = new NightscoutConnectorConfiguration
        {
            Url = "httpbin.example.com",
            ApiSecret = "test-secret-12345",
            WriteBackEnabled = true,
            WriteBackBatchSize = 50
        };

        await EntrySink(handler, config).OnCreatedAsync(
            new Entry { Id = "1", Sgv = 120, DataSource = "nocturne" });

        handler.Uris.Should().ContainSingle()
            .Which.Should().Be(new Uri("https://httpbin.example.com/api/v1/entries"));
    }

    /// <summary>
    /// A site readable and writable without a secret (one behind a proxy that admits a secret
    /// path) is sent no <c>api-secret</c>: the hash of an empty secret is a wrong secret.
    /// </summary>
    [Fact]
    public async Task EntrySink_WithNoSecret_SendsNoSecretHeader()
    {
        var handler = new RecordingHttpMessageHandler();
        var config = new NightscoutConnectorConfiguration
        {
            Url = "https://nightscout.example.com",
            WriteBackEnabled = true,
        };

        await EntrySink(handler, config).OnCreatedAsync(new Entry { Id = "1", Sgv = 120, DataSource = "nocturne" });

        handler.CarriedApiSecret.Should().ContainSingle().Which.Should().BeFalse();
    }

    [Fact]
    public async Task EntrySink_UnderASubPathWithAQuery_KeepsBoth()
    {
        var handler = new RecordingHttpMessageHandler();
        var config = new NightscoutConnectorConfiguration
        {
            Url = "https://nscout.example.com/AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI/?token=writer-abc123",
            WriteBackEnabled = true,
        };

        await EntrySink(handler, config).OnCreatedAsync(new Entry { Id = "1", Sgv = 120, DataSource = "nocturne" });

        handler.Uris.Should().ContainSingle().Which.Should().Be(new Uri(
            "https://nscout.example.com/AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI/api/v1/entries?token=writer-abc123"));
    }

    /// <summary>
    /// Stock Nightscout answers a request over plain <c>http</c> with a redirect to the same address
    /// over <c>https</c>. A site configured with its <c>http</c> address gets its writes there: the
    /// connector client follows that redirect with the body, the address's query and the secret
    /// (<see cref="LinkLocalGuardHandler"/>).
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task EntrySink_SiteConfiguredOverHttpThatRedirectsToHttps_WritesThere(HttpStatusCode redirect)
    {
        var handler = new RecordingHttpMessageHandler
        {
            Respond = uri => uri.Scheme == Uri.UriSchemeHttps
                ? new HttpResponseMessage(HttpStatusCode.OK)
                : new HttpResponseMessage(redirect)
                {
                    Headers = { Location = new Uri($"https://{uri.Host}{uri.PathAndQuery}") },
                },
        };
        var config = new NightscoutConnectorConfiguration
        {
            Url = "http://nightscout.example.com/?token=writer-abc123",
            ApiSecret = "test-secret-12345",
            WriteBackEnabled = true,
        };
        var guard = new LinkLocalGuardHandler(
            NullLogger<LinkLocalGuardHandler>.Instance,
            (_, _) => ValueTask.FromResult<IReadOnlyList<IPAddress>>([IPAddress.Parse("93.184.216.34")]))
        {
            InnerHandler = handler,
        };
        var sink = new NightscoutEntryWriteBackSink(
            new HttpClient(guard), LoaderFor(config), _breaker, Mock.Of<ITenantAccessor>(), NullLogger<NightscoutEntryWriteBackSink>.Instance);

        await sink.OnCreatedAsync(new Entry { Id = "1", Sgv = 120, DataSource = "nocturne" });

        handler.Uris.Should().Equal(
            new Uri("http://nightscout.example.com/api/v1/entries?token=writer-abc123"),
            new Uri("https://nightscout.example.com/api/v1/entries?token=writer-abc123"));
        handler.Methods.Should().Equal(HttpMethod.Post, HttpMethod.Post);
        handler.Bodies[1].Should().Be(handler.Bodies[0]).And.Contain("120");
        handler.CarriedApiSecret.Should().Equal(true, true);
    }

    [Fact]
    public async Task EntrySink_PostsToV1Entries()
    {
        var handler = new RecordingHttpMessageHandler();

        await EntrySink(handler).OnCreatedAsync(new Entry { Id = "1", Sgv = 120, DataSource = "nocturne" });

        handler.Uris.Should().ContainSingle().Which.AbsolutePath.Should().Be("/api/v1/entries");
    }

    [Fact]
    public async Task TreatmentSink_PostsToV1Treatments()
    {
        var handler = new RecordingHttpMessageHandler();

        await TreatmentSink(handler).OnCreatedAsync(
            new Treatment { Id = "1", EventType = "Correction Bolus", DataSource = "nocturne" });

        handler.Uris.Should().ContainSingle().Which.AbsolutePath.Should().Be("/api/v1/treatments");
    }

    [Fact]
    public async Task DeviceStatusSink_PostsToV1DeviceStatus()
    {
        var handler = new RecordingHttpMessageHandler();

        await DeviceStatusSink(handler).OnCreatedAsync(new DeviceStatus { Id = "1", Device = "pump" });

        handler.Uris.Should().ContainSingle().Which.AbsolutePath.Should().Be("/api/v1/devicestatus");
    }

    [Fact]
    public async Task ProfileSink_PostsToV1Profile()
    {
        var handler = new RecordingHttpMessageHandler();

        await ProfileSink(handler).OnCreatedAsync(new Profile { Id = "1", DefaultProfile = "Default" });

        handler.Uris.Should().ContainSingle().Which.AbsolutePath.Should().Be("/api/v1/profile");
    }

    [Fact]
    public async Task FoodSink_PostsToV1Food()
    {
        var handler = new RecordingHttpMessageHandler();

        await FoodSink(handler).OnCreatedAsync(new Food { Id = "1", Name = "Apple" });

        handler.Uris.Should().ContainSingle().Which.AbsolutePath.Should().Be("/api/v1/food");
    }

    [Fact]
    public async Task ActivitySink_PostsToV1Activity()
    {
        var handler = new RecordingHttpMessageHandler();

        await ActivitySink(handler).OnCreatedAsync(new Activity { Id = "1", Type = "Exercise" });

        handler.Uris.Should().ContainSingle().Which.AbsolutePath.Should().Be("/api/v1/activity");
    }

    [Fact]
    public async Task TreatmentSink_SkipsAPulledTreatmentOfAnotherUploadersRecord()
    {
        var handler = new RecordingHttpMessageHandler();
        var pulled = new Treatment
        {
            Id = "1",
            EventType = "Correction Bolus",
            DataSource = "aaps-uploader",
            PulledFromNightscout = true,
        };

        await TreatmentSink(handler).OnCreatedAsync(pulled);
        await TreatmentSink(handler).OnUpdatedAsync(pulled);

        handler.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task TreatmentSink_SkipsRecordsSourcedFromTheNightscoutConnector()
    {
        var handler = new RecordingHttpMessageHandler();

        await TreatmentSink(handler).OnCreatedAsync(new Treatment
        {
            Id = "1",
            EventType = "Correction Bolus",
            DataSource = DataSources.NightscoutConnector
        });

        handler.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task DeviceStatusSink_SkipsRecordsSourcedFromTheNightscoutConnector()
    {
        var handler = new RecordingHttpMessageHandler();

        await DeviceStatusSink(handler).OnCreatedAsync(
            new DeviceStatus { Id = "1", Device = "pump", DataSource = DataSources.NightscoutConnector });

        handler.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task DeviceStatusSink_SkipsAnUpdateSourcedFromTheNightscoutConnector()
    {
        var handler = new RecordingHttpMessageHandler();

        await DeviceStatusSink(handler).OnUpdatedAsync(
            new DeviceStatus { Id = "1", Device = "pump", DataSource = DataSources.NightscoutConnector });

        handler.RequestCount.Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(DataSources.DexcomConnector)]
    public async Task DeviceStatusSink_WritesBackAnUploadAndAnotherConnectorsRecords(string? dataSource)
    {
        var handler = new RecordingHttpMessageHandler();

        await DeviceStatusSink(handler).OnCreatedAsync(new[]
        {
            new DeviceStatus { Id = "1", Device = "pump", DataSource = dataSource },
            new DeviceStatus { Id = "2", Device = "pump", DataSource = DataSources.NightscoutConnector },
        });

        handler.RequestCount.Should().Be(1);
        handler.Bodies.Should().ContainSingle().Which.Should().Contain("\"identifier\":\"1\"").And.NotContain("\"identifier\":\"2\"");
    }

    [Fact]
    public async Task ActivitySink_SkipsRecordsSourcedFromTheNightscoutConnector()
    {
        var handler = new RecordingHttpMessageHandler();
        var pulled = new Activity { Id = "1", Type = "Exercise", DataSource = DataSources.NightscoutConnector };

        await ActivitySink(handler).OnCreatedAsync(pulled);
        await ActivitySink(handler).OnCreatedAsync([pulled]);
        await ActivitySink(handler).OnUpdatedAsync(pulled);

        handler.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task ActivitySink_SkipsAPulledActivityOfAnotherUploadersRecord()
    {
        var handler = new RecordingHttpMessageHandler();
        var pulled = new Activity { Id = "1", Type = "Exercise", DataSource = "xdrip", PulledFromNightscout = true };

        await ActivitySink(handler).OnCreatedAsync(pulled);
        await ActivitySink(handler).OnCreatedAsync([pulled]);
        await ActivitySink(handler).OnUpdatedAsync(pulled);

        handler.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task FoodSink_SkipsRecordsSourcedFromTheNightscoutConnector()
    {
        var handler = new RecordingHttpMessageHandler();
        var pulled = new Food { Id = "1", Name = "Apple", DataSource = DataSources.NightscoutConnector };

        await FoodSink(handler).OnCreatedAsync(pulled);
        await FoodSink(handler).OnCreatedAsync([pulled]);
        await FoodSink(handler).OnUpdatedAsync(pulled);

        handler.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task ProfileSink_SkipsRecordsSourcedFromTheNightscoutConnector()
    {
        var handler = new RecordingHttpMessageHandler();
        var pulled = PublishedProfile("1", "Default", DataSources.NightscoutConnector);

        await ProfileSink(handler).OnCreatedAsync(pulled);
        await ProfileSink(handler).OnCreatedAsync([pulled]);
        await ProfileSink(handler).OnUpdatedAsync(pulled);

        handler.RequestCount.Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(DataSources.DexcomConnector)]
    public async Task ActivitySink_WritesBackAnUploadAndAnotherConnectorsRecords(string? dataSource)
    {
        var handler = new RecordingHttpMessageHandler();

        await ActivitySink(handler).OnCreatedAsync(new[]
        {
            new Activity { Id = "1", Type = "Exercise", DataSource = dataSource },
            new Activity { Id = "2", Type = "Exercise", DataSource = DataSources.NightscoutConnector },
        });

        handler.Bodies.Should().ContainSingle().Which.Should().Contain("\"_id\":\"1\"").And.NotContain("\"_id\":\"2\"");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(DataSources.DexcomConnector)]
    public async Task FoodSink_WritesBackAnUploadAndAnotherConnectorsRecords(string? dataSource)
    {
        var handler = new RecordingHttpMessageHandler();

        await FoodSink(handler).OnCreatedAsync(new[]
        {
            new Food { Id = "1", Name = "Apple", DataSource = dataSource },
            new Food { Id = "2", Name = "Pear", DataSource = DataSources.NightscoutConnector },
        });

        handler.Bodies.Should().ContainSingle().Which.Should().Contain("Apple").And.NotContain("Pear");
    }

    private static Profile PublishedProfile(string id, string name, string? source)
    {
        var profile = new Profile { Id = id, DefaultProfile = name };
        profile.PublishedBy(source);
        return profile;
    }

    [Theory]
    [InlineData(null)]
    [InlineData(DataSources.DexcomConnector)]
    public async Task ProfileSink_WritesBackAnUploadAndAnotherConnectorsRecords(string? dataSource)
    {
        var handler = new RecordingHttpMessageHandler();

        await ProfileSink(handler).OnCreatedAsync(new[]
        {
            PublishedProfile("1", "Mine", dataSource),
            PublishedProfile("2", "Pulled", DataSources.NightscoutConnector),
        });

        handler.Bodies.Should().ContainSingle().Which.Should().Contain("Mine").And.NotContain("Pulled");
    }

    /// <summary>
    /// The breaker is a singleton shared by every sink, so failures writing one
    /// collection suspend write-back of all the others.
    /// </summary>
    [Fact]
    public async Task FailuresOnOneSink_SuspendWriteBackOnEveryOtherSink()
    {
        var failing = new RecordingHttpMessageHandler(HttpStatusCode.InternalServerError);
        var entrySink = EntrySink(failing);

        for (var i = 0; i < 5; i++)
            await entrySink.OnCreatedAsync(new Entry { Id = "1", Sgv = 120, DataSource = "nocturne" });

        var treatments = new RecordingHttpMessageHandler();
        var deviceStatus = new RecordingHttpMessageHandler();

        await TreatmentSink(treatments).OnCreatedAsync(
            new Treatment { Id = "1", EventType = "Correction Bolus", DataSource = "nocturne" });
        await DeviceStatusSink(deviceStatus).OnCreatedAsync(new DeviceStatus { Id = "1", Device = "pump" });

        _breaker.IsOpen(Guid.Empty, NightscoutBreakerTraffic.WriteBack).Should().BeTrue();
        treatments.RequestCount.Should().Be(0);
        deviceStatus.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task OneTenantsFailures_LeaveWriteBackOpenForADifferentTenant()
    {
        var tenantA = new RecordingHttpMessageHandler(HttpStatusCode.InternalServerError);
        var tenantAId = Guid.NewGuid();
        var sinkA = EntrySink(tenantA, tenantId: tenantAId);

        for (var i = 0; i < 5; i++)
            await sinkA.OnCreatedAsync(new Entry { Id = "1", Sgv = 120, DataSource = "nocturne" });

        var tenantBConfig = new NightscoutConnectorConfiguration
        {
            Url = "https://tenant-b.example.com",
            ApiSecret = "another-secret",
            WriteBackEnabled = true,
            WriteBackBatchSize = 50
        };
        var tenantB = new RecordingHttpMessageHandler();

        await EntrySink(tenantB, tenantBConfig, Guid.NewGuid())
            .OnCreatedAsync(new Entry { Id = "2", Sgv = 130, DataSource = "nocturne" });

        _breaker.IsOpen(tenantAId, NightscoutBreakerTraffic.WriteBack).Should().BeTrue();
        tenantB.RequestCount.Should().Be(1);
    }

    /// <summary>
    /// Integration seam: the API registers write-back behind the collection's own sink
    /// inside a <see cref="CompositeDataEventSink{T}"/> (ServiceRegistrationExtensions,
    /// the IDataEventSink&lt;Entry&gt; factory). A throwing sink is placed first so the
    /// composite's isolation actually has to catch something, and the spy sits after
    /// write-back so it only fires if the fan-out reaches past both.
    /// </summary>
    [Fact]
    public async Task CompositeSink_ReachesEverySinkPastAThrowingOne()
    {
        var handler = new RecordingHttpMessageHandler(HttpStatusCode.ServiceUnavailable);
        var exploding = new ThrowingEntrySink();
        var spy = new SpyEntrySink();
        var composite = new CompositeDataEventSink<Entry>(
            [exploding, EntrySink(handler), spy],
            NullLogger<CompositeDataEventSink<Entry>>.Instance);

        var act = async () => await composite.OnCreatedAsync(
            new List<Entry> { new() { Id = "1", Sgv = 120, DataSource = "nocturne" } });

        await act.Should().NotThrowAsync();
        exploding.Invoked.Should().BeTrue();
        handler.RequestCount.Should().Be(1, "write-back must still run after a sink threw");
        spy.CreatedBatches.Should().Be(1, "sinks registered after write-back must still run");
    }

    private sealed class ThrowingEntrySink : IDataEventSink<Entry>
    {
        public bool Invoked { get; private set; }

        public Task OnCreatedAsync(IReadOnlyList<Entry> items, CancellationToken ct = default)
        {
            Invoked = true;
            throw new InvalidOperationException("sink failure");
        }
    }

    private sealed class SpyEntrySink : IDataEventSink<Entry>
    {
        public int CreatedBatches { get; private set; }

        public Task OnCreatedAsync(IReadOnlyList<Entry> items, CancellationToken ct = default)
        {
            CreatedBatches++;
            return Task.CompletedTask;
        }
    }
}
