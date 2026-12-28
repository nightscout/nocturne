using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.Connectors;
using Nocturne.API.Services.Migration;
using Nocturne.API.Services.Realtime;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services.WriteBack;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Tests.Shared.Infrastructure;
using Nocturne.Tests.Shared.Mocks;

namespace Nocturne.API.Tests.Services.Connectors;

/// <summary>
/// The configuration holds only the shown form of an address, so every reader takes it in full from
/// <see cref="IConnectorConfigurationService.GetConfigurationAsync"/>: the loader that sync, the
/// realtime listener and the write-back sinks bind, and the import from the connector.
/// </summary>
[Trait("Category", "Unit")]
public class ConnectorAddressReadersTests : IDisposable
{
    private const string Nightscout = "nightscout";
    private const string PathSecret = "AGYLdvgzOeq24CB8XwYVaZDkXyxFxPGI";
    private const string Url = $"https://mine.example/{PathSecret}/?token=synthetic-token";
    private const string RealtimeUrl = "https://live.example:8443/s3cr3t";

    private static readonly string Configuration = JsonSerializer.Serialize(
        new { url = Url, realtimeUrl = RealtimeUrl, writeBackEnabled = true, historyDays = 30 });

    private readonly SqliteTestDatabase _db;
    private readonly NocturneDbContext _dbContext;
    private readonly ConnectorConfigurationService _service;

    public ConnectorAddressReadersTests()
    {
        _ = typeof(NightscoutConnectorConfiguration);

        _db = TestDbContextFactory.CreateSqlite();
        var tenantId = Guid.CreateVersion7();
        _dbContext = _db.CreateContext(tenantId);
        _dbContext.Tenants.Add(new TenantEntity { Id = tenantId, Slug = "readers", DisplayName = "Readers", IsActive = true });
        _dbContext.SaveChanges();

        _service = new ConnectorConfigurationService(
            new ConnectorConfigurationRepository(_dbContext.AsFactory(), time: TimeProvider.System),
            new SubjectRepository(_dbContext.AsFactory(), AccountLinkRoutes.Off, time: TimeProvider.System),
            new OAuthGrantRepository(_dbContext.AsFactory()),
            new MarkingSecrets(),
            Mock.Of<ISignalRBroadcastService>(),
            new AuditContext(),
            Mock.Of<ITenantAccessor>(),
            new ConfigurationBuilder().Build(),
            FixedOnlySite.Yes,
            NoPrivateOrigins.Instance,
            Mock.Of<IHostEnvironment>(),
            [],
            TimeProvider.System,
            NullLogger<ConnectorConfigurationService>.Instance);
    }

    public void Dispose()
    {
        _dbContext.Dispose();
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task The_loader_a_connector_binds_gives_each_address_in_full()
    {
        await _service.SaveConfigurationAsync(Nightscout, JsonDocument.Parse(Configuration));
        (await StoredConfigurationAsync()).Should().NotContain(PathSecret);

        var config = await Loader().LoadForTenantAsync(CancellationToken.None);

        config.Url.Should().Be(Url);
        config.RealtimeUrl.Should().Be(RealtimeUrl);
    }

    [Fact]
    public async Task The_loader_stops_for_a_row_with_missing_ciphertext()
    {
        _dbContext.ConnectorConfigurations.Add(new ConnectorConfigurationEntity
        {
            Id = Guid.CreateVersion7(),
            TenantId = _dbContext.TenantId,
            ConnectorName = Nightscout,
            ConfigurationJson = Configuration,
        });
        await _dbContext.SaveChangesAsync();

        var config = await Loader().LoadForTenantAsync(CancellationToken.None);

        config.Url.Should().BeEmpty();
        config.Enabled.Should().BeFalse();
        var stored = await _service.GetStoredAsync(Nightscout);
        stored!.Response.UnreadableAddresses.Should().BeEquivalentTo("url", "realtimeUrl");
        stored.Unreadable.Should().BeEmpty();
        (await StoredConfigurationAsync()).Should().Be(Configuration);
    }

    [Fact]
    public async Task A_missing_realtime_ciphertext_keeps_the_Nightscout_fallback_to_its_readable_url()
    {
        await _service.SaveConfigurationAsync(Nightscout, JsonDocument.Parse(Configuration));
        var row = await _dbContext.ConnectorConfigurations.SingleAsync();
        row.EncryptedAddressesJson = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["url"] = MarkingSecrets.Mark + Url,
        });
        await _dbContext.SaveChangesAsync();

        var config = await Loader().LoadForTenantAsync(CancellationToken.None);

        config.Url.Should().Be(Url);
        config.RealtimeUrl.Should().BeEmpty();
        config.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task A_write_back_sink_sends_to_the_site_under_the_full_address()
    {
        await _service.SaveConfigurationAsync(Nightscout, JsonDocument.Parse(Configuration));
        var handler = new RecordingHandler();
        var sink = new NightscoutEntryWriteBackSink(
            new HttpClient(handler) { BaseAddress = new Uri("https://mine.example/") },
            Loader(),
            new NightscoutCircuitBreaker(TimeProvider.System),
            Mock.Of<ITenantAccessor>(),
            NeverRetyped.Keys(),
            NullLogger<NightscoutEntryWriteBackSink>.Instance);

        await sink.OnCreatedAsync(new Entry { Id = "1", Sgv = 120, DataSource = "nocturne" });

        handler.Uris.Should().ContainSingle().Which.Should()
            .Be(new Uri($"https://mine.example/{PathSecret}/api/v1/entries?token=synthetic-token"));
    }

    [Fact]
    public async Task The_import_from_the_connector_reads_the_url_in_full()
    {
        await _service.SaveConfigurationAsync(Nightscout, JsonDocument.Parse(Configuration));

        var source = await NightscoutConnectorSource.ReadAsync(_service, Nightscout, CancellationToken.None);

        source!.Url.Should().Be(Url);
        source.HistoryDays.Should().Be(30);
    }

    private ConnectorConfigurationLoader<NightscoutConnectorConfiguration> Loader()
    {
        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.SetupGet(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());
        registration.SetupGet(r => r.ConnectorName).Returns("Nightscout");
        return new ConnectorConfigurationLoader<NightscoutConnectorConfiguration>(
            registration.Object,
            ConnectorStoreFailures<IConnectorConfigurationService>.Over(_service),
            NullLogger<ConnectorConfigurationLoader<NightscoutConnectorConfiguration>>.Instance,
            TimeProvider.System);
    }

    private async Task<string> StoredConfigurationAsync() =>
        (await _dbContext.ConnectorConfigurations.AsNoTracking().SingleAsync()).ConfigurationJson;

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> Uris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uris.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("[]") });
        }
    }
}
