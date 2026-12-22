using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.Realtime;

/// <summary>
/// What a client is sent when sources report one event more than once: after every write, the records it
/// was told of and not told to drop are the records a read shows.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Deduplication")]
public sealed class DuplicateCopyBroadcastTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime At = new(2026, 3, 14, 12, 0, 0, DateTimeKind.Utc);
    private const string Pump = DataSources.MyLifeConnector;
    private const string OtherPump = DataSources.AndroidAps;
    private const string ThirdPump = DataSources.Trio;
    private const string Relay = DataSources.TidepoolConnector;

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);
    private readonly Mock<ISignalRBroadcastService> _broadcast = new();
    private readonly List<(string Action, Guid Id)> _sent = [];
    private readonly HashSet<Guid> _held = [];
    private readonly BolusRepository _boluses;
    private readonly CarbIntakeRepository _carbs;
    private readonly SensorGlucoseRepository _glucose;

    public DuplicateCopyBroadcastTests()
    {
        _broadcast.Setup(b => b.BroadcastStorageCreateAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Callback<string, object>((_, payload) => Receive("create", DocId(payload))).Returns(Task.CompletedTask);
        _broadcast.Setup(b => b.BroadcastStorageUpdateAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Callback<string, object>((_, payload) => Receive("update", DocId(payload))).Returns(Task.CompletedTask);
        _broadcast.Setup(b => b.BroadcastStorageDeleteAsync(It.IsAny<string>(), It.IsAny<object>()))
            .Callback<string, object>((_, payload) => Receive("delete", (Guid)Prop(payload, "id"))).Returns(Task.CompletedTask);

        var contexts = _db.CreateContext(TenantId).AsFactory();
        var linker = DeduplicationModules.Linker(contexts);
        var audit = new TestAuditActor();
        var changes = new RecordChangePublisher([new SignalRRecordChangeSubscriber(_broadcast.Object)]);
        _boluses = new BolusRepository(contexts, linker, audit, NullLogger<BolusRepository>.Instance, changes);
        _carbs = new CarbIntakeRepository(contexts, linker, audit, NullLogger<CarbIntakeRepository>.Instance, changes);
        _glucose = new SensorGlucoseRepository(
            contexts, linker, audit, NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System, changes);
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_second_copy_of_a_bolus_is_sent_as_a_delete(bool bulk)
    {
        var first = await _boluses.CreateAsync(Bolus(Pump), WriteOrigin.Live);
        _sent.Clear();

        var second = bulk
            ? (await _boluses.BulkCreateAsync([Bolus(OtherPump)], WriteOrigin.Live)).Single()
            : await _boluses.CreateAsync(Bolus(OtherPump), WriteOrigin.Live);

        _sent.Should().Equal(("delete", second.Id));
        await HoldsWhatReadsShowAsync(_boluses, first.Id);
    }

    [Fact]
    public async Task A_second_copy_of_a_meal_is_sent_as_a_delete()
    {
        var first = await _carbs.CreateAsync(Carbs(Pump), WriteOrigin.Live);
        _sent.Clear();

        var second = await _carbs.CreateAsync(Carbs(OtherPump), WriteOrigin.Live);

        _sent.Should().Equal(("delete", second.Id));
        await HoldsWhatReadsShowAsync(_carbs, first.Id);
    }

    [Fact]
    public async Task Two_copies_in_one_write_are_sent_as_one_record()
    {
        await _boluses.BulkCreateAsync([Bolus(Pump), Bolus(OtherPump)], WriteOrigin.Live);

        _sent.Select(s => s.Action).Should().Equal("create", "delete");
        await HoldsWhatReadsShowAsync(_boluses);
    }

    [Fact]
    public async Task A_copy_that_takes_the_group_over_replaces_the_record_the_client_holds()
    {
        var relayed = await _carbs.CreateAsync(Carbs(Relay), WriteOrigin.Live);
        _sent.Clear();

        var own = await _carbs.CreateAsync(Carbs(Pump), WriteOrigin.Live);

        _sent.Should().Equal(("create", own.Id), ("delete", relayed.Id));
        await HoldsWhatReadsShowAsync(_carbs, own.Id);
    }

    /// <summary>
    /// The third copy joins by the wide window, which picks the earliest copy again: the second, which the
    /// tight window had left behind the first.
    /// </summary>
    [Fact]
    public async Task A_stored_copy_that_takes_the_group_over_is_sent_as_an_update()
    {
        var first = await _boluses.CreateAsync(Bolus(Pump), WriteOrigin.Live);
        var earlier = await _boluses.CreateAsync(Bolus(OtherPump, At.AddSeconds(-20)), WriteOrigin.Live);
        _sent.Clear();

        var third = await _boluses.CreateAsync(Bolus(ThirdPump, At.AddMinutes(5)), WriteOrigin.Live);

        _sent.Should().BeEquivalentTo([("delete", third.Id), ("delete", first.Id), ("update", earlier.Id)]);
        await HoldsWhatReadsShowAsync(_boluses, earlier.Id);
    }

    [Fact]
    public async Task Deleting_the_record_shown_sends_the_copy_that_takes_its_place()
    {
        var first = await _boluses.CreateAsync(Bolus(Pump), WriteOrigin.Live);
        var second = await _boluses.CreateAsync(Bolus(OtherPump), WriteOrigin.Live);
        _sent.Clear();

        await _boluses.DeleteFromSourceAsync(Pump, [LegacyIdOf(Pump)], WriteOrigin.Live);

        _sent.Should().BeEquivalentTo([("update", second.Id), ("delete", first.Id)]);
        await HoldsWhatReadsShowAsync(_boluses, second.Id);
    }

    [Fact]
    public async Task Restoring_the_record_that_outranks_a_copy_drops_the_copy()
    {
        await _carbs.CreateAsync(Carbs(Relay), WriteOrigin.Live);
        var own = await _carbs.CreateAsync(Carbs(Pump), WriteOrigin.Live);
        await _carbs.DeleteFromSourceAsync(Pump, [LegacyIdOf(Pump)], WriteOrigin.Live);

        await _carbs.RestoreAsync(own.Id, WriteOrigin.Live);

        await HoldsWhatReadsShowAsync(_carbs, own.Id);
    }

    [Fact]
    public async Task An_edit_of_a_hidden_copy_is_sent_as_a_delete()
    {
        var first = await _boluses.CreateAsync(Bolus(Pump), WriteOrigin.Live);
        var second = await _boluses.CreateAsync(Bolus(OtherPump), WriteOrigin.Live);
        _sent.Clear();

        second.Insulin = 2.5;
        await _boluses.UpdateAsync(second.Id, second, WriteOrigin.Live);

        _sent.Should().Equal(("delete", second.Id));
        await HoldsWhatReadsShowAsync(_boluses, first.Id);
    }

    [Fact]
    public async Task An_edit_of_the_record_shown_is_sent_as_an_update()
    {
        var first = await _boluses.CreateAsync(Bolus(Pump), WriteOrigin.Live);
        await _boluses.CreateAsync(Bolus(OtherPump), WriteOrigin.Live);
        _sent.Clear();

        first.Insulin = 2.5;
        await _boluses.UpdateAsync(first.Id, first, WriteOrigin.Live);

        _sent.Should().Equal(("update", first.Id));
    }

    [Fact]
    public async Task Two_glucose_streams_are_both_sent()
    {
        var one = await _glucose.CreateAsync(Glucose(DataSources.DexcomConnector, 120), WriteOrigin.Live);
        var other = await _glucose.CreateAsync(Glucose(DataSources.LibreConnector, 160), WriteOrigin.Live);

        _held.Should().BeEquivalentTo([one.Id, other.Id]);
        _sent.Should().NotContain(s => s.Action == "delete");
    }

    [Fact]
    public async Task A_second_copy_of_a_reading_is_sent_as_a_delete()
    {
        var first = await _glucose.CreateAsync(Glucose(DataSources.DexcomConnector, 120), WriteOrigin.Live);
        _sent.Clear();

        var second = await _glucose.CreateAsync(Glucose(Relay, 120), WriteOrigin.Live);

        _sent.Should().Equal(("delete", second.Id));
        _held.Should().Equal(first.Id);
    }

    [Fact]
    public async Task A_reading_that_takes_the_group_over_sends_nothing_of_the_older_one()
    {
        var relayed = await _glucose.CreateAsync(Glucose(Relay, 120), WriteOrigin.Live);
        _sent.Clear();

        var own = await _glucose.CreateAsync(Glucose(DataSources.DexcomConnector, 120), WriteOrigin.Live);

        _sent.Should().Contain(("create", own.Id)).And.NotContain(s => s.Id == relayed.Id);
    }

    [Fact]
    public async Task An_imported_copy_sends_nothing()
    {
        await _boluses.CreateAsync(Bolus(Pump), WriteOrigin.Backfill);
        await _boluses.CreateAsync(Bolus(OtherPump), WriteOrigin.Backfill);

        _sent.Should().BeEmpty();
    }

    private static string LegacyIdOf(string source) => $"{source}-record";

    private static Bolus Bolus(string source, DateTime? at = null) =>
        new() { Timestamp = at ?? At, Insulin = 2.35, DataSource = source, LegacyId = LegacyIdOf(source) };

    private static CarbIntake Carbs(string source) =>
        new() { Timestamp = At, Carbs = 24, DataSource = source, LegacyId = LegacyIdOf(source) };

    private static SensorGlucose Glucose(string source, double mgdl) =>
        new() { Timestamp = At, Mgdl = mgdl, DataSource = source };

    private async Task HoldsWhatReadsShowAsync<TModel>(IV4Repository<TModel> records, Guid? only = null)
        where TModel : class, IV4Record
    {
        var shown = (await records.GetAsync(
                At.AddHours(-1), At.AddHours(1), device: null, source: null, limit: 100, offset: 0, descending: true))
            .Select(r => r.Id).ToList();
        shown.Should().ContainSingle();
        if (only is { } id)
            shown.Should().Equal(id);
        _held.Should().BeEquivalentTo(shown);
    }

    private void Receive(string action, Guid id)
    {
        _sent.Add((action, id));
        if (action == "delete")
            _held.Remove(id);
        else
            _held.Add(id);
    }

    private static Guid DocId(object payload) => ((IV4Record)Prop(payload, "doc")).Id;

    private static object Prop(object payload, string name) =>
        payload.GetType().GetProperty(name)!.GetValue(payload)!;
}
