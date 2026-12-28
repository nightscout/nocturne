using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Repositories.V4;

/// <summary>
/// Which stored records write-back may have sent upstream, which decides whether a pulled copy of one can be
/// its echo: one that keeps what was sent, or one another uploader wrote live before that was kept. A row the
/// Nightscout connector wrote live that keeps nothing was never sent.
/// </summary>
[Trait("Category", "Unit")]
[Trait("Category", "Repository")]
public class WriteBackMaySendTests : IDisposable
{
    private const string Connector = DataSources.NightscoutConnector;
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000b6");
    private static readonly DateTime At = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTestDatabase _db = TestDbContextFactory.CreateSqliteWithTenant(TenantId);

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private SensorGlucoseRepository Readings() => new(
        new TestNocturneDbContextFactory(_db.CreateContext()), Mock.Of<IDuplicateLinker>(), new TestAuditActor(),
        NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System);

    private DecomposedActivityKeys Activities() => new(new TestNocturneDbContextFactory(_db.CreateContext()), TimeProvider.System);

    private static SensorGlucoseEntity Reading(string? legacyId, string source, bool live, string? sent) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = TenantId,
        Timestamp = At,
        Mgdl = 120,
        LegacyId = legacyId,
        DataSource = source,
        WrittenLive = live,
        WriteBackSentFingerprint = sent,
    };

    private static StateSpanEntity Span(string? legacyId, string source, bool live, string? sent) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = TenantId,
        StartTimestamp = At,
        Category = "Exercise",
        State = "exercise",
        LegacyId = legacyId,
        Source = source,
        WrittenLive = live,
        WriteBackSentFingerprint = sent,
    };

    private async Task StoreAsync(params object[] rows)
    {
        await using var db = _db.CreateContext();
        db.AddRange(rows);
        await db.SaveChangesAsync();
    }

    public static TheoryData<string, bool, string?, bool> Rows => new()
    {
        { Connector, false, "sent", true },
        { Connector, true, "sent", true },
        { Connector, true, null, false },
        { Connector, false, null, false },
        { "other-app", true, null, true },
        { "other-app", false, "sent", true },
        { "other-app", false, null, false },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task A_record_may_have_been_sent_when_it_keeps_a_send_or_another_uploader_wrote_it_live(
        string source, bool live, string? sent, bool maySend)
    {
        var reading = Reading("record", source, live, sent);
        var span = Span("record", source, live, sent);
        await StoreAsync(reading, span);

        WriteBackSendable[] expected = maySend ? [new("record", source, sent, true)] : [];
        (await Readings().GetLegacyIdsWriteBackMaySendAsync(["record"], Connector))
            .Should().Equal(expected.Select(e => e with { Row = new StoredAt(reading.Id, reading.Timestamp) }));
        (await Activities().GetLegacyIdsWriteBackMaySendAsync(["record"], Connector))
            .Should().Equal(expected.Select(e => e with { Row = new StoredAt(span.Id, span.StartTimestamp) }));
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task A_record_that_holds_no_legacy_id_is_weighed_the_same_by_its_own(
        string source, bool live, string? sent, bool maySend)
    {
        var reading = Reading(null, source, live, sent);
        var span = Span(null, source, live, sent);
        await StoreAsync(reading, span);

        (await Readings().FindUnkeyedOwnIdsAsync([reading.Id.ToString()], Connector))
            .Should().Equal(new UnkeyedOwnId(
                reading.Id.ToString(), maySend, source, sent, true, new StoredAt(reading.Id, reading.Timestamp)));
        (await Activities().FindUnkeyedOwnIdsAsync([span.Id.ToString(), "no-uuid"], Connector))
            .Should().Equal(new UnkeyedOwnId(span.Id.ToString(), maySend, source, sent, true));
    }

    [Fact]
    public async Task A_deleted_record_is_told_from_a_live_one()
    {
        var reading = Reading("record", "other-app", live: true, "sent");
        var span = Span("record", "other-app", live: true, "sent");
        var unkeyed = Span(null, "other-app", live: true, "sent");
        reading.DeletedAt = span.DeletedAt = unkeyed.DeletedAt = At;
        await using (var db = _db.CreateContext())
        {
            db.AddRange(reading, span, unkeyed);
            foreach (var row in (object[])[reading, span, unkeyed])
                db.Entry(row).Property("DeletedByUser").CurrentValue = true;
            await db.SaveChangesAsync();
        }

        (await Readings().GetLegacyIdsWriteBackMaySendAsync(["record"], Connector))
            .Should().ContainSingle().Which.Live.Should().BeFalse();
        (await Activities().GetLegacyIdsWriteBackMaySendAsync(["record"], Connector))
            .Should().ContainSingle().Which.Live.Should().BeFalse();
        (await Activities().FindUnkeyedOwnIdsAsync([unkeyed.Id.ToString()], Connector))
            .Should().ContainSingle().Which.Live.Should().BeFalse();
    }

    /// <summary>A device status snapshot records that a live write stored it and keeps no send.</summary>
    [Fact]
    public async Task A_table_that_keeps_no_send_is_weighed_by_who_wrote_it()
    {
        var id = Guid.CreateVersion7();
        await StoreAsync(
            new ApsSnapshotEntity
            {
                Id = id,
                TenantId = TenantId,
                Timestamp = At,
                LegacyId = "record",
                DataSource = "other-app",
                WrittenLive = true,
                AidAlgorithm = "OpenAps",
            });
        var snapshots = new ApsSnapshotRepository(
            new TestNocturneDbContextFactory(_db.CreateContext()), new TestAuditActor(), NullLogger<ApsSnapshotRepository>.Instance);

        (await snapshots.GetLegacyIdsWriteBackMaySendAsync(["record"], Connector))
            .Should().Equal(new WriteBackSendable("record", "other-app", null, true, new StoredAt(id, At)));
    }

    [Fact]
    public async Task An_activity_named_by_its_own_id_takes_that_id_as_its_legacy_id()
    {
        var span = Span(null, Connector, live: true, null);
        var keyed = Span("keyed", Connector, live: true, null);
        var other = Span(null, Connector, live: true, null);
        await StoreAsync(span, keyed, other);

        (await Activities().AdoptOwnIdsAsync([span.Id.ToString(), keyed.Id.ToString(), "no-uuid"]))
            .Should().Equal(span.Id.ToString());

        await using var db = _db.CreateContext();
        var stored = await db.StateSpans.AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.LegacyId);
        stored.Should().BeEquivalentTo(new Dictionary<Guid, string?>
        {
            [span.Id] = span.Id.ToString(),
            [keyed.Id] = "keyed",
            [other.Id] = null,
        });
        (await Activities().AdoptOwnIdsAsync(["no-uuid"])).Should().BeEmpty();
    }

    /// <summary>
    /// An entry sent again under its id with another type is stored in another table, beside the one it was.
    /// </summary>
    [Fact]
    public async Task An_entry_is_retyped_when_its_id_is_held_as_another_type()
    {
        await StoreAsync(
            Reading("sgv-held", "app", true, null), Reading("now-mbg", "app", true, null), Reading("twice", "app", true, null),
            Reading("not-asked", "app", true, null),
            new MeterGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At, Mgdl = 90, LegacyId = "" },
            new MeterGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At, Mgdl = 90, LegacyId = "now-sgv" },
            new MeterGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At, Mgdl = 90, LegacyId = "mbg-held" },
            new MeterGlucoseEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At, Mgdl = 90 },
            new CalibrationEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At, LegacyId = "cal-held" },
            new CalibrationEntity { Id = Guid.CreateVersion7(), TenantId = TenantId, Timestamp = At, LegacyId = "was-cal" });
        var keys = new DecomposedEntryKeys(new TestNocturneDbContextFactory(_db.CreateContext()), TimeProvider.System);

        var retyped = await keys.GetRetypedAsync(
        [
            Sent("sgv-held", "sgv"), Sent("now-mbg", "mbg"), Sent("now-sgv", "SGV"), Sent("mbg-held", "mbg"),
            Sent("cal-held", "cal"), Sent("was-cal", "sgv"), Sent("absent", "sgv"), Sent(null, "sgv"), Sent("", "sgv"),
            Sent("twice", "mbg"), Sent("twice", "sgv"),
        ]);

        retyped.Should().BeEquivalentTo("now-mbg", "now-sgv", "was-cal");
        (await keys.GetRetypedAsync([Sent(null, "sgv")])).Should().BeEmpty();

        static Entry Sent(string? id, string type) => new() { Id = id, Type = type };
    }

    /// <summary>
    /// An edit that changes an entry's type deletes the reading it was as the system before it stores the new one,
    /// so that reading still names it retyped. A reading a person deleted does not.
    /// </summary>
    [Fact]
    public async Task An_entry_is_retyped_when_its_id_is_held_by_a_reading_an_edit_moved()
    {
        var moved = Reading("moved", "app", true, null);
        moved.DeletedAt = At;
        var deleted = Reading("deleted", "app", true, null);
        deleted.DeletedAt = At;
        await using (var db = _db.CreateContext())
        {
            db.AddRange(moved, deleted);
            db.Entry(deleted).Property<bool>(NocturneDbContext.DeletedByUserProperty).CurrentValue = true;
            await db.SaveChangesAsync();
        }
        var keys = new DecomposedEntryKeys(new TestNocturneDbContextFactory(_db.CreateContext()), TimeProvider.System);

        var retyped = await keys.GetRetypedAsync(
            [new Entry { Id = "moved", Type = "mbg" }, new Entry { Id = "deleted", Type = "mbg" }]);

        retyped.Should().BeEquivalentTo("moved");
    }
}
