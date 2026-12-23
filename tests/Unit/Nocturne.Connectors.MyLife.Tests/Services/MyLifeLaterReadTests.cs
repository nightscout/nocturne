using System.Globalization;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Connectors.MyLife.Services;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.Connectors.MyLife.Tests.Services;

/// <summary>
/// What a sync leaves stored when an earlier one read less of the same events, or read them before they were deleted.
/// The source answers in whole months, as mylife does.
/// </summary>
public class MyLifeLaterReadTests
{
    private const string Insulin = "{\"AmountOfBolus\":2.5}";
    private const string InsulinAndCarbs = "{\"AmountOfBolus\":2.5,\"CalcCarbs\":30}";

    private static readonly DateTime Nine = new(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime April = new(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly StoringConnectorPublisher _store = new() { Watermark = Nine.AddDays(-1) };
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Nine.AddDays(1)));
    private readonly List<MyLifeEvent> _source = [];
    private readonly MyLifeConnectorService _service;
    private MonthlySource _months = null!;
    private readonly ListLogger<MyLifeConnectorService> _logger = new();
    private SyncDataType[] _types = AllTypes;
    private bool _consolidate = true;

    public MyLifeLaterReadTests() =>
        (_service, _, _) = MyLifeSyncHarness.BuildService(
            new HttpClient(new SoapStubHandler(loginSucceeds: true)),
            Guid.NewGuid(),
            soap => _months = new MonthlySource(soap, _source),
            _store,
            _clock,
            _logger);

    [Theory]
    [InlineData(Insulin)]
    [InlineData(InsulinAndCarbs)]
    public async Task A_bolus_read_after_its_entry_takes_the_carbs(string bolus)
    {
        await SyncAsync(Carbs(Nine, 30));
        await SyncAsync(Bolus(Nine.AddMinutes(1), bolus));

        CarbRows().Should().Equal((Nine.AddMinutes(1), 30));
        TheMealIsOneGroup();
    }

    [Theory]
    [InlineData(Insulin)]
    [InlineData(InsulinAndCarbs)]
    public async Task An_entry_read_after_its_bolus_is_stored_with_it(string bolus)
    {
        await SyncAsync(Bolus(Nine, bolus), Bolus(Nine.AddMinutes(5.5), Insulin));
        await SyncAsync(Carbs(Nine.AddMinutes(1), 30));

        CarbRows().Should().Equal((Nine, 30));
        Rows<Bolus>().Should().HaveCount(2);
        Rows<CarbIntake>().Single().CorrelationId.Should().NotBeNull()
            .And.Be(Rows<Bolus>().Single(b => b.Timestamp == Nine).CorrelationId);
    }

    [Fact]
    public async Task An_entry_of_a_range_whose_bolus_is_after_its_end_is_stored_under_that_bolus()
    {
        var end = April.AddSeconds(-1);
        _source.AddRange([Carbs(April.AddSeconds(-30), 30), Bolus(April.AddSeconds(30), Insulin)]);

        await RangeAsync(Nine, end);
        CarbRows().Should().Equal((April.AddSeconds(30), 30));
        Rows<Bolus>().Should().BeEmpty();

        await RangeAsync(April, April.AddHours(1));
        CarbRows().Should().Equal((April.AddSeconds(30), 30));
        TheMealIsOneGroup();
    }

    [Fact]
    public async Task An_entry_of_a_range_that_starts_with_the_month_is_stored_with_its_bolus_of_the_month_before()
    {
        _types = MealTypes;
        _source.AddRange([Bolus(April.AddSeconds(-30), InsulinAndCarbs), Carbs(April.AddSeconds(30), 30)]);

        await RangeAsync(April, April.AddHours(1));

        CarbRows().Should().Equal((April.AddSeconds(-30), 30));
    }

    [Fact]
    public async Task A_bolus_whose_entry_can_be_in_a_month_that_is_not_read_keeps_its_carbs()
    {
        _types = MealTypes;
        _source.AddRange([Carbs(April.AddSeconds(-30), 30), Bolus(April.AddSeconds(80), Insulin)]);
        await RangeAsync(April, April.AddHours(1));
        _source.Add(Bolus(April.AddMinutes(3), Insulin));

        await RangeAsync(April.AddMinutes(2.5), April.AddHours(1));

        CarbRows().Should().Equal((April.AddSeconds(80), 30));
    }

    [Fact]
    public async Task The_order_in_which_mylife_sends_the_events_changes_nothing()
    {
        MyLifeEvent[] events =
        [
            Bolus(Nine, Insulin), Bolus(Nine.AddSeconds(60), Insulin),
            Carbs(Nine.AddSeconds(30), 30), Carbs(Nine.AddSeconds(90), 20),
            Carbs(Nine.AddMinutes(9), 10), Bolus(Nine.AddMinutes(10), Insulin), Carbs(Nine.AddMinutes(11), 15),
        ];
        await SyncAsync(events);
        var stored = CarbRows();
        _source.Reverse();

        await RangeAsync(Nine.AddHours(-1), Nine.AddHours(1));

        stored.Should().Equal(
            (Nine, 30), (Nine.AddSeconds(60), 20), (Nine.AddMinutes(10), 10), (Nine.AddMinutes(11), 15));
        CarbRows().Should().Equal(stored);
    }

    [Fact]
    public async Task An_entry_of_a_range_that_starts_after_its_bolus_is_stored()
    {
        await SyncAsync(Bolus(Nine, Insulin));
        _source.Add(Carbs(Nine.AddMinutes(1), 30));

        await RangeAsync(Nine.AddSeconds(30), Nine.AddHours(1));

        CarbRows().Should().Equal((Nine, 30));
    }

    [Theory]
    [InlineData(Insulin, true)]
    [InlineData(InsulinAndCarbs, true)]
    [InlineData(Insulin, false)]
    [InlineData(InsulinAndCarbs, false)]
    public async Task A_meal_over_the_end_of_a_month_is_stored_once(string bolus, bool entryFirst)
    {
        var (entryAt, bolusAt) = entryFirst
            ? (April.AddSeconds(-30), April.AddSeconds(30))
            : (April.AddSeconds(30), April.AddSeconds(-30));
        _clock.SetUtcNow(April.AddHours(1));
        _source.AddRange([Carbs(entryAt, 30), Bolus(bolusAt, bolus)]);

        await ScheduledAsync();
        CarbRows().Should().Equal((bolusAt, 30));

        await RangeAsync(April, April.AddHours(1));
        await RangeAsync(April.AddDays(-1), April.AddSeconds(-1));
        CarbRows().Should().Equal((bolusAt, 30));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_meal_over_the_end_of_a_month_is_stored_once_when_its_halves_come_in_two_reads(bool entryFirst)
    {
        _clock.SetUtcNow(April.AddHours(1));
        var entry = Carbs(entryFirst ? April.AddSeconds(-30) : April.AddSeconds(30), 30);
        var bolus = Bolus(entryFirst ? April.AddSeconds(30) : April.AddSeconds(-30), InsulinAndCarbs);

        await SyncAsync(entryFirst ? entry : bolus);
        await SyncAsync(entryFirst ? bolus : entry);

        CarbRows().Should().Equal((At(bolus), 30));
    }

    [Fact]
    public async Task A_month_that_cannot_be_read_leaves_the_meal_at_its_start_for_the_next_sync()
    {
        _clock.SetUtcNow(April.AddHours(1));
        await SyncAsync(Bolus(April.AddSeconds(-30), Insulin), Carbs(April.AddSeconds(30), 30));
        _months.FailingMonth = "202604";

        (await RunAsync(new SyncRequest { From = Nine, DataTypes = [.. _types] })).Success.Should().BeFalse();

        CarbRows().Should().Equal((April.AddSeconds(-30), 30));
    }

    [Fact]
    public async Task A_closer_entry_read_later_takes_the_bolus_and_the_first_stands_alone()
    {
        await SyncAsync(Bolus(Nine, Insulin), Carbs(Nine.AddSeconds(90), 30));
        await SyncAsync(Carbs(Nine.AddSeconds(20), 20));

        CarbRows().Should().Equal((Nine, 20), (Nine.AddSeconds(90), 30));
    }

    [Fact]
    public async Task A_bolus_whose_entry_another_bolus_takes_keeps_no_carbs()
    {
        await SyncAsync(Bolus(Nine, Insulin), Carbs(Nine.AddMinutes(1), 30));
        await SyncAsync(Bolus(Nine.AddMinutes(2), InsulinAndCarbs));

        CarbRows().Should().Equal((Nine.AddMinutes(2), 30));
        Rows<Bolus>().Should().HaveCount(2);
    }

    [Fact]
    public async Task Carbs_that_an_earlier_sync_stored_twice_are_stored_once_after_a_sync_of_that_time()
    {
        var entry = Carbs(Nine, 30);
        await SyncAsync(entry);
        var single = Rows<CarbIntake>().Single();
        await SyncAsync(Bolus(Nine.AddMinutes(1), InsulinAndCarbs));
        await _store.PublishCarbIntakesAsync(
            [new CarbIntake { LegacyId = single.LegacyId, Timestamp = Nine, Carbs = 30 }], "mylife", default);
        CarbRows().Should().HaveCount(2);

        await RangeAsync(Nine.AddHours(-1), Nine.AddHours(1));

        CarbRows().Should().Equal((Nine.AddMinutes(1), 30));
    }

    [Fact]
    public async Task With_consolidation_switched_off_the_carbs_go_back_to_the_entry()
    {
        await SyncAsync(Carbs(Nine, 30), Bolus(Nine.AddMinutes(1), Insulin));
        var row = Rows<CarbIntake>().Single().Id;
        _consolidate = false;

        await RangeAsync(Nine.AddHours(-1), Nine.AddHours(1));

        CarbRows().Should().Equal((Nine, 30));
        Rows<CarbIntake>().Single().Id.Should().Be(row, "what a person changed is on the row");
        Rows<Bolus>().Should().ContainSingle();
    }

    [Fact]
    public async Task Events_deleted_later_are_deleted_whatever_their_age()
    {
        MyLifeEvent[] gone =
        [
            Bolus(Nine, InsulinAndCarbs),
            Carbs(Nine.AddHours(1), 20),
            Event(MyLifeEventType.ManualGlucose, Nine.AddHours(2), "95"),
            Event(MyLifeEventType.Glucose, Nine.AddHours(3), "120"),
            Event(MyLifeEventType.NeedlePriming, Nine.AddHours(4)),
        ];
        var kept = Bolus(Nine.AddHours(12), Insulin);
        await SyncAsync([.. gone, kept]);
        _store.StoredCount.Should().BeGreaterThan(gone.Length);
        foreach (var ev in gone)
            ev.Deleted = true;

        await SyncAsync();

        _store.Stored.Values.Should().ContainSingle().Which.Should().BeOfType<Bolus>().Which.Timestamp.Should().Be(At(kept));
    }

    [Fact]
    public async Task An_entry_deleted_later_leaves_its_bolus_without_carbs()
    {
        var entry = Carbs(Nine, 30);
        await SyncAsync(entry, Bolus(Nine.AddMinutes(1), Insulin), Bolus(Nine.AddHours(3), Insulin));
        entry.Deleted = true;

        await SyncAsync();

        CarbRows().Should().BeEmpty();
        Rows<Bolus>().Should().HaveCount(2);
    }

    [Fact]
    public async Task A_bolus_deleted_later_leaves_the_carbs_with_their_entry()
    {
        var bolus = Bolus(Nine.AddMinutes(1), Insulin);
        await SyncAsync(Carbs(Nine, 30), bolus, Bolus(Nine.AddHours(3), Insulin));
        var row = Rows<CarbIntake>().Single().Id;
        bolus.Deleted = true;

        await SyncAsync();

        CarbRows().Should().Equal((Nine, 30));
        Rows<CarbIntake>().Single().Id.Should().Be(row, "what a person changed is on the row");
        Rows<Bolus>().Should().ContainSingle().Which.Timestamp.Should().Be(Nine.AddHours(3));
    }

    [Fact]
    public async Task An_event_that_is_also_sent_live_is_not_deleted()
    {
        await SyncAsync(Bolus(Nine, InsulinAndCarbs));
        var copy = Bolus(Nine, InsulinAndCarbs);
        copy.Deleted = true;

        await SyncAsync(copy);

        Rows<Bolus>().Should().ContainSingle();
        CarbRows().Should().Equal((Nine, 30));
    }

    /// <summary>Its time would have no rate: the span before it ended where it began.</summary>
    [Fact]
    public async Task A_basal_from_before_the_sync_stays_when_it_is_deleted()
    {
        var rate = Event(MyLifeEventType.BasalRate, Nine, info: "{\"BasalRate\":0.8}");
        await SyncAsync(rate, Bolus(Nine.AddHours(3), Insulin));
        rate.Deleted = true;

        await SyncAsync();

        Rows<TempBasal>().Should().ContainSingle();
    }

    [Fact]
    public async Task A_range_deletes_nothing_outside_it()
    {
        var before = Bolus(Nine, Insulin);
        var inside = Bolus(Nine.AddHours(2), Insulin);
        var after = Bolus(Nine.AddHours(4), Insulin);
        await SyncAsync(before, inside, after);
        before.Deleted = inside.Deleted = after.Deleted = true;

        await RangeAsync(Nine.AddHours(1), Nine.AddHours(3));

        Rows<Bolus>().Select(b => b.Timestamp).Should().BeEquivalentTo([At(before), At(after)]);
    }

    /// <summary>The rate after the range still ends the one in it.</summary>
    [Fact]
    public async Task A_range_stores_nothing_after_its_end()
    {
        var to = Nine.AddHours(1);
        foreach (var at in new[] { to, to.AddMilliseconds(1), to.AddDays(3) })
        {
            _source.AddRange(
            [
                Event(MyLifeEventType.Glucose, at, "120"),
                Bolus(at, Insulin),
                Event(MyLifeEventType.ManualGlucose, at, "95"),
                Event(MyLifeEventType.NeedlePriming, at),
                Event(MyLifeEventType.BasalRate, at.AddMinutes(at == to ? 0 : 5), info: "{\"BasalRate\":0.8}"),
            ]);
        }

        _source.AddRange([Carbs(to.AddHours(1), 30), Event(MyLifeEventType.BasalRate, to.AddHours(2), info: "{}")]);

        await RangeAsync(Nine, to);

        _store.Stored.Keys.Select(key => key.Type).Distinct().Should().BeEquivalentTo(
            [nameof(SensorGlucose), nameof(Bolus), nameof(BGCheck), nameof(DeviceEvent), nameof(TempBasal)]);
        Rows<SensorGlucose>().Single().Timestamp.Should().Be(to);
        Rows<Bolus>().Single().Timestamp.Should().Be(to);
        Rows<BGCheck>().Single().Timestamp.Should().Be(to);
        _logger.Warnings.Should().BeEmpty("a rate that cannot be read is after the range");
        Rows<TempBasal>().Single().EndTimestamp.Should().Be(to.AddMinutes(5).AddMilliseconds(1));
    }

    private static readonly SyncDataType[] MealTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake];

    private static readonly SyncDataType[] AllTypes =
    [
        SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.CarbIntake, SyncDataType.ManualBG,
        SyncDataType.BolusCalculations, SyncDataType.Notes, SyncDataType.DeviceEvents, SyncDataType.StateSpans,
    ];

    private List<T> Rows<T>() => [.. _store.Stored.Values.OfType<T>()];

    private List<(DateTime, double)> CarbRows() =>
        [.. Rows<CarbIntake>().Select(c => (c.Timestamp, c.Carbs)).OrderBy(c => c.Timestamp)];

    private void TheMealIsOneGroup() =>
        Rows<CarbIntake>().Single().CorrelationId.Should().NotBeNull().And.Be(Rows<Bolus>().Single().CorrelationId);

    /// <summary>Adds the events to the source and runs the scheduled sync, from the newest treatment stored.</summary>
    private async Task SyncAsync(params MyLifeEvent[] events)
    {
        _source.AddRange(events);
        await ScheduledAsync();
    }

    private async Task ScheduledAsync()
    {
        (await _service.SyncDataAsync(Config(), CancellationToken.None)).Success.Should().BeTrue();
        _store.Watermark = _store.Stored.Values.OfType<IV4Record>().Select(r => r.Timestamp).Append(_store.Watermark!.Value).Max();
    }

    private async Task RangeAsync(DateTime from, DateTime to) =>
        (await RunAsync(new SyncRequest { From = from, To = to, DataTypes = [.. _types] })).Success.Should().BeTrue();

    private Task<SyncResult> RunAsync(SyncRequest request) => _service.SyncDataAsync(request, Config(), CancellationToken.None);

    private MyLifeConnectorConfiguration Config() => new()
    {
        Username = "user@example.com",
        Password = "secret",
        PatientId = "patient-1",
        EnableMealCarbConsolidation = _consolidate,
    };

    private static DateTime At(MyLifeEvent ev) => DateTimeOffset.FromUnixTimeMilliseconds(ev.EventDateTime / 10_000).UtcDateTime;

    private static MyLifeEvent Bolus(DateTime at, string info) => Event(MyLifeEventType.BolusNormal, at, info: info);

    private static MyLifeEvent Carbs(DateTime at, int grams) =>
        Event(MyLifeEventType.CarbCorrection, at, grams.ToString(CultureInfo.InvariantCulture));

    private static MyLifeEvent Event(MyLifeEventType type, DateTime at, string? value = null, string? info = null) => new()
    {
        EventTypeId = type,
        EventDateTime = new DateTimeOffset(at).ToUnixTimeMilliseconds() * 10_000,
        InformationFromDevice = info,
        Value = value,
        PatientId = "patient-1",
        DeviceId = "device-1",
    };

    private sealed class MonthlySource(MyLifeSoapClient soap, List<MyLifeEvent> events)
        : MyLifeSyncService(soap, NullLogger<MyLifeSyncService>.Instance)
    {
        /// <summary>The month whose request fails, or null.</summary>
        public string? FailingMonth { get; set; }

        public override async IAsyncEnumerable<MyLifeMonthBatch> FetchEventsPerMonthAsync(
            string serviceUrl, string authToken, string patientId, DateTime since, DateTime until,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            for (var month = new DateTime(since.Year, since.Month, 1); month <= until; month = month.AddMonths(1))
            {
                var name = month.ToString("yyyyMM", CultureInfo.InvariantCulture);
                if (name == FailingMonth)
                    throw new HttpRequestException("mylife did not answer");
                List<MyLifeEvent> held = [.. events.Where(ev => At(ev).ToString("yyyyMM", CultureInfo.InvariantCulture) == name)];
                if (held.Count > 0)
                    yield return new MyLifeMonthBatch(name, held);
            }
        }
    }
}
