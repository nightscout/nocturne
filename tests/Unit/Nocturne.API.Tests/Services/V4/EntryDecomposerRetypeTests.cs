using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.V4;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Logging;
using Xunit;

namespace Nocturne.API.Tests.Services.V4;

/// <summary>
/// An edit names one reading whatever the type it is stored as. An edit that changes the type moves the
/// reading to its new type's table under the id and correlation it was stored with, from the row it was
/// stored in. The 24-hex prefix of a uuid legacy id names that reading too.
/// </summary>
[Trait("Category", "Unit")]
public class EntryDecomposerRetypeTests
{
    private const long At = 1_780_000_000_000;
    private const string Id = "5e00000000000000000000a1";

    private readonly Mock<ISensorGlucoseRepository> _sg = new();
    private readonly Mock<IMeterGlucoseRepository> _mg = new();
    private readonly Mock<ICalibrationRepository> _cal = new();
    private readonly AuditContext _audit = new() { SubjectId = Guid.NewGuid(), AuthType = "Session", SubjectName = "editor" };
    private readonly List<string> _calls = [];
    private readonly List<(string Type, Guid Id)> _movedFrom = [];
    private readonly List<SensorGlucose> _sgWritten;
    private readonly List<MeterGlucose> _mgWritten;
    private readonly List<Calibration> _calWritten;
    private readonly EntryDecomposer _decomposer;

    public EntryDecomposerRetypeTests()
    {
        _sgWritten = Writes<ISensorGlucoseRepository, SensorGlucose>(_sg, "sgv");
        _mgWritten = Writes<IMeterGlucoseRepository, MeterGlucose>(_mg, "mbg");
        _calWritten = Writes<ICalibrationRepository, Calibration>(_cal, "cal");
        _decomposer = EntryDecomposerDoubles.Build(_sg.Object, _mg.Object, _cal.Object, audit: _audit);
    }

    private List<T> Writes<TRepository, T>(Mock<TRepository> repository, string type)
        where TRepository : class, ILegacyKeyedRepository<T>
        where T : class, IV4Record
    {
        var written = new List<T>();
        repository
            .Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        repository
            .Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        repository
            .Setup(r => r.BulkUpsertAsync(It.IsAny<IEnumerable<T>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<T> records, WriteOrigin _, CancellationToken _) =>
            {
                _calls.Add($"write {type}");
                written.AddRange(records);
            })
            .ReturnsAsync((IEnumerable<T> records, WriteOrigin _, CancellationToken _) => [.. records]);
        var movable = repository.As<IMovableRecordRepository<T>>();
        movable.Setup(r => r.Retirement(It.IsAny<Guid>())).Returns((Guid id) => new Retirement(type, id));
        movable
            .Setup(r => r.MoveHereAsync(
                It.IsAny<T>(), It.IsAny<IReadOnlyList<IRecordRetirement>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback((T record, IReadOnlyList<IRecordRetirement> from, WriteOrigin _, CancellationToken _) =>
            {
                _calls.Add($"move to {type}{(_audit.IsSystem ? " as system" : "")}");
                _movedFrom.AddRange(from.Cast<Retirement>().Select(r => (r.Type, r.Id)));
                written.Add(record);
            })
            .ReturnsAsync((T record, IReadOnlyList<IRecordRetirement> _, WriteOrigin _, CancellationToken _) => new BulkWrite<T>([record], 0));
        repository
            .Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HeldLegacyIds.None);
        repository
            .Setup(r => r.GetDeletedLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>());
        repository
            .Setup(r => r.InvalidateAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add($"retire {type}{(_audit.IsSystem ? " as system" : "")}"))
            .ReturnsAsync(1);
        return written;
    }

    private sealed record Retirement(string Type, Guid Id) : IRecordRetirement;

    private static void Serves<TRepository, T>(Mock<TRepository> repository, params T[] rows)
        where TRepository : class, ILegacyKeyedRepository<T>
        where T : class, IV4Record =>
        repository
            .Setup(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(rows);

    private static void Retired<TRepository, T>(Mock<TRepository> repository, string[] legacyIds, Guid[] ids)
        where TRepository : class, ILegacyKeyedRepository<T>
        where T : class, IV4Record =>
        repository.Verify(
            r => r.InvalidateAsync(
                It.Is<IReadOnlyCollection<string>>(l => l.SequenceEqual(legacyIds)),
                It.Is<IReadOnlyCollection<Guid>>(i => i.SequenceEqual(ids)),
                WriteOrigin.Live, It.IsAny<CancellationToken>()),
            Times.Once);

    private static void RetiresNothing<TRepository, T>(Mock<TRepository> repository)
        where TRepository : class, ILegacyKeyedRepository<T>
        where T : class, IV4Record =>
        repository.Verify(
            r => r.InvalidateAsync(
                It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);

    private static Entry Mbg(string id) => new() { Id = id, Type = "mbg", Mills = At, Mbg = 140 };

    private static Entry Sgv(string id) => new() { Id = id, Type = "sgv", Mills = At, Sgv = 140 };

    [Fact]
    public async Task An_edit_that_changes_the_type_moves_the_reading_from_its_old_row_in_one_write()
    {
        var stored = new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id, CorrelationId = Guid.CreateVersion7() };

        var result = await _decomposer.EditAsync(Mbg(Id), stored, WriteOrigin.Live);

        _mgWritten.Should().ContainSingle().Which.Should().Match<MeterGlucose>(
            m => m.LegacyId == Id && m.CorrelationId == stored.CorrelationId);
        _movedFrom.Should().Equal(("sgv", stored.Id));
        _calls.Should().Equal(["move to mbg"], "one call holds both halves, and the edit is the person's");
        result.CreatedRecords.Should().Equal(_mgWritten);
    }

    [Fact]
    public async Task An_edit_that_keeps_the_type_retires_nothing()
    {
        var stored = new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id, CorrelationId = Guid.CreateVersion7() };

        await _decomposer.EditAsync(Sgv(Id), stored, WriteOrigin.Live);

        _sgWritten.Should().ContainSingle().Which.Should().Match<SensorGlucose>(
            m => m.LegacyId == Id && m.CorrelationId == stored.CorrelationId);
        _calls.Should().Equal("write sgv");
    }

    [Fact]
    public async Task A_move_that_stored_nothing_is_counted_as_deleted()
    {
        _mg.As<IMovableRecordRepository<MeterGlucose>>()
            .Setup(r => r.MoveHereAsync(
                It.IsAny<MeterGlucose>(), It.IsAny<IReadOnlyList<IRecordRetirement>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BulkWrite<MeterGlucose>([], skippedDeleted: 1));

        var result = await _decomposer.EditAsync(
            Mbg(Id), new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id }, WriteOrigin.Live);

        result.SkippedDeleted.Should().Be(1);
        result.StoredRecords.Should().BeEmpty();
        _calls.Should().BeEmpty("the reading is written by the move alone");
    }

    [Fact]
    public async Task A_move_of_a_reading_with_no_legacy_id_keeps_the_id_it_is_served_by()
    {
        var stored = new SensorGlucose { Id = Guid.CreateVersion7(), CorrelationId = Guid.CreateVersion7() };

        await _decomposer.EditAsync(Mbg(stored.Id.ToString()), stored, WriteOrigin.Live);

        _mgWritten.Should().ContainSingle().Which.Should().Match<MeterGlucose>(
            m => m.LegacyId == MongoObjectId.FromGuid(stored.Id) && m.CorrelationId == stored.CorrelationId);
        _movedFrom.Should().Equal(("sgv", stored.Id));
    }

    [Theory]
    [InlineData("mbg")]
    [InlineData("cal")]
    public async Task A_move_of_a_reading_with_no_legacy_id_does_not_take_the_id_a_reading_of_any_type_holds(string holder)
    {
        var stored = new SensorGlucose { Id = Guid.CreateVersion7() };
        var held = new HeldLegacyIds(new HashSet<string> { MongoObjectId.FromGuid(stored.Id) }, new HashSet<string>());
        if (holder == "mbg")
            _mg.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(held);
        else
            _cal.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(held);

        await _decomposer.EditAsync(Mbg(stored.Id.ToString()), stored, WriteOrigin.Live);

        _mgWritten.Should().ContainSingle().Which.LegacyId.Should().Be(stored.Id.ToString());
    }

    [Fact]
    public async Task A_move_whose_every_id_another_reading_holds_takes_a_new_one()
    {
        var stored = new SensorGlucose { Id = Guid.CreateVersion7() };
        string[] forms = [MongoObjectId.FromGuid(stored.Id), stored.Id.ToString()];
        _mg.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(forms.ToHashSet(), new HashSet<string>()));

        await _decomposer.EditAsync(Mbg(stored.Id.ToString()), stored, WriteOrigin.Live);

        var written = _mgWritten.Should().ContainSingle().Subject.LegacyId;
        MongoObjectId.IsObjectId(written).Should().BeTrue();
        forms.Should().NotContain(written);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(5, false)]
    public async Task A_move_takes_the_place_of_its_own_copy_and_of_no_other_reading(int minutesApart, bool keepsItsId)
    {
        var at = new DateTime(2026, 11, 2, 8, 0, 0, DateTimeKind.Utc);
        var stored = new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id, Timestamp = at };
        _mg.Setup(r => r.GetByLegacyIdAsync(Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MeterGlucose { Id = Guid.CreateVersion7(), LegacyId = Id, Timestamp = at.AddMinutes(minutesApart) });

        await _decomposer.EditAsync(Mbg(Id), stored, WriteOrigin.Live);

        _mgWritten.Should().ContainSingle().Which.LegacyId.Should().Be(keepsItsId ? Id : MongoObjectId.FromGuid(stored.Id));
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("mbg")]
    public async Task An_edit_writes_under_the_legacy_id_of_the_reading_whatever_id_named_it(string type)
    {
        var uuid = Guid.NewGuid();
        var stored = new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = uuid.ToString() };
        var named = MongoObjectId.FromGuid(uuid);

        await _decomposer.EditAsync(type == "sgv" ? Sgv(named) : Mbg(named), stored, WriteOrigin.Live);

        _sgWritten.Select(r => r.LegacyId).Concat(_mgWritten.Select(r => r.LegacyId)).Should().Equal(uuid.ToString());
        _movedFrom.Should().Equal(type == "sgv" ? [] : [("sgv", stored.Id)]);
    }

    [Fact]
    public async Task An_edit_of_a_reading_with_no_legacy_id_is_written_onto_its_row()
    {
        var stored = new SensorGlucose { Id = Guid.CreateVersion7(), PatientDeviceId = Guid.CreateVersion7(), CorrelationId = Guid.CreateVersion7() };
        SensorGlucose? written = null;
        _sg.Setup(r => r.UpdateAsync(stored.Id, It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, SensorGlucose model, WriteOrigin _, CancellationToken _) => written = model);

        await _decomposer.EditAsync(Sgv(stored.Id.ToString()), stored, WriteOrigin.Live);

        written.Should().Match<SensorGlucose>(
            m => m.LegacyId == null && m.CorrelationId == stored.CorrelationId && m.PatientDeviceId == stored.PatientDeviceId);
        _calls.Should().BeEmpty("another reading may hold the id that named this one");
    }

    [Fact]
    public async Task An_upload_of_another_type_under_a_stored_id_retires_nothing()
    {
        Serves(_sg, new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id });
        _sg.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id }]);

        await _decomposer.DecomposeBatchAsync([Mbg(Id)], WriteOrigin.Live);

        RetiresNothing<ISensorGlucoseRepository, SensorGlucose>(_sg);
        _sg.Verify(r => r.GetByServedIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_calibration_upload_that_echoes_a_stored_calibration_is_skipped()
    {
        var stored = new Calibration { Id = Guid.CreateVersion7(), DataSource = "xdrip" };
        Serves(_cal, stored);

        await _decomposer.DecomposeBatchAsync(
            [new Entry { Id = MongoObjectId.FromGuid(stored.Id), Type = "cal", Mills = At, Slope = 850, Intercept = 30000, Scale = 1 }],
            WriteOrigin.Live);

        _calWritten.Should().BeEmpty();
    }

    [Fact]
    public async Task An_entry_of_a_type_no_table_stores_is_skipped_and_named_in_the_warning()
    {
        var logger = new Mock<ILogger<EntryDecomposer>>();
        var decomposer = EntryDecomposerDoubles.Build(_sg.Object, _mg.Object, _cal.Object, audit: _audit, logger: logger.Object);

        var result = await decomposer.DecomposeBatchAsync([new Entry { Id = Id, Type = "weird", Mills = At }], WriteOrigin.Live);

        result.SkippedUnsupported.Should().Be(1);
        logger.Verify(
            l => l.Log(
                LogLevel.Warning, It.IsAny<EventId>(), It.Is<It.IsAnyType>((v, _) => LoggedState.Text(v).Contains("weird")),
                It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    private static Entry Cal(string id) => new() { Id = id, Type = "cal", Mills = At, Slope = 850, Intercept = 30000, Scale = 1 };

    private static IV4Record Stored(string type, string? legacyId) => type switch
    {
        "sgv" => new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = legacyId },
        "mbg" => new MeterGlucose { Id = Guid.CreateVersion7(), LegacyId = legacyId },
        _ => new Calibration { Id = Guid.CreateVersion7(), LegacyId = legacyId },
    };

    private void RetiredOnlyIn(string type, string[] legacyIds, Guid[] ids)
    {
        if (type == "sgv") Retired<ISensorGlucoseRepository, SensorGlucose>(_sg, legacyIds, ids); else RetiresNothing<ISensorGlucoseRepository, SensorGlucose>(_sg);
        if (type == "mbg") Retired<IMeterGlucoseRepository, MeterGlucose>(_mg, legacyIds, ids); else RetiresNothing<IMeterGlucoseRepository, MeterGlucose>(_mg);
        if (type == "cal") Retired<ICalibrationRepository, Calibration>(_cal, legacyIds, ids); else RetiresNothing<ICalibrationRepository, Calibration>(_cal);
    }

    public static TheoryData<string, string> StoredAndEditedTypes()
    {
        string[] types = ["sgv", "mbg", "cal"];
        var data = new TheoryData<string, string>();
        foreach (var from in types)
        {
            foreach (var to in types)
                data.Add(from, to);
        }

        return data;
    }

    /// <summary>As a delete by the id does, it reaches every row that shares the reading's legacy id.</summary>
    [Theory]
    [MemberData(nameof(StoredAndEditedTypes))]
    public async Task An_invalid_edit_deletes_every_row_under_the_readings_legacy_id_and_names_the_edit_once(string from, string to)
    {
        var entry = to switch { "sgv" => Sgv("another"), "mbg" => Mbg("another"), _ => Cal("another") };
        entry.IsValid = false;

        var result = (InvalidatingDecomposition<Entry>)await _decomposer.EditAsync(entry, Stored(from, Id), WriteOrigin.Live);

        Retired<ISensorGlucoseRepository, SensorGlucose>(_sg, [Id], []);
        Retired<IMeterGlucoseRepository, MeterGlucose>(_mg, [Id], []);
        Retired<ICalibrationRepository, Calibration>(_cal, [Id], []);
        WritesNothing();
        result.Invalidated.Should().ContainSingle().Which.Should().BeSameAs(entry);
    }

    [Theory]
    [MemberData(nameof(StoredAndEditedTypes))]
    public async Task An_invalid_edit_of_a_reading_with_no_legacy_id_deletes_its_row_alone(string from, string to)
    {
        var stored = Stored(from, null);
        var named = MongoObjectId.FromGuid(stored.Id);
        var entry = to switch { "sgv" => Sgv(named), "mbg" => Mbg(named), _ => Cal(named) };
        entry.IsValid = false;

        var result = (InvalidatingDecomposition<Entry>)await _decomposer.EditAsync(entry, stored, WriteOrigin.Live);

        RetiredOnlyIn(from, [], [stored.Id]);
        WritesNothing();
        result.Invalidated.Should().ContainSingle().Which.Should().BeSameAs(entry);
    }

    private void WritesNothing()
    {
        _sgWritten.Should().BeEmpty();
        _mgWritten.Should().BeEmpty();
        _calWritten.Should().BeEmpty();
        _sg.Verify(r => r.StoreDeletedAsync(It.IsAny<IReadOnlyCollection<SensorGlucose>>(), It.IsAny<CancellationToken>()), Times.Never);
        _mg.Verify(r => r.StoreDeletedAsync(It.IsAny<IReadOnlyCollection<MeterGlucose>>(), It.IsAny<CancellationToken>()), Times.Never);
        _cal.Verify(r => r.StoreDeletedAsync(It.IsAny<IReadOnlyCollection<Calibration>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_invalid_upload_of_another_type_under_a_stored_id_deletes_nothing()
    {
        Serves(_sg, new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id });
        var entry = Mbg(Id);
        entry.IsValid = false;

        await _decomposer.DecomposeBatchAsync([entry], WriteOrigin.Live);

        RetiresNothing<ISensorGlucoseRepository, SensorGlucose>(_sg);
    }

    [Theory]
    [InlineData("sgv")]
    [InlineData("mbg")]
    [InlineData("cal")]
    public async Task An_earlier_version_of_an_id_takes_the_validity_of_the_last_so_none_writes(string type)
    {
        switch (type)
        {
            case "sgv": _sg.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id }]); break;
            case "mbg": _mg.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([new MeterGlucose { Id = Guid.CreateVersion7(), LegacyId = Id }]); break;
            default: _cal.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync([new Calibration { Id = Guid.CreateVersion7(), LegacyId = Id }]); break;
        }
        Entry Version(bool valid)
        {
            var entry = type switch { "sgv" => Sgv(Id), "mbg" => Mbg(Id), _ => Cal(Id) };
            entry.IsValid = valid;
            return entry;
        }

        await _decomposer.DecomposeBatchAsync([Version(true), Version(false)], WriteOrigin.Live);

        _sgWritten.Should().BeEmpty();
        _mgWritten.Should().BeEmpty();
        _calWritten.Should().BeEmpty();
        RetiredOnlyIn(type, [Id], []);
    }

    [Fact]
    public async Task An_invalid_upload_beside_an_upload_of_another_type_under_a_stored_id_deletes_nothing()
    {
        const string shaped = "5e0000000000" + "4000" + "a" + "0000001";
        Serves(_sg, new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = shaped });
        var invalid = Mbg(shaped);
        invalid.IsValid = false;

        await _decomposer.DecomposeBatchAsync([Sgv(shaped), invalid], WriteOrigin.Live);

        RetiresNothing<ISensorGlucoseRepository, SensorGlucose>(_sg);
    }

    [Fact]
    public async Task An_upload_under_a_free_text_id_reads_no_row_by_it()
    {
        await _decomposer.DecomposeBatchAsync([Mbg("free-text")], WriteOrigin.Live);

        _sg.Verify(
            r => r.GetByLegacyIdsAsync(
                It.Is<IEnumerable<string>>(ids => ids.Contains("free-text")), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
