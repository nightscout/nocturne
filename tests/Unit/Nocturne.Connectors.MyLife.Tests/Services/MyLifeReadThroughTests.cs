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
    private readonly List<TempBasal> _basals = [];
    private readonly List<SensorGlucose> _readings = [];
    private readonly InMemoryConnectorStateStore _state;
    private int _stateWritesLeft = int.MaxValue;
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
    private Func<IReadOnlyList<TempBasal>, bool> _storesBasals = _ => true;

    public MyLifeReadThroughTests()
    {
        _state = new InMemoryConnectorStateStore
        {
            BeforeWrite = _ =>
            {
                if (_stateWritesLeft-- <= 0)
                    throw new ConnectorStoreUnavailableException("the store is down", new TimeoutException());
            },
        };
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

        treatments.Setup(p => p.PublishTempBasalsAsync(
                It.IsAny<IEnumerable<TempBasal>>(), It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Returns(new InvocationFunc(call =>
            {
                var sent = ((IEnumerable<TempBasal>)call.Arguments[0]!).ToList();
                var stored = _storesBasals(sent);
                if (stored)
                    _basals.AddRange(sent);
                return Task.FromResult(stored);
            }));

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

    /// <summary>The boluses move the newest stored record past the temp basals that were refused.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Temp_basals_that_were_refused_while_boluses_were_stored_are_read_again(bool afterAFullRead)
    {
        _config.Only(SyncDataType.Boluses, SyncDataType.StateSpans);
        if (afterAFullRead)
            await ScheduledAsync(succeeds: true);
        _clock.Advance(TimeSpan.FromDays(61));
        var later = _clock.GetUtcNow().UtcDateTime;
        _events.AddRange([BasalAt(later.AddDays(-40)), BolusAt(later.AddHours(-1))]);
        _storesBasals = _ => false;
        await ScheduledAsync(succeeds: false);
        await ScheduledAsync(succeeds: false);
        _boluses.Should().Contain(bolus => bolus.Timestamp == later.AddHours(-1));
        _storesBasals = _ => true;

        await ScheduledAsync(succeeds: true);

        _basals.Should().Contain(basal => basal.StartTimestamp == later.AddDays(-40));
        await ScheduledAsync(succeeds: true);
        _source.Since.Month.Should().Be(8, "a sync that stored everything is not read again");
    }

    /// <summary>A person's range can store the newest bolus too.</summary>
    [Fact]
    public async Task Temp_basals_that_a_range_did_not_store_are_read_by_the_next_sync()
    {
        _config.Only(SyncDataType.Boluses, SyncDataType.StateSpans);
        await ScheduledAsync(succeeds: true);
        _clock.Advance(TimeSpan.FromDays(61));
        var later = _clock.GetUtcNow().UtcDateTime;
        _events.AddRange([BasalAt(later.AddDays(-40)), BolusAt(later.AddHours(-1))]);
        _storesBasals = _ => false;
        await RangeAsync(later.AddDays(-2), later);
        _storesBasals = _ => true;

        await ScheduledAsync(succeeds: true);

        _basals.Should().Contain(basal => basal.StartTimestamp == later.AddDays(-40));
    }

    /// <summary>What was not stored can lie after the end of a range that a person reads in between.</summary>
    [Fact]
    public async Task A_range_that_ends_early_leaves_the_rest_of_what_was_not_stored_to_the_next_sync()
    {
        _config.Only(SyncDataType.Boluses, SyncDataType.StateSpans);
        await ScheduledAsync(succeeds: true);
        _clock.Advance(TimeSpan.FromDays(61));
        var later = _clock.GetUtcNow().UtcDateTime;
        _events.AddRange([BasalAt(later.AddDays(-5)), BolusAt(later.AddHours(-1))]);
        _storesBasals = _ => false;
        await ScheduledAsync(succeeds: false);
        _storesBasals = _ => true;
        await RangeAsync(later.AddDays(-12), later.AddDays(-10));

        await ScheduledAsync(succeeds: true);

        _source.Since.Should().Be(later.AddDays(-10) - TempBasal.MaxDuration, "the range stored what is before its end");
        _basals.Should().Contain(basal => basal.StartTimestamp == later.AddDays(-5));
    }

    [Fact]
    public async Task A_sync_of_one_family_leaves_what_the_other_still_needs()
    {
        _config.Only(SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.StateSpans);
        await ScheduledAsync(succeeds: true);
        _clock.Advance(TimeSpan.FromDays(61));
        var later = _clock.GetUtcNow().UtcDateTime;
        _events.AddRange([BasalAt(later.AddDays(-40)), BolusAt(later.AddHours(-1)), ReadingAt(later.AddHours(-1))]);
        _storesBasals = _ => false;
        await ScheduledAsync(succeeds: false);
        _storesBasals = _ => true;
        await _service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Glucose] }, _config, CancellationToken.None);

        await ScheduledAsync(succeeds: true);

        _basals.Should().Contain(basal => basal.StartTimestamp == later.AddDays(-40));
    }

    [Fact]
    public async Task A_sync_that_ends_between_two_types_is_read_again_from_its_start()
    {
        _config.Only(SyncDataType.Boluses, SyncDataType.StateSpans);
        await ScheduledAsync(succeeds: true);
        _events.AddRange([BasalAt(Now.AddHours(-20)), BolusAt(Now.AddHours(-1))]);
        using var stopped = new CancellationTokenSource();
        _storesBasals = _ =>
        {
            stopped.Cancel();
            throw new OperationCanceledException(stopped.Token);
        };
        var run = () => _service.SyncDataAsync(_config, stopped.Token);
        await run.Should().ThrowAsync<OperationCanceledException>();
        _storesBasals = _ => true;

        await ScheduledAsync(succeeds: true);

        _basals.Should().Contain(basal => basal.StartTimestamp == Now.AddHours(-20));
        _source.Since.Should().BeCloseTo(Now.AddDays(-1) - TempBasal.MaxDuration, TimeSpan.FromMinutes(10));
    }

    /// <summary>Without its start on record, a sync that stores a part would hide the rest from the next one.</summary>
    [Fact]
    public async Task A_sync_that_cannot_record_its_start_stores_nothing()
    {
        _config.Only(SyncDataType.Boluses, SyncDataType.StateSpans);
        await ScheduledAsync(succeeds: true);
        _events.AddRange([BasalAt(Now.AddHours(-20)), BolusAt(Now.AddHours(-1))]);
        _stateWritesLeft = 0;
        _storesBasals = _ => false;
        await ScheduledAsync(succeeds: false);
        _stateWritesLeft = int.MaxValue;
        _storesBasals = _ => true;

        await ScheduledAsync(succeeds: true);

        _basals.Should().Contain(basal => basal.StartTimestamp == Now.AddHours(-20));
    }

    [Fact]
    public async Task A_sync_that_stored_everything_succeeds_when_its_start_cannot_be_let_go()
    {
        // One for the person, and one for each month from December to June.
        _stateWritesLeft = 8;

        await ScheduledAsync(succeeds: true);

        _state.Vendor.Keys.Should().Contain(key => key.StartsWith("held-starts", StringComparison.Ordinal));
    }

    /// <summary>Only the months from the first one that was not stored on are needed again.</summary>
    [Fact]
    public async Task The_months_that_were_stored_before_the_failure_are_not_read_again()
    {
        _config.Only(SyncDataType.Boluses, SyncDataType.StateSpans);
        _events.AddRange([BasalAt(Now.AddMonths(-3)), BasalAt(Now.AddMonths(-1)), BasalAt(Now.AddHours(-2))]);
        _storesBasals = basals => basals.All(basal => basal.StartTimestamp.Month != 5);
        await ScheduledAsync(succeeds: false);

        await ScheduledAsync(succeeds: false);

        _source.Since.Should().Be(new DateTime(2026, 5, 1) - TempBasal.MaxDuration);
    }

    /// <summary>A month that stays broken stops every sync, which must not store the month before it each time.</summary>
    [Fact]
    public async Task The_month_before_one_that_cannot_be_read_is_stored_once()
    {
        _config.Only(SyncDataType.Boluses);
        _events.Add(BolusAt(Now.AddMonths(-2)));
        _source.UnreadableMonth = "202605";
        await ScheduledAsync(succeeds: false);
        _boluses.Clear();
        _boluses.Add(new Bolus { Timestamp = Now });

        await ScheduledAsync(succeeds: false);

        _boluses.Should().ContainSingle();
        _source.Since.Should().Be(new DateTime(2026, 5, 1).AddMinutes(-2), "a meal can have its other half in the next month");
    }

    /// <summary>The start a person gave is the way past a month that stays broken, for the syncs after it too once each family has a record.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sync_after_a_broken_month_was_passed_over_does_not_return_to_it(bool range)
    {
        _config.Only(SyncDataType.Boluses);
        _source.UnreadableMonth = "202605";
        await ScheduledAsync(succeeds: false);

        await _service.SyncDataAsync(
            new SyncRequest { From = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), To = range ? Now : null },
            _config, CancellationToken.None);

        (await FirstMonthAskedAsync()).Should().Be("202606");
    }

    private async Task ScheduledAsync(bool succeeds) =>
        (await _service.SyncDataAsync(_config, CancellationToken.None)).Success.Should().Be(succeeds);

    private Task<SyncResult> RangeAsync(DateTime from, DateTime to) =>
        _service.SyncDataAsync(new SyncRequest { From = from, To = to }, _config, CancellationToken.None);

    private async Task<string> FirstMonthAskedAsync()
    {
        (await _service.SyncDataAsync(_config, CancellationToken.None)).Success.Should().BeTrue();
        return _source.Since.ToString("yyyyMM", CultureInfo.InvariantCulture);
    }

    private static MyLifeEvent BolusAt(DateTime at) => EventAt(MyLifeEventType.BolusNormal, at, "{\"AmountOfBolus\":2.5}", "2.5");

    private static MyLifeEvent BasalAt(DateTime at) => EventAt(MyLifeEventType.BasalRate, at, "{\"BasalRate\":1.5}", "");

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
