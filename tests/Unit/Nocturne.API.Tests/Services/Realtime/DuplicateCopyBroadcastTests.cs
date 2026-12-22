using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Realtime;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services.Deduplication;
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
    public async Task A_resend_of_a_hidden_copy_by_its_sync_key_is_sent_as_a_delete()
    {
        var first = await _boluses.CreateAsync(Bolus(Pump), WriteOrigin.Live);
        var copy = Bolus(OtherPump);
        copy.SyncIdentifier = "copy-1";
        var second = await _boluses.CreateAsync(copy, WriteOrigin.Live);
        _sent.Clear();

        var resend = Bolus(OtherPump);
        resend.SyncIdentifier = "copy-1";
        resend.Insulin = 2.5;
        var upsert = await _boluses.UpsertAsync(resend, WriteOrigin.Live);

        upsert.Created.Should().BeFalse();
        _sent.Should().Equal(("delete", second.Id));
        await HoldsWhatReadsShowAsync(_boluses, first.Id);
    }

    /// <summary>The edited copy's flag is read before the insert's linking makes it the record shown.</summary>
    [Fact]
    public async Task One_write_that_edits_a_hidden_copy_and_promotes_it_sends_it_as_an_update()
    {
        var first = await _boluses.CreateAsync(Bolus(Pump), WriteOrigin.Live);
        var earlier = await _boluses.CreateAsync(Bolus(OtherPump, At.AddSeconds(-20)), WriteOrigin.Live);
        _sent.Clear();

        var edit = Bolus(OtherPump, At.AddSeconds(-20));
        edit.Insulin = 2.5;
        var written = await _boluses.BulkUpsertAsync([edit, Bolus(ThirdPump, At.AddMinutes(5))], WriteOrigin.Live);

        var third = written.Single(b => b.DataSource == ThirdPump);
        _sent.Should().BeEquivalentTo([("update", earlier.Id), ("delete", first.Id), ("delete", third.Id)]);
        await HoldsWhatReadsShowAsync(_boluses, earlier.Id);
    }

    /// <summary>
    /// The batch is linked in two chunks. The first ends with a relay's copy and holds the earlier copy of a
    /// stored bolus; the second holds the pump's own copy of the relayed one, and the third copy that makes
    /// the earlier one the record shown.
    /// </summary>
    [Fact]
    public async Task A_batch_whose_later_chunk_moves_an_earlier_chunks_primary_leaves_what_reads_show()
    {
        var stored = await _boluses.CreateAsync(Bolus(Pump), WriteOrigin.Live);
        _sent.Clear();
        var relayedAt = At.AddSeconds(60);
        List<Bolus> batch =
        [
            Dose(OtherPump, At.AddSeconds(-20), 2.35),
            .. Enumerable.Range(0, DuplicateMatching.DedupChunkSize - 2)
                .Select(i => Dose(OtherPump, At.AddMilliseconds(100 * i), 1.0)),
            Dose(Relay, relayedAt, 9.9),
            Dose(Pump, relayedAt.AddSeconds(10), 9.9),
            Dose(ThirdPump, At.AddMinutes(5), 2.35),
        ];

        var written = await _boluses.BulkCreateAsync(batch, WriteOrigin.Live);

        var relayed = written.Single(b => b.DataSource == Relay);
        var third = written.Single(b => b.DataSource == ThirdPump);
        _sent.Where(s => s.Action == "delete").Select(s => s.Id)
            .Should().BeEquivalentTo([stored.Id, relayed.Id, third.Id]);
        _held.Should().BeEquivalentTo(await ShownAsync(_boluses));

        static Bolus Dose(string source, DateTime at, double insulin) =>
            new() { Timestamp = at, Insulin = insulin, DataSource = source };
    }

    /// <summary>A relay's reading still leads the group, as one stored before relays ranked last does.</summary>
    [Fact]
    public async Task One_write_that_edits_a_hidden_reading_and_promotes_it_sends_it_as_an_update()
    {
        var relayed = await _glucose.CreateAsync(Glucose(Relay, 120), WriteOrigin.Live);
        var own = await _glucose.CreateAsync(Glucose(DataSources.DexcomConnector, 120), WriteOrigin.Live);
        await LeadWithAsync(relayed.Id, instead: own.Id);
        _sent.Clear();

        var third = Glucose(DataSources.LibreConnector, 120);
        third.Timestamp = At.AddSeconds(10);
        var written = await _glucose.BulkUpsertAsync([Glucose(DataSources.DexcomConnector, 121), third], WriteOrigin.Live);

        var copy = written.Single(g => g.DataSource == DataSources.LibreConnector);
        _sent.Should().Contain([("update", own.Id), ("delete", copy.Id)])
            .And.NotContain(("delete", own.Id));
    }

    [Fact]
    public async Task One_write_that_edits_a_reading_and_hides_it_sends_it_as_a_delete()
    {
        var relayed = await _glucose.CreateAsync(Glucose(Relay, 120), WriteOrigin.Live);
        _sent.Clear();

        var written = await _glucose.BulkUpsertAsync(
            [Glucose(Relay, 121), Glucose(DataSources.DexcomConnector, 121)], WriteOrigin.Live);

        var own = written.Single(g => g.DataSource == DataSources.DexcomConnector);
        _sent.Should().Contain([("create", own.Id), ("delete", relayed.Id)])
            .And.NotContain(("update", relayed.Id));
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
        new() { Timestamp = At, Mgdl = mgdl, DataSource = source, LegacyId = LegacyIdOf(source) };

    private async Task HoldsWhatReadsShowAsync<TModel>(IV4Repository<TModel> records, Guid? only = null)
        where TModel : class, IV4Record
    {
        var shown = await ShownAsync(records);
        shown.Should().ContainSingle();
        if (only is { } id)
            shown.Should().Equal(id);
        _held.Should().BeEquivalentTo(shown);
    }

    private static async Task<List<Guid>> ShownAsync<TModel>(IV4Repository<TModel> records)
        where TModel : class, IV4Record =>
        [.. (await records.GetAsync(
                At.AddHours(-1), At.AddHours(1), device: null, source: null, limit: 1000, offset: 0, descending: true))
            .Select(r => r.Id)];

    private async Task LeadWithAsync(Guid leader, Guid instead)
    {
        await using var db = _db.CreateContext(TenantId);
        foreach (var (id, leads) in new[] { (instead, false), (leader, true) })
        {
            (await db.LinkedRecords.Where(l => l.RecordId == id)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.IsPrimary, leads))).Should().Be(1);
            (await db.Set<SensorGlucoseEntity>().Where(e => e.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.IsDuplicate, !leads))).Should().Be(1);
        }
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
