using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.MyLife.Configurations;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Connectors.MyLife.Services;
using Nocturne.Connectors.MyLife.Tests.Services;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// The mylife connector over the real carb and bolus tables: a meal read in parts is stored once, and what a person did
/// to its carbs stays, whatever the connector reads later.
/// </summary>
[Trait("Category", "Unit")]
public sealed class MyLifeMealCarbsTests : IDisposable
{
    private const string Source = DataSources.MyLifeConnector;
    private const string Insulin = "{\"AmountOfBolus\":2.5}";
    private const string InsulinAndCarbs = "{\"AmountOfBolus\":2.5,\"CalcCarbs\":30}";

    private static readonly DateTime Nine = new(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTreatmentStore _store = new();
    private readonly List<MyLifeEvent> _source = [];
    private readonly MyLifeConnectorService _service;

    public MyLifeMealCarbsTests()
    {
        var publisher = new Mock<IConnectorPublisher>();
        publisher.Setup(p => p.IsAvailable).Returns(true);
        publisher.Setup(p => p.Treatments).Returns(_store.Publisher);
        (_service, _, _) = MyLifeSyncHarness.BuildService(
            new HttpClient(new SoapStubHandler(loginSucceeds: true)),
            Guid.NewGuid(),
            soap => new MonthlySource(soap, _source),
            publisher.Object,
            new FakeTimeProvider(new DateTimeOffset(Nine.AddDays(1))));
    }

    public void Dispose() => _store.Dispose();

    private async Task SyncAsync(params MyLifeEvent[] events)
    {
        _source.AddRange(events);
        var result = await _service.SyncDataAsync(
            new SyncRequest
            {
                From = Nine.AddHours(-1),
                To = Nine.AddHours(6),
                DataTypes = [SyncDataType.Boluses, SyncDataType.CarbIntake],
            },
            new MyLifeConnectorConfiguration { Username = "user@example.com", Password = "secret", PatientId = "patient-1" },
            CancellationToken.None);
        result.Success.Should().BeTrue();
        _store.Context.ChangeTracker.Clear();
    }

    private static MyLifeEvent Bolus(double minutes, string info) => Event(MyLifeEventType.BolusNormal, minutes, null, info);

    private static MyLifeEvent Carbs(double minutes, int grams) =>
        Event(MyLifeEventType.CarbCorrection, minutes, grams.ToString(CultureInfo.InvariantCulture), null);

    private static MyLifeEvent Event(MyLifeEventType type, double minutes, string? value, string? info) => new()
    {
        EventTypeId = type,
        EventDateTime = new DateTimeOffset(Nine.AddMinutes(minutes)).ToUnixTimeMilliseconds() * 10_000,
        InformationFromDevice = info,
        Value = value,
        PatientId = "patient-1",
        DeviceId = "device-1",
    };

    private async Task EditAsync(double from, double to)
    {
        var row = await _store.Context.CarbIntakes.SingleAsync(c => c.Carbs == from);
        row.Carbs = to;
        row.EditedFields = [nameof(CarbIntake.Carbs)];
        await _store.Context.SaveChangesAsync();
        _store.Context.ChangeTracker.Clear();
    }

    private Task DeleteAsPersonAsync(double carbs) =>
        _store.Context.CarbIntakes.Where(row => row.Carbs == carbs)
            .ExecuteUpdateAsync(row => row
                .SetProperty(r => r.DeletedAt, Nine.AddDays(1))
                .SetProperty(r => EF.Property<bool>(r, NocturneDbContext.DeletedByUserProperty), true));

    private async Task AddAsync(string legacyId, double carbs)
    {
        _store.Context.CarbIntakes.Add(new CarbIntakeEntity
        {
            Id = Guid.CreateVersion7(),
            LegacyId = legacyId,
            DataSource = Source,
            Timestamp = Nine,
            Carbs = carbs,
        });
        await _store.Context.SaveChangesAsync();
        _store.Context.ChangeTracker.Clear();
    }

    private async Task<string> BolusIdAsync() => (await _store.Context.Boluses.AsNoTracking().SingleAsync()).LegacyId!;

    private async Task<double[]> CarbsAsync() =>
        await _store.Context.CarbIntakes.AsNoTracking().Select(c => c.Carbs).OrderBy(c => c).ToArrayAsync();

    [Theory]
    [InlineData(Insulin, true)]
    [InlineData(Insulin, false)]
    [InlineData(InsulinAndCarbs, true)]
    [InlineData(InsulinAndCarbs, false)]
    public async Task A_meal_read_in_two_parts_is_stored_once_and_as_one_group(string bolus, bool entryFirst)
    {
        MyLifeEvent[] parts = entryFirst ? [Carbs(0, 30), Bolus(1, bolus)] : [Bolus(1, bolus), Carbs(0, 30)];
        await SyncAsync(parts[0]);
        await SyncAsync(parts[1]);
        await SyncAsync();

        (await CarbsAsync()).Should().Equal(30);
        (await _store.Context.CarbIntakes.AsNoTracking().SingleAsync()).CorrelationId.Should().NotBeNull()
            .And.Be((await _store.Context.Boluses.AsNoTracking().SingleAsync()).CorrelationId);
    }

    [Theory]
    [InlineData(true, 25)]
    [InlineData(false, 30)]
    public async Task Of_two_amounts_for_one_meal_the_one_read_first_stays(bool entryFirst, double expected)
    {
        MyLifeEvent entry = Carbs(0, 25), bolus = Bolus(1, InsulinAndCarbs);
        await SyncAsync(entryFirst ? entry : bolus);
        await SyncAsync(entryFirst ? bolus : entry);

        (await CarbsAsync()).Should().Equal(expected);
    }

    [Theory]
    [InlineData(Insulin)]
    [InlineData(InsulinAndCarbs)]
    public async Task What_a_person_changed_stays_when_the_bolus_is_read(string bolus)
    {
        await SyncAsync(Carbs(0, 30));
        await EditAsync(30, 45);

        await SyncAsync(Bolus(1, bolus));

        (await CarbsAsync()).Should().Equal(45);
    }

    [Theory]
    [InlineData(Insulin)]
    [InlineData(InsulinAndCarbs)]
    public async Task What_a_person_deleted_stays_deleted_when_the_other_part_is_read(string bolus)
    {
        await SyncAsync(Carbs(0, 30));
        await DeleteAsPersonAsync(30);
        await SyncAsync(Bolus(1, bolus));

        (await CarbsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task What_a_person_deleted_from_a_bolus_does_not_come_back_with_its_entry_or_when_the_bolus_goes()
    {
        var bolus = Bolus(1, InsulinAndCarbs);
        await SyncAsync(bolus);
        await DeleteAsPersonAsync(30);

        await SyncAsync(Carbs(0, 30));
        (await CarbsAsync()).Should().BeEmpty();

        bolus.Deleted = true;
        await SyncAsync();
        (await CarbsAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_closer_entry_read_later_changes_nothing_of_the_first(bool deleted)
    {
        await SyncAsync(Bolus(0, Insulin), Carbs(1.5, 30));
        await (deleted ? DeleteAsPersonAsync(30) : EditAsync(30, 45));

        await SyncAsync(Carbs(0.3, 20));

        (await CarbsAsync()).Should().Equal(deleted ? [20] : [20, 45]);
    }

    [Theory]
    [InlineData(Insulin, true)]
    [InlineData(Insulin, false)]
    [InlineData(InsulinAndCarbs, true)]
    [InlineData(InsulinAndCarbs, false)]
    public async Task Another_bolus_read_later_changes_nothing_of_the_entry(string earlierBolus, bool deleted)
    {
        await SyncAsync(Carbs(-1, 30), Bolus(0, Insulin));
        await (deleted ? DeleteAsPersonAsync(30) : EditAsync(30, 45));

        await SyncAsync(Bolus(-2, earlierBolus));

        (await CarbsAsync()).Should().Equal(deleted ? [] : [45]);
    }

    [Fact]
    public async Task Carbs_that_someone_added_to_a_bolus_stay_beside_those_of_a_later_entry()
    {
        await SyncAsync(Bolus(0, Insulin));
        await AddAsync(await BolusIdAsync(), 25);

        await SyncAsync();
        (await CarbsAsync()).Should().Equal(25);

        await SyncAsync(Carbs(1, 30));
        (await CarbsAsync()).Should().Equal(25, 30);
    }

    /// <summary>An earlier release stored the carbs of an entry under the id of its bolus.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(45.0)]
    public async Task Carbs_stored_under_the_bolus_stand_for_the_entry(double? edited)
    {
        await SyncAsync(Bolus(1, Insulin));
        await AddAsync(await BolusIdAsync(), 30);
        if (edited is { } carbs)
            await EditAsync(30, carbs);

        await SyncAsync(Carbs(0, 30));

        (await CarbsAsync()).Should().Equal(edited ?? 30);
    }

    [Theory]
    [InlineData(Insulin)]
    [InlineData(InsulinAndCarbs)]
    public async Task Carbs_stored_twice_are_stored_once_after_a_sync_of_that_time(string info)
    {
        await StoredTwiceAsync(info);

        await SyncAsync();

        (await CarbsAsync()).Should().Equal(30);
    }

    [Fact]
    public async Task Carbs_stored_twice_stay_as_the_person_who_changed_one_left_them()
    {
        await StoredTwiceAsync(InsulinAndCarbs);
        var row = await _store.Context.CarbIntakes.FirstAsync();
        (row.Carbs, row.EditedFields) = (0, [nameof(CarbIntake.Carbs)]);
        await _store.Context.SaveChangesAsync();

        await SyncAsync();

        (await CarbsAsync()).Should().Equal(0, 30);
    }

    private async Task StoredTwiceAsync(string info)
    {
        await SyncAsync(Carbs(0, 30));
        await SyncAsync(Bolus(1, info));
        await AddAsync(await BolusIdAsync(), 30);
        (await CarbsAsync()).Should().Equal(30, 30);
    }

    [Fact]
    public async Task A_bolus_that_goes_leaves_each_of_its_entries_once()
    {
        var bolus = Bolus(1, "{\"AmountOfBolus\":2.5,\"CalcCarbs\":40}");
        await SyncAsync(bolus, Carbs(0, 30), Carbs(2, 10));
        await EditAsync(40, 45);
        bolus.Deleted = true;

        await SyncAsync();
        await SyncAsync();

        (await CarbsAsync()).Should().Equal(10, 30);
    }

    [Fact]
    public async Task A_deleted_copy_of_a_live_bolus_changes_nothing()
    {
        var copy = Bolus(0, Insulin);
        copy.Deleted = true;
        await SyncAsync(Bolus(0, Insulin), Carbs(0.5, 30), Carbs(1, 20), copy);
        var stored = await _store.Context.CarbIntakes.AsNoTracking().Select(c => c.Id).OrderBy(id => id).ToListAsync();

        var bolus = (await _store.Context.Boluses.AsNoTracking().SingleAsync()).Id;

        await SyncAsync();

        (await CarbsAsync()).Should().Equal(20, 30);
        (await _store.Context.Boluses.AsNoTracking().SingleAsync()).Id.Should().Be(bolus);
        (await _store.Context.CarbIntakes.AsNoTracking().Select(c => c.Id).OrderBy(id => id).ToListAsync()).Should().Equal(stored);
    }
}
