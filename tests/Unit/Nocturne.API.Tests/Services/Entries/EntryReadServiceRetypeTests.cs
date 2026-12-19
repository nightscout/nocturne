using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Entries;
using Nocturne.API.Services.Platform;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Queries;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Services.Entries;

/// <summary>
/// The id an entry is served under reaches it however it is stored: the 24-hex prefix of a uuid legacy
/// id names that reading. A reading an edit moved to another type's table is one live reading, so the row
/// it moved from is neither a tombstone nor a delete in v3 history while its id is live.
/// </summary>
[Trait("Category", "Unit")]
public class EntryReadServiceRetypeTests
{
    private static readonly DateTime Cursor = new(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly long CursorMills = new DateTimeOffset(Cursor).ToUnixTimeMilliseconds();

    private readonly Mock<ISensorGlucoseRepository> _sg = new();
    private readonly Mock<IMeterGlucoseRepository> _mg = new();
    private readonly Mock<ICalibrationRepository> _cal = new();
    private readonly Mock<IDecomposedEntryKeys> _keys = new();
    private readonly EntryReadService _sut;

    public EntryReadServiceRetypeTests()
    {
        var demoMode = new Mock<IDemoModeService>();
        demoMode.Setup(d => d.IsEnabled).Returns(false);
        _sg.Setup(r => r.GetCanonicalModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _mg.Setup(r => r.GetModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _cal.Setup(r => r.GetModifiedSinceAsync(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _sg.Setup(r => r.GetTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _mg.Setup(r => r.GetTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _cal.Setup(r => r.GetTombstonesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _sg.Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _sg.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _mg.Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _mg.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _cal.Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _cal.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _keys.Setup(k => k.GetLiveTypesByCorrelationIdAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlySet<string>>());
        _sut = new EntryReadService(
            _sg.Object, _mg.Object, _cal.Object, new DemoReadScope(demoMode.Object, new SettableTenantAccessor()), _keys.Object,
            NullLogger<EntryReadService>.Instance);
    }

    private static SensorGlucose Sg(string? legacyId, int writtenMinute = 1) => new()
    {
        Id = Guid.CreateVersion7(),
        CorrelationId = Guid.CreateVersion7(),
        LegacyId = legacyId,
        Timestamp = Cursor.AddHours(-1),
        Mgdl = 120,
        Device = "sensor",
        DataSource = "cgm",
        CreatedAt = Cursor,
        ModifiedAt = Cursor.AddMinutes(writtenMinute),
    };

    private static MeterGlucose Mg(string? legacyId, int writtenMinute = 2) => new()
    {
        Id = Guid.CreateVersion7(),
        CorrelationId = Guid.CreateVersion7(),
        LegacyId = legacyId,
        Timestamp = Cursor.AddHours(-1),
        Mgdl = 140,
        Device = "meter",
        CreatedAt = Cursor,
        ModifiedAt = Cursor.AddMinutes(writtenMinute),
    };

    private static Calibration Cal(string? legacyId, int writtenMinute = 3) => new()
    {
        Id = Guid.CreateVersion7(),
        CorrelationId = Guid.CreateVersion7(),
        LegacyId = legacyId,
        Timestamp = Cursor.AddHours(-1),
        Device = "sensor",
        CreatedAt = Cursor,
        ModifiedAt = Cursor.AddMinutes(writtenMinute),
    };

    [Fact]
    public async Task The_prefix_of_a_uuid_legacy_id_reads_the_reading_stored_under_it()
    {
        var uuid = Guid.NewGuid();
        var served = MongoObjectId.FromGuid(uuid);
        var stored = Mg(uuid.ToString());
        _mg.Setup(r => r.GetByLegacyIdUuidPrefixAsync(served, It.IsAny<CancellationToken>())).ReturnsAsync(stored);

        (await _sut.GetStoredByIdAsync(served)).Should().BeSameAs(stored);
        (await _sut.GetByIdAsync(served))!.Type.Should().Be("mbg");
    }

    [Fact]
    public async Task The_uuid_prefix_reads_in_entry_table_order()
    {
        var uuid = Guid.NewGuid();
        var served = MongoObjectId.FromGuid(uuid);
        var sensor = Sg(uuid.ToString());
        var meter = Mg(uuid.ToString("N"));
        var calibration = Cal(uuid.ToString("N"));
        _sg.Setup(r => r.GetByLegacyIdUuidPrefixAsync(served, It.IsAny<CancellationToken>())).ReturnsAsync(sensor);
        _mg.Setup(r => r.GetByLegacyIdUuidPrefixAsync(served, It.IsAny<CancellationToken>())).ReturnsAsync(meter);
        _cal.Setup(r => r.GetByLegacyIdUuidPrefixAsync(served, It.IsAny<CancellationToken>())).ReturnsAsync(calibration);

        (await _sut.GetStoredByIdAsync(served)).Should().BeSameAs(sensor);

        _sg.Setup(r => r.GetByLegacyIdUuidPrefixAsync(served, It.IsAny<CancellationToken>())).ReturnsAsync((SensorGlucose?)null);
        (await _sut.GetStoredByIdAsync(served)).Should().BeSameAs(meter);

        _mg.Setup(r => r.GetByLegacyIdUuidPrefixAsync(served, It.IsAny<CancellationToken>())).ReturnsAsync((MeterGlucose?)null);
        (await _sut.GetStoredByIdAsync(served)).Should().BeSameAs(calibration);
    }

    [Fact]
    public async Task A_reading_whose_own_id_the_prefix_names_comes_before_a_uuid_legacy_id()
    {
        var own = Mg(null);
        var served = MongoObjectId.FromGuid(own.Id);
        _mg.Setup(r => r.GetByGuidRangeAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(own);
        _sg.Setup(r => r.GetByLegacyIdUuidPrefixAsync(served, It.IsAny<CancellationToken>())).ReturnsAsync(Sg(Guid.NewGuid().ToString()));

        (await _sut.GetStoredByIdAsync(served)).Should().BeSameAs(own);
    }

    [Fact]
    public async Task The_tombstones_of_another_type_are_not_named_while_the_id_is_live()
    {
        var live = Mg("moved");
        _mg.Setup(r => r.GetByLegacyIdAsync("moved", It.IsAny<CancellationToken>())).ReturnsAsync(live);
        var retired = new StoredTombstone("sensor_glucose", Guid.NewGuid(), null, DeletedByUser: false);
        var ownType = new StoredTombstone("meter_glucose", Guid.NewGuid(), null, DeletedByUser: true);
        _sg.Setup(r => r.GetTombstonesAsync("moved", It.IsAny<CancellationToken>())).ReturnsAsync([retired]);
        _mg.Setup(r => r.GetTombstonesAsync("moved", It.IsAny<CancellationToken>())).ReturnsAsync([ownType]);

        (await _sut.GetTombstonesAsync("moved")).Should().Equal(ownType);
    }

    [Fact]
    public async Task Every_tombstone_is_named_once_the_id_is_not_live()
    {
        var retired = new StoredTombstone("sensor_glucose", Guid.NewGuid(), null, DeletedByUser: false);
        var deleted = new StoredTombstone("meter_glucose", Guid.NewGuid(), null, DeletedByUser: true);
        _sg.Setup(r => r.GetTombstonesAsync("moved", It.IsAny<CancellationToken>())).ReturnsAsync([retired]);
        _mg.Setup(r => r.GetTombstonesAsync("moved", It.IsAny<CancellationToken>())).ReturnsAsync([deleted]);

        (await _sut.GetTombstonesAsync("moved")).Should().Equal(retired, deleted);
    }

    [Fact]
    public async Task History_leaves_out_the_row_a_reading_moved_from()
    {
        var retired = Sg("5e00000000000000000000a1");
        var moved = Mg("5e00000000000000000000a1");
        History(retired, deleted: true, heldBy: "mbg");
        History(moved, deleted: false);
        _mg.Setup(r => r.GetByServedIdsAsync(
                It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { "5e00000000000000000000a1" })), It.IsAny<CancellationToken>()))
            .ReturnsAsync([moved]);

        var page = await _sut.GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Select(e => (e.Type, e.IsValid)).Should().Equal(("mbg", (bool?)true));
        page.CursorMills.Should().Be(new DateTimeOffset(moved.ModifiedAt).ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task History_leaves_out_a_row_with_no_legacy_id_whose_served_id_a_reading_of_another_type_holds()
    {
        var retired = Cal(null);
        var served = MongoObjectId.FromGuid(retired.Id);
        History(retired, deleted: true, heldBy: "sgv");
        _sg.Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Sg(retired.Id.ToString(), writtenMinute: 5)]);

        var page = await _sut.GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Should().BeEmpty();
        _sg.Verify(r => r.GetByServedIdsAsync(
            It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { served })), It.IsAny<CancellationToken>()));
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("cal")]
    public async Task History_leaves_out_a_deleted_row_whose_served_id_a_reading_of_another_type_holds(string holder)
    {
        const string id = "5e00000000000000000000a1";
        History(Mg(id), deleted: true, heldBy: holder);
        if (holder == "sgv")
            _sg.Setup(r => r.GetByServedIdsAsync(It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { id })), It.IsAny<CancellationToken>()))
                .ReturnsAsync([Sg(id, writtenMinute: 5)]);
        else
            _cal.Setup(r => r.GetByServedIdsAsync(It.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { id })), It.IsAny<CancellationToken>()))
                .ReturnsAsync([Cal(id, writtenMinute: 5)]);

        (await _sut.GetModifiedSinceAsync(CursorMills, 1000)).Records.Should().BeEmpty();
        _sg.Verify(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _mg.Verify(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _cal.Verify(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task History_leaves_out_a_moved_row_whose_correlation_its_own_type_also_holds()
    {
        const string id = "5e00000000000000000000a1";
        History(Cal(id, writtenMinute: 3), deleted: true, heldBy: "cal", alsoHeldBy: "sgv");
        _cal.Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Cal(id, writtenMinute: 1)]);
        _sg.Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Sg(id, writtenMinute: 5)]);

        (await _sut.GetModifiedSinceAsync(CursorMills, 1000)).Records.Should().BeEmpty();
    }

    [Theory]
    [InlineData("mbg", "sgv")]
    [InlineData("cal", "mbg")]
    [InlineData("mbg", "cal")]
    public async Task History_leaves_out_a_row_whose_free_text_legacy_id_a_reading_of_another_type_holds(string type, string holder)
    {
        History(type == "mbg" ? Mg("free-text") : Cal("free-text"), deleted: true, heldBy: holder);
        switch (holder)
        {
            case "sgv":
                _sg.Setup(r => r.GetByLegacyIdsAsync(
                        It.Is<IEnumerable<string>>(ids => ids.SequenceEqual(new[] { "free-text" })), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([Sg("free-text", writtenMinute: 5)]);
                break;
            case "mbg":
                _mg.Setup(r => r.GetByLegacyIdsAsync(
                        It.Is<IEnumerable<string>>(ids => ids.SequenceEqual(new[] { "free-text" })), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([Mg("free-text", writtenMinute: 5)]);
                break;
            default:
                _cal.Setup(r => r.GetByLegacyIdsAsync(
                        It.Is<IEnumerable<string>>(ids => ids.SequenceEqual(new[] { "free-text" })), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([Cal("free-text", writtenMinute: 5)]);
                break;
        }

        (await _sut.GetModifiedSinceAsync(CursorMills, 1000)).Records.Should().BeEmpty();
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("mbg")]
    [InlineData("cal")]
    public async Task History_delivers_a_delete_whose_correlation_only_its_own_type_holds_and_resolves_no_served_id(string type)
    {
        const string id = "5e00000000000000000000a1";
        History(type switch { "sgv" => Sg(id), "mbg" => Mg(id), _ => Cal(id) }, deleted: true, heldBy: type);

        var page = await _sut.GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Select(e => (e.Id, e.Type)).Should().Equal((id, type));
        _sg.Verify(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _mg.Verify(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _cal.Verify(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_history_page_with_no_delete_reads_no_other_table()
    {
        History(Mg("5e00000000000000000000a1"), deleted: false);

        await _sut.GetModifiedSinceAsync(CursorMills, 1000);

        _sg.Verify(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _keys.Verify(
            k => k.GetLiveTypesByCorrelationIdAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_history_page_whose_deletes_moved_nothing_resolves_no_served_id()
    {
        var deleted = Mg("5e00000000000000000000a1");
        History(deleted, deleted: true);

        var page = await _sut.GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Select(e => (e.Id, e.IsValid)).Should().Equal(("5e00000000000000000000a1", (bool?)false));
        _keys.Verify(
            k => k.GetLiveTypesByCorrelationIdAsync(
                It.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { deleted.CorrelationId!.Value })), It.IsAny<CancellationToken>()),
            Times.Once);
        _sg.Verify(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _mg.Verify(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _cal.Verify(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task History_delivers_a_delete_whose_correlation_another_type_holds_under_another_id()
    {
        History(Mg("5e00000000000000000000a1"), deleted: true, heldBy: "sgv");
        _sg.Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Sg("5e00000000000000000000b2", writtenMinute: 5)]);

        var page = await _sut.GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Select(e => (e.Id, e.IsValid)).Should().Equal(("5e00000000000000000000a1", (bool?)false));
    }

    [Fact]
    public async Task History_delivers_a_delete_written_after_the_reading_of_another_type_that_holds_its_id()
    {
        const string id = "5e00000000000000000000a1";
        History(Cal(id, writtenMinute: 3), deleted: true, heldBy: "mbg");
        _mg.Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Mg(id, writtenMinute: 2)]);

        var page = await _sut.GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Select(e => (e.Type, e.IsValid)).Should().Equal(("cal", (bool?)false));
    }

    [Fact]
    public async Task History_delivers_a_delete_stamped_at_the_same_time_as_the_reading_of_another_type_that_holds_its_id()
    {
        const string id = "5e00000000000000000000a1";
        History(Cal(id, writtenMinute: 3), deleted: true, heldBy: "mbg");
        _mg.Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Mg(id, writtenMinute: 3)]);

        var page = await _sut.GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Select(e => (e.Type, e.IsValid)).Should().Equal(("cal", (bool?)false));
    }

    [Fact]
    public async Task History_delivers_a_delete_with_no_correlation_and_reads_no_other_table()
    {
        var deleted = Mg("5e00000000000000000000a1");
        deleted.CorrelationId = null;
        History(deleted, deleted: true);

        var page = await _sut.GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Select(e => e.IsValid).Should().Equal((bool?)false);
        _keys.Verify(
            k => k.GetLiveTypesByCorrelationIdAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void History(IV4Record record, bool deleted, string? heldBy = null, string? alsoHeldBy = null)
    {
        if (heldBy is not null)
        {
            _keys.Setup(k => k.GetLiveTypesByCorrelationIdAsync(
                    It.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(record.CorrelationId!.Value)), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<Guid, IReadOnlySet<string>>
                {
                    [record.CorrelationId!.Value] = alsoHeldBy is null
                        ? new HashSet<string> { heldBy }
                        : new HashSet<string> { heldBy, alsoHeldBy },
                });
        }

        switch (record)
        {
            case SensorGlucose sg:
                _sg.Setup(r => r.GetCanonicalModifiedSinceAsync(CursorMills, It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new HistoryRecord<SensorGlucose>(sg, deleted)]);
                break;
            case MeterGlucose mg:
                _mg.Setup(r => r.GetModifiedSinceAsync(CursorMills, It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new HistoryRecord<MeterGlucose>(mg, deleted)]);
                break;
            case Calibration cal:
                _cal.Setup(r => r.GetModifiedSinceAsync(CursorMills, It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new HistoryRecord<Calibration>(cal, deleted)]);
                break;
        }
    }
}
