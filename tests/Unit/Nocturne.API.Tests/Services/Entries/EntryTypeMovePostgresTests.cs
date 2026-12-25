using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Interceptors;
using Nocturne.Infrastructure.Data.Repositories;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Infrastructure;
using Npgsql;
using Xunit;

namespace Nocturne.API.Tests.Services.Entries;

/// <summary>
/// An edit that changes an entry's type moves the reading between two tables in one transaction on PostgreSQL: it is
/// live in the old table or in the new one whatever fails, and a person's delete of it is never undone.
/// </summary>
[Trait("Category", "Integration")]
public class EntryTypeMovePostgresTests(EntryTypeMovePostgresTests.Database database)
    : IClassFixture<EntryTypeMovePostgresTests.Database>
{
    public sealed class Database() : MigratedDatabase("entry_type_move");

    private const string LegacyId = "5e00000000000000000000a1";
    private static readonly DateTime At = new(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc);

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly AuditContext _person = new() { SubjectId = Guid.NewGuid(), AuthType = "Session", SubjectName = "editor" };
    private readonly List<string> _events = [];
    private readonly CategoryReadContext _reader = new();
    private readonly List<RecordsChanged> _published = [];
    private bool _failDelete;

    private NocturneDbContext Context() =>
        TestContexts.Context(
                database.AppConnectionString, _tenant, npgsql: TestContexts.RetryingBriefly, interceptors: [new MutationAuditInterceptor()])
            .ReadingFrom(reader: _reader, audit: _person);

    private async Task<(SensorGlucoseRepository Sensor, MeterGlucoseRepository Meter)> CreateAsync()
    {
        await using (var conn = new NpgsqlConnection(database.MigratorConnectionString))
        {
            await conn.OpenAsync();
            await conn.SeedTenantAsync(_tenant, $"entry-move-{_tenant:N}", "entry-move-test");
        }

        var events = new Mock<IDataEventSink<Entry>>();
        events.Setup(e => e.OnDeletedAsync(It.IsAny<Entry?>(), It.IsAny<CancellationToken>()))
            .Callback((Entry? e, CancellationToken _) => _events.Add($"delete {e!.Type}"))
            .Returns(() => _failDelete ? throw new InvalidOperationException("lost") : Task.CompletedTask);
        events.Setup(e => e.OnCreatedAsync(It.IsAny<IReadOnlyList<Entry>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<Entry> es, CancellationToken _) => _events.AddRange(es.Select(e => $"create {e.Type}"))).Returns(Task.CompletedTask);
        events.Setup(e => e.OnUpdatedAsync(It.IsAny<Entry>(), It.IsAny<CancellationToken>()))
            .Callback((Entry e, CancellationToken _) => _events.Add($"update {e.Type}")).Returns(Task.CompletedTask);

        var changes = new Mock<IRecordChangePublisher>();
        changes.Setup(c => c.PublishAsync(It.IsAny<RecordsChanged>(), It.IsAny<CancellationToken>()))
            .Callback((RecordsChanged batch, CancellationToken _) => _published.Add(batch)).Returns(Task.CompletedTask);

        var factory = new SuppliedContextFactory(Context);
        return (
            new SensorGlucoseRepository(
                factory, Mock.Of<IDuplicateLinker>(), _person, NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System, entrySink: events.Object),
            new MeterGlucoseRepository(factory, _person, NullLogger<MeterGlucoseRepository>.Instance, changes.Object, events.Object));
    }

    private async Task<SensorGlucose> StoreAsync(SensorGlucoseRepository sensor, string? legacyId)
    {
        var stored = await sensor.CreateAsync(
            new SensorGlucose { Timestamp = At, Mgdl = 120, LegacyId = legacyId, CorrelationId = Guid.CreateVersion7() }, WriteOrigin.Live);
        _events.Clear();
        return stored;
    }

    private static Entry AsMeter(string id) =>
        new() { Id = id, Type = "mbg", Mbg = 140, Mills = new DateTimeOffset(At).ToUnixTimeMilliseconds() };

    private static MeterGlucose Meter(SensorGlucose from) =>
        new() { Timestamp = At, Mgdl = 140, LegacyId = from.LegacyId ?? MongoObjectId.FromGuid(from.Id), CorrelationId = from.CorrelationId };

    private async Task<SensorGlucoseEntity> SensorRowAsync(Guid id)
    {
        await using var db = Context();
        return await db.SensorGlucose.IncludingDeleted().AsNoTracking().SingleAsync(r => r.Id == id);
    }

    private async Task<List<MeterGlucoseEntity>> MeterRowsAsync()
    {
        await using var db = Context();
        return await db.MeterGlucose.IncludingDeleted().AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task A_moved_reading_is_live_in_its_new_table_and_marks_the_row_it_left()
    {
        var (sensor, meter) = await CreateAsync();
        var stored = await StoreAsync(sensor, LegacyId);

        var calibration = new CalibrationRepository(new SuppliedContextFactory(Context), _person, NullLogger<CalibrationRepository>.Instance);
        var result = await EntryDecomposerDoubles.Build(sensor, meter, calibration, audit: _person)
            .DecomposeAsync(AsMeter(LegacyId), WriteOrigin.Live);

        result.CreatedRecords.Should().ContainSingle().Which.Should().BeOfType<MeterGlucose>();
        var left = await SensorRowAsync(stored.Id);
        left.DeletedAt.Should().NotBeNull();
        left.Moved.Should().BeTrue();
        var reached = (await MeterRowsAsync()).Should().ContainSingle().Subject;
        reached.Should().Match<MeterGlucoseEntity>(m => m.DeletedAt == null && !m.Moved && m.LegacyId == LegacyId && m.Mgdl == 140);
        reached.SysUpdatedAt.Should().BeOnOrAfter(left.SysUpdatedAt, "a history client reads the reading after the delete");
        _events.Should().Equal(["delete sgv", "create mbg"], "a client told of the reading must not be told of a delete after it");

        await using var db = Context();
        (await db.SensorGlucose.IncludingDeleted().Where(r => r.Id == stored.Id)
            .Select(r => EF.Property<bool>(r, NocturneDbContext.DeletedByUserProperty)).SingleAsync())
            .Should().BeFalse("the id blocks no upload");
        (await db.MutationAuditLog.AsNoTracking().Where(a => a.Action == "bulk_delete").Select(a => a.AuthType).ToListAsync())
            .Should().Equal(SystemAuditContext.SystemAuthType);
        (await db.MutationAuditLog.AsNoTracking().Where(a => a.Action == "create" && a.EntityType == "MeterGlucose").Select(a => a.ActorSubjectId).ToListAsync())
            .Should().Equal(_person.SubjectId);
    }

    /// <summary>The new table refuses the write after the old row is locked, as a failed statement or a lost connection does.</summary>
    [Theory]
    [InlineData("INSERT")]
    [InlineData("UPDATE")]
    public async Task A_move_that_fails_leaves_the_reading_as_it_was_and_tells_no_client(string failingStatement)
    {
        var (sensor, meter) = await CreateAsync();
        var stored = await StoreAsync(sensor, LegacyId);
        MeterGlucose? own = null;
        if (failingStatement == "UPDATE")
        {
            own = await meter.CreateAsync(new MeterGlucose { Timestamp = At, Mgdl = 90 }, WriteOrigin.Live);
            _events.Clear();
        }

        await using var admin = new NpgsqlConnection(database.MigratorConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin, $"""
            CREATE FUNCTION refuse_{_tenant:N}() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused'; END $$;
            CREATE TRIGGER refuse_{_tenant:N} BEFORE {failingStatement} ON meter_glucose FOR EACH ROW
                WHEN (NEW.tenant_id = '{_tenant}') EXECUTE FUNCTION refuse_{_tenant:N}();
            """);
        try
        {
            var move = () => meter.MoveHereAsync(Meter(stored), own?.Id, [sensor.Retirement(stored.Id)], WriteOrigin.Live);

            await move.Should().ThrowAsync<DbUpdateException>();
        }
        finally
        {
            await ExecuteAsync(admin, $"DROP TRIGGER refuse_{_tenant:N} ON meter_glucose; DROP FUNCTION refuse_{_tenant:N}();");
        }

        (await SensorRowAsync(stored.Id)).Should().Match<SensorGlucoseEntity>(r => r.DeletedAt == null && !r.Moved);
        (await MeterRowsAsync()).Should().OnlyContain(m => m.Mgdl == 90);
        _events.Should().BeEmpty();
    }

    /// <summary>The old row refuses its delete after the reading is written.</summary>
    [Fact]
    public async Task A_retirement_that_fails_leaves_the_reading_in_its_old_table_only()
    {
        var (sensor, meter) = await CreateAsync();
        var stored = await StoreAsync(sensor, LegacyId);

        await using var admin = new NpgsqlConnection(database.MigratorConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin, $"""
            CREATE FUNCTION refuse_{_tenant:N}() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused'; END $$;
            CREATE TRIGGER refuse_{_tenant:N} BEFORE UPDATE ON sensor_glucose FOR EACH ROW
                WHEN (NEW.tenant_id = '{_tenant}' AND NEW.deleted_at IS NOT NULL) EXECUTE FUNCTION refuse_{_tenant:N}();
            """);
        try
        {
            var move = () => meter.MoveHereAsync(Meter(stored), null, [sensor.Retirement(stored.Id)], WriteOrigin.Live);

            await move.Should().ThrowAsync<Exception>();
        }
        finally
        {
            await ExecuteAsync(admin, $"DROP TRIGGER refuse_{_tenant:N} ON sensor_glucose; DROP FUNCTION refuse_{_tenant:N}();");
        }

        (await SensorRowAsync(stored.Id)).DeletedAt.Should().BeNull();
        (await MeterRowsAsync()).Should().BeEmpty();
        _events.Should().BeEmpty();
    }

    /// <summary>The edit read the reading before the person deleted it. A row with no legacy id leaves no key a write is refused by.</summary>
    [Theory]
    [InlineData(LegacyId)]
    [InlineData(null)]
    public async Task A_reading_a_person_deleted_meanwhile_stays_deleted(string? legacyId)
    {
        var (sensor, meter) = await CreateAsync();
        var stored = await StoreAsync(sensor, legacyId);
        await sensor.DeleteAsync(stored.Id, WriteOrigin.Live);
        _events.Clear();

        var written = await meter.MoveHereAsync(Meter(stored), null, [sensor.Retirement(stored.Id)], WriteOrigin.Live);

        written.Should().BeEmpty();
        written.SkippedDeleted.Should().Be(1);
        (await MeterRowsAsync()).Should().BeEmpty();
        (await SensorRowAsync(stored.Id)).Moved.Should().BeFalse("clients are told of the person's delete");
        _events.Should().BeEmpty();
    }

    [Fact]
    public async Task A_move_waits_for_a_persons_delete_under_way_and_keeps_it()
    {
        var (sensor, meter) = await CreateAsync();
        var stored = await StoreAsync(sensor, null);
        await using var deleting = TestContexts.Context(database.AppConnectionString, _tenant);
        await using var transaction = await deleting.Database.BeginTransactionAsync();
        await deleting.SensorGlucose.Where(r => r.Id == stored.Id).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.DeletedAt, DateTime.UtcNow)
            .SetProperty(r => EF.Property<bool>(r, NocturneDbContext.DeletedByUserProperty), true));

        var move = meter.MoveHereAsync(Meter(stored), null, [sensor.Retirement(stored.Id)], WriteOrigin.Live);
        (await Task.WhenAny(move, Task.Delay(TimeSpan.FromMilliseconds(500)))).Should().NotBeSameAs(move, "the delete holds the row");
        await transaction.CommitAsync();

        (await move).SkippedDeleted.Should().Be(1);
        (await MeterRowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_move_to_an_id_a_person_deleted_there_leaves_the_reading_where_it_is()
    {
        var (sensor, meter) = await CreateAsync();
        var deleted = await meter.CreateAsync(new MeterGlucose { Timestamp = At, Mgdl = 90, LegacyId = LegacyId }, WriteOrigin.Live);
        await meter.DeleteAsync(deleted.Id, WriteOrigin.Live);
        var stored = await StoreAsync(sensor, LegacyId);

        var written = await meter.MoveHereAsync(Meter(stored), null, [sensor.Retirement(stored.Id)], WriteOrigin.Live);

        written.SkippedDeleted.Should().Be(1);
        (await SensorRowAsync(stored.Id)).Should().Match<SensorGlucoseEntity>(r => r.DeletedAt == null && !r.Moved);
        _events.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_move_onto_a_reading_of_the_new_type_writes_that_row_and_stamps_it_last(bool changes)
    {
        var (sensor, meter) = await CreateAsync();
        var stored = await StoreAsync(sensor, LegacyId);
        var own = await meter.CreateAsync(new MeterGlucose { Timestamp = At, Mgdl = changes ? 90 : 140, LegacyId = LegacyId, CorrelationId = stored.CorrelationId }, WriteOrigin.Live);
        _events.Clear();

        var written = await meter.MoveHereAsync(Meter(stored), changes ? own.Id : null, [sensor.Retirement(stored.Id)], WriteOrigin.Live);

        written.Should().ContainSingle().Which.Id.Should().Be(own.Id);
        written.Created.Should().BeEmpty();
        var left = await SensorRowAsync(stored.Id);
        left.Moved.Should().BeTrue();
        (await MeterRowsAsync()).Should().ContainSingle().Which.Should().Match<MeterGlucoseEntity>(
            m => m.Mgdl == 140 && m.SysUpdatedAt >= left.SysUpdatedAt);
        _events.Should().Equal(["delete sgv", "update mbg"], "a client told to drop the id is told of the reading that holds it");
    }

    /// <summary>A member limited to 24 hours moves a reading it can read onto one from before its window, which it cannot.</summary>
    [Fact]
    public async Task A_limited_editors_move_onto_a_hidden_reading_stamps_it_last_and_broadcasts_nothing_only_it_holds()
    {
        var (sensor, meter) = await CreateAsync();
        var stored = await sensor.CreateAsync(
            new SensorGlucose { Timestamp = DateTime.UtcNow.AddHours(-1), Mgdl = 120, LegacyId = LegacyId, CorrelationId = Guid.CreateVersion7() },
            WriteOrigin.Live);
        var hidden = await meter.CreateAsync(
            new MeterGlucose { Timestamp = At, Mgdl = 140, LegacyId = LegacyId, CorrelationId = Guid.CreateVersion7() }, WriteOrigin.Live);
        _published.Clear();
        _events.Clear();
        _reader.ClampMemberHistory();
        (await MeterRowsAsync()).Should().BeEmpty("the editor cannot read the reading it reaches");

        await meter.MoveHereAsync(Meter(stored), null, [sensor.Retirement(stored.Id)], WriteOrigin.Live);

        _events.Should().Equal("delete sgv", "update mbg");
        var sent = _published.SelectMany(b => b.Changes).SelectMany(c => c.Updated).OfType<MeterGlucose>().ToList();
        sent.Should().NotBeEmpty().And.OnlyContain(m => m.Id == hidden.Id && m.CorrelationId == stored.CorrelationId);
        await using var everything = TestContexts.Context(database.AppConnectionString, _tenant);
        var left = await everything.SensorGlucose.IncludingDeleted().AsNoTracking().SingleAsync();
        var reached = await everything.MeterGlucose.AsNoTracking().SingleAsync();
        left.Moved.Should().BeTrue();
        reached.CorrelationId.Should().Be(hidden.CorrelationId);
        reached.SysUpdatedAt.Should().BeOnOrAfter(left.SysUpdatedAt, "a history client reads the reading after the delete");
    }

    /// <summary>The reading would keep values of the hidden one, which the editor could then read.</summary>
    [Fact]
    public async Task A_limited_editors_move_that_would_bring_a_hidden_reading_into_the_window_changes_nothing()
    {
        var (sensor, meter) = await CreateAsync();
        var recent = DateTime.UtcNow.AddHours(-1);
        var stored = await sensor.CreateAsync(
            new SensorGlucose { Timestamp = recent, Mgdl = 120, LegacyId = LegacyId, CorrelationId = Guid.CreateVersion7() }, WriteOrigin.Live);
        await meter.CreateAsync(new MeterGlucose { Timestamp = At, Mgdl = 90, LegacyId = LegacyId }, WriteOrigin.Live);
        _events.Clear();
        _reader.ClampMemberHistory();
        var moved = Meter(stored);
        moved.Timestamp = recent;

        var move = () => meter.MoveHereAsync(moved, null, [sensor.Retirement(stored.Id)], WriteOrigin.Live);

        await move.Should().ThrowAsync<HistoryClampRefusalException>();
        await using var everything = TestContexts.Context(database.AppConnectionString, _tenant);
        (await everything.SensorGlucose.AsNoTracking().SingleAsync()).Should().Match<SensorGlucoseEntity>(r => r.DeletedAt == null && !r.Moved);
        (await everything.MeterGlucose.AsNoTracking().SingleAsync()).Should().Match<MeterGlucoseEntity>(m => m.Mgdl == 90 && m.Timestamp == At);
        _events.Should().BeEmpty();
    }

    [Fact]
    public async Task A_client_told_of_the_delete_is_told_of_the_reading_though_an_announcement_fails()
    {
        var (sensor, meter) = await CreateAsync();
        var stored = await StoreAsync(sensor, LegacyId);
        _failDelete = true;

        var move = () => meter.MoveHereAsync(Meter(stored), null, [sensor.Retirement(stored.Id)], WriteOrigin.Live);

        var thrown = (await move.Should().ThrowAsync<InvalidOperationException>()).Which;
        CommittedWrite.TryGet<BulkWrite<MeterGlucose>>(thrown, out var committed).Should().BeTrue("the move stands");
        committed!.Created.Should().ContainSingle();
        _events.Should().Equal("delete sgv", "create mbg");
    }

    /// <summary>An older version beside this one restores the row and does not know the mark.</summary>
    [Fact]
    public async Task A_live_row_still_marked_moved_is_no_moved_row_to_history()
    {
        var (sensor, meter) = await CreateAsync();
        var readings = await StoreAsync(sensor, LegacyId);
        var checks = await meter.CreateAsync(new MeterGlucose { Timestamp = At, Mgdl = 90 }, WriteOrigin.Live);
        await using (var db = Context())
        {
            await db.SensorGlucose.Where(r => r.Id == readings.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Moved, true));
            await db.MeterGlucose.Where(r => r.Id == checks.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Moved, true));
        }

        (await sensor.GetCanonicalModifiedSinceAsync(0, 10)).Should().OnlyContain(r => !r.Moved);
        (await meter.GetModifiedSinceAsync(0, 10)).Should().OnlyContain(r => !r.Moved);
    }

    [Fact]
    public async Task A_restored_row_is_no_longer_one_a_reading_moved_from()
    {
        var (sensor, meter) = await CreateAsync();
        var stored = await StoreAsync(sensor, LegacyId);
        await meter.MoveHereAsync(Meter(stored), null, [sensor.Retirement(stored.Id)], WriteOrigin.Live);

        await sensor.RestoreAsync(stored.Id, WriteOrigin.Live);

        (await SensorRowAsync(stored.Id)).Should().Match<SensorGlucoseEntity>(r => r.DeletedAt == null && !r.Moved);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
