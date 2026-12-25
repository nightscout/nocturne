using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.GlookoXt.Configurations;
using Nocturne.Connectors.GlookoXt.Models;
using Nocturne.Connectors.GlookoXt.Services;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>Glooko XT syncs run through the connector into the store.</summary>
[Trait("Category", "Unit")]
public sealed class GlookoXtResyncTests : IDisposable
{
    private readonly SqliteTreatmentStore _store = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero));
    private readonly DateTime _start;
    private readonly GlookoXtConnectorService _service;
    private List<GlookoXtRecord> _records = [];

    public GlookoXtResyncTests()
    {
        _start = _clock.GetUtcNow().UtcDateTime.AddHours(-10);
        var session = new Mock<IGlookoXtSession>();
        session.Setup(s => s.GetCollectedDataAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _records);
        session.Setup(s => s.GetProductsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        session.Setup(s => s.GetAccountAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlookoXtAccount { BloodGlucoseUnit = "mg/dl" });
        session.Setup(s => s.ExportRecordsAsync(
                It.IsAny<DateOnly>(), It.IsAny<DateOnly>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GlookoXtExport());
        var client = new Mock<IGlookoXtDataClient>();
        client.Setup(c => c.ConnectAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(session.Object);

        var publisher = new Mock<IConnectorPublisher> { DefaultValue = DefaultValue.Mock };
        publisher.SetupGet(p => p.IsAvailable).Returns(true);
        publisher.SetupGet(p => p.Treatments).Returns(_store.Publisher);
        publisher.SetupGet(p => p.State).Returns(new InMemoryConnectorStateStore());
        var resolver = new ConnectorServerResolver<GlookoXtConnectorConfiguration>(null, null, null);
        _service = new GlookoXtConnectorService(
            new HttpClient(), resolver, NullLogger<GlookoXtConnectorService>.Instance, Mock.Of<IRetryDelayStrategy>(),
            new GlookoXtAuthTokenProvider(
                new HttpClient(), new ConnectorTokenCache(_clock), resolver, ResolvedTenant.Accessor(),
                NullLogger<GlookoXtAuthTokenProvider>.Instance, Mock.Of<IRetryDelayStrategy>(), _clock),
            client.Object, _clock, publisher.Object);
    }

    public void Dispose() => _store.Dispose();

    private GlookoXtRecord Rate(long id, int hour, double rate) => new()
    {
        Id = id,
        BasalRate = rate,
        RecordedAt = _start.AddHours(hour).ToString("O", CultureInfo.InvariantCulture),
    };

    private async Task<List<(double Rate, double From, double? To)>> SyncAsync(params GlookoXtRecord[] records)
    {
        _records = [.. records];
        _clock.Advance(TimeSpan.FromMinutes(15));
        var result = await _service.SyncDataAsync(
            new SyncRequest(),
            new GlookoXtConnectorConfiguration { Enabled = true, Email = "p@example.com", AccessToken = "a.b.c" },
            CancellationToken.None);
        result.Success.Should().BeTrue(string.Join("; ", result.Errors));

        var rows = await _store.Context.TempBasals.AsNoTracking().OrderBy(t => t.Timestamp).ToListAsync();
        return [.. rows.Select(t => (t.Rate ?? -1, (t.Timestamp - _start).TotalHours, (t.EndTimestamp - _start)?.TotalHours))];
    }

    [Fact]
    public async Task TheRateThatWasNewest_GetsItsEndInTheStore_AndARateThatIsGoneGoes()
    {
        (await SyncAsync(Rate(1, 0, 0.8), Rate(2, 2, 0.4))).Should().Equal((0.8, 0, 2), (0.4, 2, null));

        (await SyncAsync(Rate(1, 0, 0.8), Rate(2, 2, 0.4), Rate(3, 5, 0))).Should().Equal((0.8, 0, 2), (0.4, 2, 5), (0, 5, null));

        (await SyncAsync(Rate(1, 0, 0.8), Rate(3, 5, 0))).Should().Equal((0.8, 0, 5), (0, 5, null));
    }

    [Fact]
    public async Task ARecordThatDoesNotRead_DeletesNoStoredRate()
    {
        await SyncAsync(Rate(1, 0, 0.8), Rate(2, 2, 0.4), Rate(3, 5, 0));

        var unreadable = new GlookoXtRecord { Id = 2, BasalRate = 0.4, RecordedAt = "yesterday" };

        (await SyncAsync(Rate(1, 0, 0.8), unreadable, Rate(3, 5, 0))).Should().HaveCount(3);
    }
}
