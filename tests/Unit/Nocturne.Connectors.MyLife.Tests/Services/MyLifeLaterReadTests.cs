using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Connectors.MyLife.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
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

    /// <summary>Whether the types a range does not ask for are switched off. One that is on is stored from the resume point.</summary>
    private bool _onlyTypesOn;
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
    public async Task A_bolus_read_after_its_entry_joins_the_carbs(string bolus)
    {
        await SyncAsync(Carbs(Nine, 30));
        await SyncAsync(Bolus(Nine.AddMinutes(1), bolus));

        CarbRows().Should().Equal((Nine, 30));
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

    [Theory]
    [InlineData(Insulin)]
    [InlineData(InsulinAndCarbs)]
    public async Task An_entry_of_a_range_whose_bolus_is_after_its_end_is_stored_at_its_own_time(string bolus)
    {
        _source.AddRange([Carbs(April.AddSeconds(-30), 30), Bolus(April.AddSeconds(30), bolus)]);

        await RangeAsync(Nine, April.AddSeconds(-1));
        CarbRows().Should().Equal((April.AddSeconds(-30), 30));
        Rows<Bolus>().Should().BeEmpty();

        await RangeAsync(April, April.AddHours(1));
        CarbRows().Should().Equal((April.AddSeconds(-30), 30));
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
    public async Task A_bolus_whose_entry_can_be_in_a_month_that_is_not_read_stores_no_carbs_beside_it()
    {
        _types = MealTypes;
        _source.Add(Carbs(April.AddSeconds(-30), 30));
        await RangeAsync(April.AddHours(-1), April.AddSeconds(-20));
        _source.AddRange([Bolus(April.AddSeconds(80), InsulinAndCarbs), Bolus(April.AddMinutes(3), Insulin), Bolus(April.AddMinutes(4.5), Insulin)]);

        await RangeAsync(April.AddMinutes(4.1), April.AddHours(1));

        CarbRows().Should().Equal((April.AddSeconds(-30), 30));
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
        var groups = Rows<CarbIntake>().ToDictionary(c => c.LegacyId!, c => c.CorrelationId);
        _source.Reverse();

        await RangeAsync(Nine.AddHours(-1), Nine.AddHours(1));

        stored.Should().Equal(
            (Nine, 30), (Nine.AddSeconds(60), 20), (Nine.AddMinutes(10), 10), (Nine.AddMinutes(11), 15));
        CarbRows().Should().Equal(stored);
        Rows<CarbIntake>().ToDictionary(c => c.LegacyId!, c => c.CorrelationId).Should().Equal(groups);
    }

    [Fact]
    public async Task An_entry_of_a_range_that_starts_after_its_bolus_is_stored()
    {
        await SyncAsync(Bolus(Nine, Insulin));
        _source.AddRange([Carbs(Nine.AddMinutes(1), 30), Carbs(Nine.AddMinutes(10), 15)]);

        await RangeAsync(Nine.AddSeconds(30), Nine.AddHours(1));

        CarbRows().Should().Equal((Nine, 30), (Nine.AddMinutes(10), 15));
        Rows<Bolus>().Single().CorrelationId.Should().NotBeNull()
            .And.Be(Rows<CarbIntake>().Single(c => c.Timestamp == Nine).CorrelationId);
    }

    [Fact]
    public async Task A_bolus_of_a_range_joins_an_entry_exactly_two_minutes_before_it()
    {
        await SyncAsync(Carbs(Nine, 30));
        _source.Add(Bolus(Nine.AddMinutes(2), Insulin));

        await RangeAsync(Nine.AddMinutes(1), Nine.AddHours(1));

        TheMealIsOneGroup();
    }

    [Theory]
    [InlineData(Insulin)]
    [InlineData(InsulinAndCarbs)]
    public async Task An_entry_at_the_last_instant_of_a_range_is_stored(string bolus)
    {
        _source.AddRange([Carbs(Nine, 30), Bolus(Nine.AddSeconds(30), bolus)]);

        await RangeAsync(Nine.AddHours(-1), Nine);

        CarbRows().Should().Equal((Nine, 30));
    }

    [Fact]
    public async Task An_entry_takes_the_time_of_a_bolus_at_the_last_instant_of_a_range()
    {
        _source.AddRange([Carbs(Nine.AddSeconds(-30), 30), Bolus(Nine, Insulin)]);

        await RangeAsync(Nine.AddHours(-1), Nine);

        CarbRows().Should().Equal((Nine, 30));
    }

    /// <summary>The alert is within two minutes of the entry before it and of the bolus after it, and joins neither.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_meal_from_before_the_sync_is_not_stored(bool withEnd)
    {
        _types = MealTypes;
        _store.Watermark = Nine.AddHours(1);
        _source.AddRange(
        [
            Bolus(Nine.AddHours(-3), Insulin), Carbs(Nine.AddHours(-3).AddMinutes(1), 30),
            Carbs(Nine.AddSeconds(-170), 20), Event(MyLifeEventType.Alert, Nine.AddSeconds(-80), info: "Low reservoir"),
            Bolus(Nine, InsulinAndCarbs),
        ]);

        (await RunAsync(new SyncRequest { From = Nine, To = withEnd ? Nine.AddHours(1) : null, DataTypes = [.. _types] }))
            .Success.Should().BeTrue();

        CarbRows().Should().Equal((Nine, 30));
        Rows<Bolus>().Should().ContainSingle();
    }

    [Theory]
    [InlineData(InsulinAndCarbs, false)]
    [InlineData(Insulin, true)]
    public async Task A_bolus_just_before_a_range_is_not_stored_when_no_carbs_of_it_are(string before, bool withCarbs)
    {
        _types = withCarbs ? MealTypes : [SyncDataType.Boluses];
        _onlyTypesOn = true;
        _store.Watermark = Nine.AddHours(1);
        _source.AddRange([Bolus(Nine.AddSeconds(-30), before), Bolus(Nine.AddSeconds(30), InsulinAndCarbs)]);

        await RangeAsync(Nine, Nine.AddHours(1));

        Rows<Bolus>().Should().ContainSingle().Which.Timestamp.Should().Be(Nine.AddSeconds(30));
    }

    [Fact]
    public async Task Carbs_stored_twice_outside_a_range_stay_as_they_are()
    {
        await SyncAsync(Carbs(Nine, 30), Bolus(Nine.AddMinutes(1), Insulin));
        await StoreUnderAsync(Nine.AddMinutes(1), 30);
        _source.Add(Carbs(Nine.AddHours(5), 20));
        _store.Watermark = Nine.AddHours(6);

        await RangeAsync(Nine.AddHours(4), Nine.AddHours(6));

        CarbRows().Select(row => row.Item2).Should().BeEquivalentTo([30, 30, 20]);
    }

    [Fact]
    public async Task A_month_with_no_bolus_and_no_carbs_is_stored()
    {
        await SyncAsync(Event(MyLifeEventType.Glucose, Nine, "120"));

        Rows<SensorGlucose>().Should().ContainSingle();
    }

    [Fact]
    public async Task The_carbs_of_every_month_that_is_read_are_stored()
    {
        _types = MealTypes;
        _source.AddRange([Carbs(Nine.AddMonths(-2), 10), Carbs(Nine.AddMonths(-1), 20), Carbs(Nine, 30)]);

        await RangeAsync(Nine.AddMonths(-2).AddDays(-1), Nine.AddHours(1));

        CarbRows().Select(row => row.Item2).Should().Equal(10, 20, 30);
    }

    /// <summary>What comes less than two minutes after the first instant read can belong to a bolus that was not read.</summary>
    [Theory]
    [InlineData(36_000, 43_200)]
    [InlineData(130, 1_800)]
    [InlineData(130, 150)]
    [InlineData(120, 120.5)]
    [InlineData(120, 120)]
    public async Task Carbs_of_the_first_day_of_a_month_are_stored(double from, double entry)
    {
        _types = MealTypes;
        var march = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        _source.Add(Carbs(march.AddSeconds(entry), 30));

        await RangeAsync(march.AddSeconds(from), march.AddDays(1));

        CarbRows().Should().Equal((march.AddSeconds(entry), 30));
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
        var stored = CarbRows();
        stored.Should().Equal((bolusAt, 30));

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

        CarbRows().Select(row => row.Item2).Should().Equal(30);
    }

    [Fact]
    public async Task A_month_that_cannot_be_read_leaves_the_meal_at_its_start_for_the_next_sync()
    {
        _clock.SetUtcNow(April.AddHours(1));
        await SyncAsync(Bolus(April.AddMinutes(-2.5), Insulin), Carbs(April.AddMinutes(-1), 30), Bolus(April.AddSeconds(30), InsulinAndCarbs));
        _months.FailingMonth = "202604";

        (await RunAsync(new SyncRequest { From = Nine, DataTypes = [.. _types] })).Success.Should().BeFalse();

        CarbRows().Select(row => row.Item2).Should().Equal(30);
    }

    /// <summary>Carbs within two minutes of the month that failed can belong to a bolus in it.</summary>
    [Fact]
    public async Task A_month_that_cannot_be_read_leaves_the_month_before_it_stored()
    {
        _types = MealTypes;
        _clock.SetUtcNow(April.AddHours(1));
        _source.AddRange(
            [Bolus(April.AddHours(-3), Insulin), Carbs(April.AddMinutes(-2).AddMilliseconds(-1), 10), Carbs(April.AddMinutes(-2), 20)]);
        _months.FailingMonth = "202604";

        (await RunAsync(new SyncRequest { From = Nine, DataTypes = [.. _types] })).Success.Should().BeFalse();

        Rows<Bolus>().Should().ContainSingle();
        CarbRows().Select(row => row.Item2).Should().Equal(10);
    }

    [Fact]
    public async Task A_closer_entry_read_later_is_stored_beside_the_first()
    {
        await SyncAsync(Bolus(Nine, Insulin), Carbs(Nine.AddSeconds(90), 30));
        await SyncAsync(Carbs(Nine.AddSeconds(20), 20));

        CarbRows().Sum(row => row.Item2).Should().Be(50);
        Rows<CarbIntake>().Should().HaveCount(2);
    }

    [Fact]
    public async Task An_entry_that_another_bolus_takes_later_is_stored_once()
    {
        await SyncAsync(Bolus(Nine, Insulin), Carbs(Nine.AddMinutes(1), 30));
        await SyncAsync(Bolus(Nine.AddMinutes(2), InsulinAndCarbs));

        CarbRows().Select(row => row.Item2).Should().Equal(30);
        Rows<Bolus>().Should().HaveCount(2);
        Rows<CarbIntake>().Single().CorrelationId.Should().Be(Rows<Bolus>().Single(b => b.Timestamp == Nine.AddMinutes(2)).CorrelationId);
    }

    [Fact]
    public async Task An_entry_repeats_the_carbs_of_one_bolus_only()
    {
        await SyncAsync(Carbs(Nine.AddMinutes(1), 30));
        await SyncAsync(Bolus(Nine, InsulinAndCarbs), Bolus(Nine.AddMinutes(2), "{\"AmountOfBolus\":2.5,\"CalcCarbs\":20}"));

        CarbRows().Sum(row => row.Item2).Should().Be(50);
    }

    [Fact]
    public async Task An_entry_hours_after_a_bolus_that_names_its_carbs_is_stored_too()
    {
        await SyncAsync(Bolus(Nine, InsulinAndCarbs), Carbs(Nine.AddHours(6), 20));

        CarbRows().Should().Equal((Nine, 30), (Nine.AddHours(6), 20));
    }

    [Fact]
    public async Task Carbs_stored_under_a_bolus_do_not_stand_for_an_entry_hours_later()
    {
        await SyncAsync(Bolus(Nine, Insulin));
        await StoreUnderAsync(Nine, 30);

        await SyncAsync(Carbs(Nine.AddHours(6), 30));

        CarbRows().Should().Equal((Nine, 30), (Nine.AddHours(6), 30));
    }

    /// <summary>Joined or not, the entry of the first bolus is beside the second too.</summary>
    [Theory]
    [InlineData(true, 100, 0)]
    [InlineData(false, 80, 80)]
    public async Task Carbs_stored_under_a_bolus_stand_for_the_entry_that_is_most_likely_its_own(
        bool consolidate, double firstEntry, double storedAt)
    {
        _consolidate = consolidate;
        var second = Nine.AddMinutes(3);
        await SyncAsync(Bolus(Nine, Insulin), Bolus(second, Insulin));
        await StoreUnderAsync(second, 30);

        await SyncAsync(Carbs(Nine.AddSeconds(firstEntry), 30), Carbs(second.AddSeconds(20), 30));

        CarbRows().Should().Equal((Nine.AddSeconds(storedAt), 30), (second, 30));
    }

    [Fact]
    public async Task A_deleted_entry_takes_the_carbs_under_its_bolus_along_when_another_bolus_beside_it_is_deleted_too()
    {
        await SyncAsync(Bolus(Nine, Insulin));
        await StoreUnderAsync(Nine, 30);
        var (entry, other) = (Carbs(Nine.AddSeconds(15), 30), Bolus(Nine.AddSeconds(30), Insulin));
        entry.Deleted = other.Deleted = true;

        await SyncAsync(entry, other);

        CarbRows().Should().BeEmpty();
        Rows<Bolus>().Should().ContainSingle();
    }

    [Fact]
    public async Task Entries_beside_a_bolus_that_names_their_sum_are_stored_once_when_they_come_in_two_reads()
    {
        await SyncAsync(Carbs(Nine, 20));
        await SyncAsync(Bolus(Nine.AddMinutes(1), InsulinAndCarbs), Carbs(Nine.AddMinutes(1.5), 10));

        CarbRows().Sum(row => row.Item2).Should().Be(30);
    }

    [Fact]
    public async Task With_consolidation_switched_off_the_stored_carbs_stay_once()
    {
        await SyncAsync(Carbs(Nine, 30), Bolus(Nine.AddMinutes(1), Insulin));
        _consolidate = false;

        await RangeAsync(Nine.AddHours(-1), Nine.AddHours(1));

        CarbRows().Select(row => row.Item2).Should().Equal(30);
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

    [Theory]
    [InlineData(SyncDataType.CarbIntake, MyLifeEventType.CarbCorrection, "20", null, nameof(CarbIntake))]
    [InlineData(SyncDataType.CarbIntake, MyLifeEventType.BolusNormal, null, InsulinAndCarbs, nameof(CarbIntake))]
    [InlineData(SyncDataType.BolusCalculations, MyLifeEventType.BolusNormal, null, InsulinAndCarbs, nameof(BolusCalculation))]
    [InlineData(SyncDataType.ManualBG, MyLifeEventType.ManualGlucose, "95", null, nameof(BGCheck))]
    [InlineData(SyncDataType.Notes, MyLifeEventType.Alert, null, "Low reservoir", nameof(Note))]
    [InlineData(SyncDataType.Notes, MyLifeEventType.Indication, null, "{\"KEY\":\"IndicationReservoirLow\"}", nameof(Note))]
    [InlineData(SyncDataType.DeviceEvents, MyLifeEventType.Indication, null, "{\"KEY\":\"IndicationBatteryRemoved\"}", nameof(DeviceEvent))]
    [InlineData(SyncDataType.DeviceEvents, MyLifeEventType.PumpSuspend, null, null, nameof(DeviceEvent))]
    public async Task A_type_that_is_synced_alone_is_stored_and_deleted_later(
        SyncDataType type, MyLifeEventType number, string? value, string? info, string record)
    {
        _types = [type];
        _onlyTypesOn = true;
        var ev = Event(number, Nine, value, info);
        _source.Add(ev);

        await RangeAsync(Nine.AddHours(-1), Nine.AddHours(1));
        _store.Stored.Keys.Select(key => key.Type).Should().Equal(record);

        ev.Deleted = true;
        await RangeAsync(Nine.AddHours(-1), Nine.AddHours(1));
        _store.StoredCount.Should().Be(0);
    }

    [Fact]
    public async Task A_sync_of_notes_deletes_no_bolus()
    {
        var bolus = Bolus(Nine, Insulin);
        await SyncAsync(bolus);
        bolus.Deleted = true;
        _types = [SyncDataType.Notes];
        _onlyTypesOn = true;

        await RangeAsync(Nine.AddHours(-1), Nine.AddHours(1));

        Rows<Bolus>().Should().ContainSingle();
    }

    [Fact]
    public async Task A_sync_of_boluses_deletes_the_carbs_of_a_bolus_whose_entry_is_deleted_too()
    {
        var (entry, bolus) = (Carbs(Nine, 30), Bolus(Nine.AddMinutes(1), InsulinAndCarbs));
        await SyncAsync(entry, bolus);
        entry.Deleted = bolus.Deleted = true;
        _types = [SyncDataType.Boluses];

        await RangeAsync(Nine.AddHours(-1), Nine.AddHours(1));

        _store.StoredCount.Should().Be(0);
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

    [Theory]
    [InlineData(Insulin)]
    [InlineData(InsulinAndCarbs)]
    public async Task A_bolus_deleted_later_leaves_the_carbs_of_its_entry(string info)
    {
        var bolus = Bolus(Nine.AddMinutes(1), info);
        await SyncAsync(Carbs(Nine, 30), bolus, Bolus(Nine.AddHours(3), Insulin));
        bolus.Deleted = true;

        await SyncAsync();

        CarbRows().Select(row => row.Item2).Should().Equal(30);
        Rows<Bolus>().Should().ContainSingle().Which.Timestamp.Should().Be(Nine.AddHours(3));
    }

    [Fact]
    public async Task An_entry_deleted_later_leaves_the_carbs_its_bolus_names()
    {
        var entry = Carbs(Nine, 30);
        await SyncAsync(entry);
        await SyncAsync(Bolus(Nine.AddMinutes(1), InsulinAndCarbs), Bolus(Nine.AddHours(3), Insulin));
        entry.Deleted = true;

        await SyncAsync();

        CarbRows().Should().Equal((Nine.AddMinutes(1), 30));
    }

    [Fact]
    public async Task A_sync_of_boluses_deletes_no_carbs_of_a_live_entry_and_no_notes()
    {
        var bolus = Bolus(Nine.AddMinutes(1), InsulinAndCarbs);
        var other = Bolus(Nine.AddHours(3), Insulin);
        var note = Event(MyLifeEventType.Alert, Nine.AddHours(1), info: "Low reservoir");
        await SyncAsync(Carbs(Nine, 30), bolus, other, note);
        bolus.Deleted = other.Deleted = note.Deleted = true;
        _types = [SyncDataType.Boluses];

        await RangeAsync(Nine.AddHours(-1), Nine.AddHours(4));

        CarbRows().Select(row => row.Item2).Should().Equal(30);
        Rows<Bolus>().Should().BeEmpty();
        Rows<Note>().Should().ContainSingle();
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

    [Fact]
    public async Task An_entry_that_is_sent_deleted_and_live_repeats_the_carbs_of_its_bolus()
    {
        var copy = Carbs(Nine.AddMinutes(1), 30);
        copy.Deleted = true;

        await SyncAsync(Bolus(Nine, InsulinAndCarbs), copy, Carbs(Nine.AddMinutes(1), 30));

        CarbRows().Should().Equal((Nine, 30));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Events_that_are_sent_twice_count_once(bool deleted)
    {
        MyLifeEvent[] events =
            [Bolus(Nine, Insulin), Bolus(Nine, Insulin), Carbs(Nine.AddMinutes(1), 30), Carbs(Nine.AddMinutes(1), 30)];
        await SyncAsync(events);
        foreach (var ev in events)
            ev.Deleted = deleted;

        await SyncAsync();

        Rows<Bolus>().Should().HaveCount(deleted ? 0 : 1);
        CarbRows().Select(row => row.Item2).Should().Equal(deleted ? [] : [30]);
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
        MyLifeEvent[] readings =
            [.. new[] { 0, 1.5, 2.5, 4 }.Select(hours => Event(MyLifeEventType.Glucose, Nine.AddHours(hours), "120"))];
        await SyncAsync([before, inside, after, .. readings]);
        foreach (var ev in _source)
            ev.Deleted = true;

        await RangeAsync(Nine.AddHours(1), Nine.AddHours(3));

        Rows<Bolus>().Select(b => b.Timestamp).Should().BeEquivalentTo([At(before), At(after)]);
        Rows<SensorGlucose>().Select(r => r.Timestamp).Should().BeEquivalentTo([Nine, Nine.AddHours(4)]);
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

    [Theory]
    [InlineData("", ConnectorSyncReason.OtherPersonListed)]
    [InlineData("patient-1", null)]
    public async Task Another_patient_of_the_account_is_read_only_when_the_settings_name_them(
        string patientId, ConnectorSyncReason? expected)
    {
        await _store.State.SetVendorAsync(
            "any", FollowedPerson.VendorStateKey,
            JsonSerializer.SerializeToNode(new FollowedPerson(new ListedPerson("patient-0", null), null)));
        _source.Add(Carbs(Nine, 30));
        var config = Config();
        config.PatientId = patientId;

        var result = await _service.SyncDataAsync(config, CancellationToken.None);

        result.Reason.Should().Be(expected);
        CarbRows().Should().HaveCount(expected is null ? 1 : 0);
    }

    private List<T> Rows<T>() => [.. _store.Stored.Values.OfType<T>()];

    private List<(DateTime, double)> CarbRows() =>
        [.. Rows<CarbIntake>().Select(c => (c.Timestamp, c.Carbs)).OrderBy(c => c.Timestamp)];

    private void TheMealIsOneGroup() =>
        Rows<CarbIntake>().Single().CorrelationId.Should().NotBeNull().And.Be(Rows<Bolus>().Single().CorrelationId);

    /// <summary>Stores carbs under the id of the bolus at <paramref name="bolus"/>, as an earlier release did.</summary>
    private Task StoreUnderAsync(DateTime bolus, double grams) =>
        _store.PublishCarbIntakesAsync(
            [new CarbIntake { LegacyId = Rows<Bolus>().Single(b => b.Timestamp == bolus).LegacyId, Timestamp = bolus, Carbs = grams }],
            DataSources.MyLifeConnector, WriteOrigin.Live);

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

    private Task<SyncResult> RunAsync(SyncRequest request) =>
        _service.SyncDataAsync(request, _onlyTypesOn ? Config().Only([.. _types]) : Config(), CancellationToken.None);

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
}
