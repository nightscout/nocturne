using System.Globalization;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Connectors.MyLife.Services;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Services;

/// <summary>Where the syncs of an account start when mylife holds nothing new of one family of records.</summary>
public class MyLifeReadThroughTests
{
    private static readonly DateTime Now = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    private readonly List<MyLifeEvent> _events =
        [BolusAt(Now.AddMonths(-3)), BolusAt(Now.AddDays(-1))];

    private readonly List<Bolus> _boluses = [];
    private readonly List<SensorGlucose> _readings = [];
    private readonly InMemoryConnectorStateStore _state = new();
    private readonly MyLifeConnectorConfiguration _config = new MyLifeConnectorConfiguration
    {
        Username = "user@example.com",
        Password = "secret",
        PatientId = "patient-1",
    }.Only(SyncDataType.Glucose, SyncDataType.Boluses);

    private readonly FakeTimeProvider _clock = new(Now);
    private readonly MyLifeConnectorService _service;
    private MonthsAsked _source = null!;
    private bool _stores = true;

    public MyLifeReadThroughTests()
    {
        var treatments = new Mock<ITreatmentPublisher>();
        treatments.Setup(p => p.GetLatestTreatmentTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _boluses.Count > 0 ? _boluses.Max(bolus => bolus.Timestamp) : null);
        treatments.Setup(p => p.PublishBolusesAsync(
                It.IsAny<IEnumerable<Bolus>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<Bolus> records, string _, WriteOrigin _, CancellationToken _) =>
            {
                if (_stores)
                    _boluses.AddRange(records);
                return _stores;
            });

        var glucose = new Mock<IGlucosePublisher>();
        glucose.Setup(p => p.GetLatestEntryTimestampAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _readings.Count > 0 ? _readings.Max(reading => reading.Timestamp) : null);
        glucose.Setup(p => p.PublishSensorGlucoseAsync(
                It.IsAny<IEnumerable<SensorGlucose>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<SensorGlucose>, string, WriteOrigin, CancellationToken>((records, _, _, _) => _readings.AddRange(records))
            .ReturnsAsync(true);

        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Glucose).Returns(glucose.Object);
        publisher.Setup(p => p.Treatments).Returns(treatments.Object);
        publisher.Setup(p => p.Device).Returns(Mock.Of<IDevicePublisher>());
        publisher.Setup(p => p.Metadata).Returns(Mock.Of<IMetadataPublisher>());
        publisher.Setup(p => p.State).Returns(_state);

        (_service, _, _) = MyLifeSyncHarness.BuildService(
            new HttpClient(new SoapStubHandler(loginSucceeds: true)), Guid.NewGuid(),
            soap => _source = new MonthsAsked(soap, _events), publisher.Object, _clock);
    }

    [Fact]
    public async Task An_account_without_glucose_is_read_in_full_once()
    {
        (await FirstMonthAskedAsync()).Should().Be("202512");

        (await FirstMonthAskedAsync()).Should().Be("202606");
        (await FirstMonthAskedAsync()).Should().Be("202606");
    }

    [Fact]
    public async Task An_account_with_glucose_alone_is_read_in_full_once()
    {
        _events.Clear();
        _events.AddRange([ReadingAt(Now.AddMonths(-3)), ReadingAt(Now.AddDays(-1))]);

        (await FirstMonthAskedAsync()).Should().Be("202512");

        (await FirstMonthAskedAsync()).Should().Be("202606");
    }

    /// <summary>A first reading can be older than the newest event of the sync before it.</summary>
    [Fact]
    public async Task The_first_reading_that_arrives_later_is_stored()
    {
        await _service.SyncDataAsync(_config, CancellationToken.None);
        _events.Add(ReadingAt(Now.AddDays(-3)));

        await _service.SyncDataAsync(_config, CancellationToken.None);

        _readings.Should().ContainSingle();
    }

    /// <summary>The pump's data can reach mylife after readings of the next month did.</summary>
    [Fact]
    public async Task A_bolus_that_arrives_after_a_reading_of_the_next_month_is_stored()
    {
        _events.Add(ReadingAt(new DateTime(2026, 7, 1, 0, 5, 0, DateTimeKind.Utc)));
        _clock.SetUtcNow(new DateTimeOffset(2026, 7, 1, 0, 10, 0, TimeSpan.Zero));
        await _service.SyncDataAsync(_config, CancellationToken.None);
        var late = new DateTime(2026, 6, 30, 18, 0, 0, DateTimeKind.Utc);
        _events.Add(BolusAt(late));

        await _service.SyncDataAsync(_config, CancellationToken.None);

        _boluses.Should().Contain(bolus => bolus.Timestamp == late);
    }

    /// <summary>The recorded time lies a week back, and a family with newer records needs none of it again.</summary>
    [Fact]
    public async Task A_second_sync_publishes_only_from_the_newest_record_on()
    {
        _events.AddRange([ReadingAt(Now.AddDays(-5)), ReadingAt(Now.AddHours(-1))]);
        await _service.SyncDataAsync(_config, CancellationToken.None);
        _readings.RemoveAll(reading => reading.Timestamp < Now.AddDays(-1));

        await _service.SyncDataAsync(_config, CancellationToken.None);

        _readings.Should().OnlyContain(reading => reading.Timestamp > Now.AddDays(-1));
    }

    /// <summary>A sibling that stayed on moves the family's newest record past what this type still needs.</summary>
    [Fact]
    public async Task A_type_that_was_off_while_another_of_its_family_stored_records_resumes_where_it_was_left()
    {
        SyncDataType[] both = [SyncDataType.Boluses, SyncDataType.Notes];
        _config.Only(both);
        await _service.SyncDataAsync(_config, CancellationToken.None);
        _config.Only(SyncDataType.Boluses);
        _clock.Advance(TimeSpan.FromDays(61));
        var later = _clock.GetUtcNow().UtcDateTime;
        _events.Add(BolusAt(later.AddHours(-1)));
        await _service.SyncDataAsync(_config, CancellationToken.None);
        _config.Only(both);

        await _service.SyncDataAsync(
            new SyncRequest { From = later.AddHours(-3), To = later }, _config, CancellationToken.None);
        _source.Since.Month.Should().Be(8, "a range leaves what the type still needs to the next sync");

        (await FirstMonthAskedAsync()).Should().Be("202606");
    }

    [Fact]
    public async Task A_type_that_was_off_for_some_days_of_one_month_is_read_for_them()
    {
        SyncDataType[] both = [SyncDataType.Boluses, SyncDataType.Notes];
        _config.Only(both);
        await _service.SyncDataAsync(_config, CancellationToken.None);
        _config.Only(SyncDataType.Notes);
        _clock.Advance(TimeSpan.FromDays(10));
        var between = Now.AddDays(3);
        _events.AddRange([BolusAt(between), BolusAt(Now.AddDays(9))]);
        await _service.SyncDataAsync(_config, CancellationToken.None);
        _boluses.Add(new Bolus { Timestamp = Now.AddDays(9) });
        _config.Only(both);

        await _service.SyncDataAsync(_config, CancellationToken.None);

        _boluses.Should().Contain(bolus => bolus.Timestamp == between);
    }

    [Fact]
    public async Task Glucose_that_is_switched_on_later_is_read_in_full()
    {
        _events.Add(ReadingAt(Now.AddMonths(-4)));
        _config.Only(SyncDataType.Boluses);
        await _service.SyncDataAsync(_config, CancellationToken.None);

        _config.Only(SyncDataType.Glucose, SyncDataType.Boluses);

        (await FirstMonthAskedAsync()).Should().Be("202512");
        _readings.Should().ContainSingle();
    }

    [Fact]
    public async Task A_full_read_with_a_month_that_could_not_be_read_is_not_taken_as_read()
    {
        _source.UnreadableMonth = "202604";
        (await _service.SyncDataAsync(_config, CancellationToken.None)).Success.Should().BeFalse();
        _source.UnreadableMonth = null;

        (await FirstMonthAskedAsync()).Should().Be("202512");
    }

    [Fact]
    public async Task A_full_read_that_was_not_stored_is_not_taken_as_read()
    {
        _stores = false;
        (await _service.SyncDataAsync(_config, CancellationToken.None)).Success.Should().BeFalse();
        _stores = true;

        (await FirstMonthAskedAsync()).Should().Be("202512");
    }

    [Fact]
    public async Task A_range_is_not_taken_as_a_full_read()
    {
        _boluses.Add(new Bolus { Timestamp = Now.AddDays(-2) });

        await _service.SyncDataAsync(
            new SyncRequest { From = Now.AddDays(-5), To = Now.AddDays(-4) }, _config, CancellationToken.None);

        _state.Vendor.Keys.Should().NotContain(key => key.StartsWith("read-through", StringComparison.Ordinal));
    }

    /// <summary>An event dated ahead of now says nothing about how far the source was read.</summary>
    [Fact]
    public async Task An_event_dated_ahead_does_not_move_the_start_ahead()
    {
        _events.Add(BolusAt(Now.AddMonths(2)));
        _source.AnswersAhead = true;

        await _service.SyncDataAsync(_config, CancellationToken.None);

        _state.Vendor["read-through:patient-1"].ToJsonString().Should().Contain("2026-06-07").And.NotContain("2026-08");
    }

    /// <summary>A sensor that stopped leaves records, and its last one stays the newest for good.</summary>
    [Fact]
    public async Task An_account_whose_glucose_ended_months_ago_is_read_in_full_once()
    {
        _events.Add(ReadingAt(Now.AddMonths(-4)));

        (await FirstMonthAskedAsync()).Should().Be("202512");

        (await FirstMonthAskedAsync()).Should().Be("202606");
        _readings.Should().ContainSingle();
    }

    private async Task<string> FirstMonthAskedAsync()
    {
        (await _service.SyncDataAsync(_config, CancellationToken.None)).Success.Should().BeTrue();
        return _source.Since.ToString("yyyyMM", CultureInfo.InvariantCulture);
    }

    private static MyLifeEvent BolusAt(DateTime at) => EventAt(MyLifeEventType.BolusNormal, at, "{\"AmountOfBolus\":2.5}", "2.5");

    private static MyLifeEvent ReadingAt(DateTime at) => EventAt(MyLifeEventType.Glucose, at, null, "120");

    private static MyLifeEvent EventAt(MyLifeEventType type, DateTime at, string? info, string value) => new()
    {
        EventTypeId = type,
        EventDateTime = new DateTimeOffset(at).ToUnixTimeMilliseconds() * 10_000,
        InformationFromDevice = info,
        Value = value,
        PatientId = "patient-1",
        DeviceId = "device-1",
    };

    private sealed class MonthsAsked(MyLifeSoapClient soap, List<MyLifeEvent> events)
        : MyLifeSyncService(soap, NullLogger<MyLifeSyncService>.Instance)
    {
        public DateTime Since { get; private set; }

        public string? UnreadableMonth { get; set; }

        /// <summary>Whether an event dated ahead comes with the current month.</summary>
        public bool AnswersAhead { get; set; }

        public override async IAsyncEnumerable<MyLifeMonthBatch> FetchEventsPerMonthAsync(
            string serviceUrl, string authToken, string patientId, DateTime since, DateTime until,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Since = since;
            await Task.CompletedTask;
            for (var month = new DateTime(since.Year, since.Month, 1); month <= until; month = month.AddMonths(1))
            {
                var name = month.ToString("yyyyMM", CultureInfo.InvariantCulture);
                var next = month.AddMonths(1);
                yield return name == UnreadableMonth
                    ? new MyLifeMonthBatch(name, [], new InvalidDataException("not a ZIP file"))
                    : new MyLifeMonthBatch(name, [.. events.Where(ev => TimeOf(ev) >= month && (TimeOf(ev) < next || (AnswersAhead && next > until)))]);
            }
        }

        private static DateTime TimeOf(MyLifeEvent ev) =>
            DateTimeOffset.FromUnixTimeMilliseconds(ev.EventDateTime / 10_000).UtcDateTime;
    }
}
