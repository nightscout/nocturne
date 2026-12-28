using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Entries;
using Nocturne.API.Services.Platform;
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
        _sut = new EntryReadService(
            _sg.Object, _mg.Object, _cal.Object, new DemoReadScope(demoMode.Object, new SettableTenantAccessor()),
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
        var moved = Mg("5e00000000000000000000a1");
        History(Sg("5e00000000000000000000a1"), deleted: true, moved: true);
        History(moved, deleted: false);

        var page = await _sut.GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Select(e => (e.Type, e.IsValid)).Should().Equal(("mbg", (bool?)true));
        page.CursorMills.Should().Be(new DateTimeOffset(moved.ModifiedAt).ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData("mbg")]
    [InlineData("cal")]
    public async Task History_leaves_out_a_moved_row_whatever_follows_it(string type)
    {
        IV4Record row = type == "mbg" ? Mg(null) : Cal(null);
        History(row, deleted: true, moved: true);

        var page = await _sut.GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Should().BeEmpty();
        page.CursorMills.Should().Be(new DateTimeOffset(row.ModifiedAt).ToUnixTimeMilliseconds());
    }

    /// <summary>A delete is told of whatever another type holds under its id, and however late that reading was edited.</summary>
    [Theory]
    [InlineData("sgv", 0)]
    [InlineData("sgv", 9)]
    [InlineData("cal", 9)]
    public async Task History_delivers_a_delete_that_moved_nothing(string type, int otherWrittenMinute)
    {
        const string id = "5e00000000000000000000a1";
        History(type == "sgv" ? Sg(id) : Cal(id), deleted: true);
        History(Mg(id, otherWrittenMinute), deleted: false);

        var page = await _sut.GetModifiedSinceAsync(CursorMills, 1000);

        page.Records.Should().ContainSingle(e => e.Type == type && e.IsValid == false);
    }

    [Theory]
    [InlineData("5e00000000000000000000d1", true)]
    [InlineData("5e00000000000000000000a1", false)]
    public async Task History_delivers_the_delete_of_a_moved_sgv_only_when_its_slot_sends_a_reading_under_another_id(
        string successorId, bool delivered)
    {
        const string id = "5e00000000000000000000a1";
        History(Sg(id), deleted: true, moved: true);
        History(Mg(id), deleted: false);
        Successor(Sg(successorId, writtenMinute: 0));

        var page = await _sut.GetModifiedSinceAsync(CursorMills, 1000);

        List<(string?, string, bool?)> sent = [(successorId, "sgv", true), (id, "mbg", true)];
        if (delivered)
            sent.Insert(0, (id, "sgv", false));
        page.Records.Select(e => (e.Id, e.Type, e.IsValid)).Should().Equal(
            sent, "a client applies them in order, so the reading of the id it is told to drop comes last");
    }

    [Fact]
    public async Task A_reading_in_another_time_slot_delivers_no_delete_of_a_moved_sgv()
    {
        History(Sg("5e00000000000000000000a1"), deleted: true, moved: true);
        var later = Sg("5e00000000000000000000d1", writtenMinute: 0);
        later.Timestamp = later.Timestamp.AddMinutes(30);
        Successor(later);

        (await _sut.GetModifiedSinceAsync(CursorMills, 1000)).Records.Should().BeEmpty();
    }

    private void Successor(SensorGlucose reading) =>
        _sg.Setup(r => r.GetForEntriesAsync(
                It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync([reading]);

    private void History(IV4Record record, bool deleted, bool moved = false)
    {
        switch (record)
        {
            case SensorGlucose sg:
                _sg.Setup(r => r.GetCanonicalModifiedSinceAsync(CursorMills, It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new HistoryRecord<SensorGlucose>(sg, deleted) { Moved = moved }]);
                break;
            case MeterGlucose mg:
                _mg.Setup(r => r.GetModifiedSinceAsync(CursorMills, It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new HistoryRecord<MeterGlucose>(mg, deleted) { Moved = moved }]);
                break;
            case Calibration cal:
                _cal.Setup(r => r.GetModifiedSinceAsync(CursorMills, It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new HistoryRecord<Calibration>(cal, deleted) { Moved = moved }]);
                break;
        }
    }
}
