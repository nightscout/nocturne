using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Nightscout.Configurations;
using Nocturne.Connectors.Nightscout.Services;
using Nocturne.Connectors.Nightscout.Tests.TestSupport;
using Nocturne.Core.Contracts.Connectors;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.Connectors.Nightscout.Tests.Services;

/// <summary>
/// The Combo Boluses of a source are read again once, over the whole history, and offered to the recent publish, which
/// writes the ones stored without their extended part.
/// </summary>
public class NightscoutComboBolusHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 30, 0, TimeSpan.Zero);

    private readonly FakeNightscoutTreatments _upstream = new("15.0.8") { Now = Now };
    private readonly FakeTimeProvider _clock = new(Now);
    private readonly InMemoryConnectorStateStore _state = new();
    private readonly RecordLookups _lookups = new();
    private readonly List<Treatment> _offered = [];
    private readonly NightscoutConnectorConfiguration _config =
        new() { Url = "https://combo.ns.example", ApiSecret = "secret", MaxCount = 10 };
    private DateTime? _latest = Now.UtcDateTime.AddMinutes(-5);
    private bool _refuses;

    public NightscoutComboBolusHistoryTests()
    {
        for (var i = 0; i < 25; i++)
        {
            _upstream.Add($"{i:x24}", Now.AddDays(-20 * (i + 1)), t =>
            {
                t["eventType"] = "Combo Bolus";
                t["enteredinsulin"] = 2;
                t["relative"] = 1;
                t["splitExt"] = 100;
                t["duration"] = 120;
            });
            _upstream.Add($"{i + 100:x24}", Now.AddDays(-20 * (i + 1)).AddHours(1), t =>
            {
                t["eventType"] = "Correction Bolus";
                t["insulin"] = 1;
            });
        }
    }

    private int ComboReads => _upstream.Reads.Count(uri => Uri.UnescapeDataString(uri.Query).Contains("find[eventType]=Combo Bolus"));

    [Fact]
    public async Task They_are_all_read_once_and_only_they_are_offered()
    {
        (await SyncAsync()).Success.Should().BeTrue();

        _offered.Select(t => t.Id).Should().BeEquivalentTo(Enumerable.Range(0, 25).Select(i => $"{i:x24}"));
        _offered.Should().OnlyContain(t => t.DataSource == "nightscout-connector");
        _state.Resume.Should().ContainKey(ConnectorResumeStateKeys.ComboBolusHistory);
        var reads = ComboReads;

        await SyncAsync();

        ComboReads.Should().Be(reads);
        _offered.Should().HaveCount(25);
    }

    [Fact]
    public async Task A_first_sync_reads_them_with_the_rest_of_the_history()
    {
        _latest = null;

        await SyncAsync();

        ComboReads.Should().Be(0);
        _state.Resume.Should().ContainKey(ConnectorResumeStateKeys.ComboBolusHistory);
    }

    [Fact]
    public async Task The_limit_of_the_history_holds_for_them()
    {
        _config.HistoryDays = 90;

        await SyncAsync();

        _offered.Should().HaveCount(4);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_that_fails_does_not_fail_the_sync_and_is_tried_again_an_hour_later(bool sourceFails)
    {
        if (sourceFails)
            _upstream.FailsWithBadGateway = query => query.Contains("Combo Bolus");
        else
            _refuses = true;

        (await SyncAsync()).Success.Should().BeTrue();

        _state.Resume.Should().NotContainKey(ConnectorResumeStateKeys.ComboBolusHistory);
        var reads = ComboReads;
        (_upstream.FailsWithBadGateway, _refuses) = (null, false);
        await SyncAsync();
        ComboReads.Should().Be(reads, "the last try is minutes old");

        _clock.Advance(TimeSpan.FromMinutes(61));
        await SyncAsync();

        _state.Resume.Should().ContainKey(ConnectorResumeStateKeys.ComboBolusHistory);
        _offered.Select(t => t.Id).Distinct().Should().HaveCount(25);
    }

    [Fact]
    public async Task A_sync_of_a_range_does_not_read_them()
    {
        await SyncAsync(new SyncRequest
        {
            From = Now.UtcDateTime.AddDays(-1),
            To = Now.UtcDateTime,
            DataTypes = [SyncDataType.Boluses],
        });

        ComboReads.Should().Be(0);
        _state.Resume.Should().NotContainKey(ConnectorResumeStateKeys.ComboBolusHistory);
    }

    private Task<SyncResult> SyncAsync(SyncRequest? request = null)
    {
        var treatments = new Mock<ITreatmentPublisher>();
        treatments
            .Setup(p => p.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _latest);
        treatments
            .Setup(p => p.GetOpenSpanTreatmentsAsync(
                It.IsAny<string>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        treatments
            .Setup(p => p.GetClosedSpanTreatmentsAsync(
                It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<StoredTreatmentKey?>(), It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        treatments
            .Setup(p => p.GetStoredTreatmentIdsAsync(
                It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, DateTime>());
        treatments
            .Setup(p => p.PublishTreatmentsAsync(
                It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        treatments
            .Setup(p => p.PublishRecentTreatmentsAsync(
                It.IsAny<IEnumerable<Treatment>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Treatment> batch, string _, WriteOrigin _, CancellationToken _) =>
            {
                if (_refuses)
                    return null;
                var offered = batch.ToList();
                _offered.AddRange(offered);
                return offered.Count;
            });

        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(Mock.Of<IGlucosePublisher>());
        publisher.Setup(p => p.Treatments).Returns(treatments.Object);
        publisher.Setup(p => p.Device).Returns(Mock.Of<IDevicePublisher>());
        publisher.Setup(p => p.Metadata).Returns(Mock.Of<IMetadataPublisher>());
        publisher.Setup(p => p.State).Returns(_state);
        var registration = new Mock<IConnectorRegistration<NightscoutConnectorConfiguration>>();
        registration.Setup(r => r.Defaults).Returns(new NightscoutConnectorConfiguration());

        return new NightscoutConnectorService(
                new HttpClient(_upstream, disposeHandler: false),
                Mock.Of<IConnectorServerResolver<NightscoutConnectorConfiguration>>(),
                NullLogger<NightscoutConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                registration.Object,
                _lookups,
                SettableTenantAccessor.Resolved(),
                _clock,
                publisher.Object)
            .SyncDataAsync(request ?? new SyncRequest { DataTypes = [SyncDataType.Boluses] }, _config, CancellationToken.None);
    }
}
