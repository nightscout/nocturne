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
/// reading to its new type's table under the id and correlation it was stored with, and the system
/// retires the row it moved from. The 24-hex prefix of a uuid legacy id names that reading too.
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
    public async Task An_edit_that_changes_the_type_moves_the_reading_and_the_system_retires_its_old_row()
    {
        var stored = new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id, CorrelationId = Guid.CreateVersion7() };
        Serves(_sg, stored);

        await _decomposer.DecomposeAsync(Mbg(Id), WriteOrigin.Live);

        _mgWritten.Should().ContainSingle().Which.Should().Match<MeterGlucose>(
            m => m.LegacyId == Id && m.CorrelationId == stored.CorrelationId);
        Retired<ISensorGlucoseRepository, SensorGlucose>(_sg, [Id], []);
        RetiresNothing<IMeterGlucoseRepository, MeterGlucose>(_mg);
        RetiresNothing<ICalibrationRepository, Calibration>(_cal);
        _calls.Should().Equal(["retire sgv as system", "write mbg"], "a client told of the write must not be told of a delete after it");
        _audit.IsSystem.Should().BeFalse("the edit itself is the person's");
    }

    [Fact]
    public async Task An_edit_that_keeps_the_type_retires_nothing()
    {
        Serves(_sg, new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id });

        await _decomposer.DecomposeAsync(Sgv(Id), WriteOrigin.Live);

        _sgWritten.Should().ContainSingle().Which.LegacyId.Should().Be(Id);
        RetiresNothing<ISensorGlucoseRepository, SensorGlucose>(_sg);
        RetiresNothing<IMeterGlucoseRepository, MeterGlucose>(_mg);
        RetiresNothing<ICalibrationRepository, Calibration>(_cal);
        _sg.Verify(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_move_onto_an_id_a_person_deleted_in_the_new_type_retires_nothing()
    {
        Serves(_sg, new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id });
        _mg.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { Id }, new HashSet<string> { Id }));

        await _decomposer.DecomposeAsync(Mbg(Id), WriteOrigin.Live);

        RetiresNothing<ISensorGlucoseRepository, SensorGlucose>(_sg);
    }

    [Fact]
    public async Task A_move_onto_an_id_live_in_the_new_type_retires_the_old_row()
    {
        Serves(_sg, new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id });
        _mg.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { Id }, new HashSet<string>()));

        await _decomposer.DecomposeAsync(Mbg(Id), WriteOrigin.Live);

        Retired<ISensorGlucoseRepository, SensorGlucose>(_sg, [Id], []);
    }

    [Fact]
    public async Task A_move_of_a_reading_a_person_deleted_meanwhile_retires_and_writes_nothing()
    {
        Serves(_sg, new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id });
        _sg.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { Id }, new HashSet<string> { Id }));

        var result = await _decomposer.DecomposeAsync(Mbg(Id), WriteOrigin.Live);

        RetiresNothing<ISensorGlucoseRepository, SensorGlucose>(_sg);
        _mgWritten.Should().BeEmpty();
        result.SkippedDeleted.Should().Be(1);
    }

    [Fact]
    public async Task A_move_onto_a_reading_of_the_new_type_carries_the_moved_readings_correlation()
    {
        var own = new MeterGlucose { Id = Guid.CreateVersion7(), CorrelationId = Guid.CreateVersion7() };
        var served = MongoObjectId.FromGuid(own.Id);
        var moved = new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = served, CorrelationId = Guid.CreateVersion7() };
        Serves(_mg, own);
        Serves(_sg, moved);
        _mg.Setup(r => r.UpdateAsync(own.Id, It.IsAny<MeterGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, MeterGlucose model, WriteOrigin _, CancellationToken _) => model);

        await _decomposer.DecomposeAsync(Mbg(served), WriteOrigin.Live);

        _mg.Verify(
            r => r.UpdateAsync(own.Id, It.Is<MeterGlucose>(m => m.CorrelationId == moved.CorrelationId), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
        Retired<ISensorGlucoseRepository, SensorGlucose>(_sg, [served], []);
    }

    [Fact]
    public async Task A_move_onto_a_reading_of_the_new_type_whose_old_reading_a_person_deleted_meanwhile_updates_nothing()
    {
        var own = new MeterGlucose { Id = Guid.CreateVersion7(), CorrelationId = Guid.CreateVersion7() };
        var served = MongoObjectId.FromGuid(own.Id);
        Serves(_mg, own);
        Serves(_sg, new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = served, CorrelationId = Guid.CreateVersion7() });
        _sg.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { served }, new HashSet<string> { served }));

        var result = await _decomposer.DecomposeAsync(Mbg(served), WriteOrigin.Live);

        _mg.Verify(
            r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<MeterGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Never);
        RetiresNothing<ISensorGlucoseRepository, SensorGlucose>(_sg);
        result.SkippedDeleted.Should().Be(1);
    }

    [Fact]
    public async Task A_move_by_the_served_id_of_a_reading_with_no_legacy_id_retires_that_row()
    {
        var stored = new SensorGlucose { Id = Guid.CreateVersion7(), CorrelationId = Guid.CreateVersion7() };
        var served = MongoObjectId.FromGuid(stored.Id);
        Serves(_cal, new Calibration { Id = Guid.CreateVersion7(), LegacyId = "other" });
        Serves(_sg, stored);

        await _decomposer.DecomposeAsync(Mbg(served), WriteOrigin.Live);

        _mgWritten.Should().ContainSingle().Which.Should().Match<MeterGlucose>(
            m => m.LegacyId == served && m.CorrelationId == stored.CorrelationId);
        Retired<ISensorGlucoseRepository, SensorGlucose>(_sg, [], [stored.Id]);
        RetiresNothing<ICalibrationRepository, Calibration>(_cal);
    }

    [Fact]
    public async Task A_move_by_the_served_id_of_a_uuid_legacy_id_keeps_that_id()
    {
        var uuid = Guid.NewGuid();
        var stored = new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = uuid.ToString() };
        Serves(_sg, stored);

        await _decomposer.DecomposeAsync(Mbg(MongoObjectId.FromGuid(uuid)), WriteOrigin.Live);

        _mgWritten.Should().ContainSingle().Which.LegacyId.Should().Be(uuid.ToString());
        Retired<ISensorGlucoseRepository, SensorGlucose>(_sg, [uuid.ToString()], []);
    }

    [Fact]
    public async Task An_edit_by_the_served_id_of_a_uuid_legacy_id_updates_that_reading()
    {
        var uuid = Guid.NewGuid();
        var stored = new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = uuid.ToString(), CorrelationId = Guid.CreateVersion7() };
        Serves(_sg, stored);

        await _decomposer.DecomposeAsync(Sgv(MongoObjectId.FromGuid(uuid)), WriteOrigin.Live);

        _sgWritten.Should().ContainSingle().Which.Should().Match<SensorGlucose>(
            m => m.LegacyId == uuid.ToString() && m.CorrelationId == stored.CorrelationId);
        RetiresNothing<ISensorGlucoseRepository, SensorGlucose>(_sg);
    }

    [Fact]
    public async Task An_edit_by_a_served_id_two_uuid_legacy_ids_share_names_the_first_row()
    {
        var uuid = Guid.NewGuid();
        var first = new SensorGlucose { Id = Guid.Parse("00000000-0000-7000-8000-000000000001"), LegacyId = uuid.ToString("N") };
        var second = new SensorGlucose { Id = Guid.Parse("00000000-0000-7000-8000-000000000002"), LegacyId = uuid.ToString() };
        Serves(_sg, second, first);

        await _decomposer.DecomposeAsync(Sgv(MongoObjectId.FromGuid(uuid)), WriteOrigin.Live);

        _sgWritten.Should().ContainSingle().Which.LegacyId.Should().Be(first.LegacyId);
    }

    [Fact]
    public async Task An_edit_by_a_served_id_names_the_reading_whose_own_id_it_prefixes_before_a_uuid_legacy_id()
    {
        var uuid = Guid.CreateVersion7();
        var own = new SensorGlucose { Id = uuid };
        var keyed = new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = uuid.ToString() };
        Serves(_sg, keyed, own);
        _sg.Setup(r => r.UpdateAsync(own.Id, It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, SensorGlucose model, WriteOrigin _, CancellationToken _) => model);

        await _decomposer.DecomposeAsync(Sgv(MongoObjectId.FromGuid(uuid)), WriteOrigin.Live);

        _sgWritten.Should().BeEmpty();
        _sg.Verify(r => r.UpdateAsync(own.Id, It.IsAny<SensorGlucose>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_move_by_a_free_text_id_retires_the_row_stored_under_it()
    {
        _sg.Setup(r => r.GetByLegacyIdsAsync(It.Is<IEnumerable<string>>(ids => ids.SequenceEqual(new[] { "free-text" })), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = "free-text" }]);

        await _decomposer.DecomposeAsync(Mbg("free-text"), WriteOrigin.Live);

        _mgWritten.Should().ContainSingle().Which.LegacyId.Should().Be("free-text");
        Retired<ISensorGlucoseRepository, SensorGlucose>(_sg, ["free-text"], []);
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

    private void StoredAs(string type)
    {
        switch (type)
        {
            case "sgv": Serves(_sg, new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id }); break;
            case "mbg": Serves(_mg, new MeterGlucose { Id = Guid.CreateVersion7(), LegacyId = Id }); break;
            default: Serves(_cal, new Calibration { Id = Guid.CreateVersion7(), LegacyId = Id }); break;
        }
    }

    private void RetiredOnlyIn(string type)
    {
        if (type == "sgv") Retired<ISensorGlucoseRepository, SensorGlucose>(_sg, [Id], []); else RetiresNothing<ISensorGlucoseRepository, SensorGlucose>(_sg);
        if (type == "mbg") Retired<IMeterGlucoseRepository, MeterGlucose>(_mg, [Id], []); else RetiresNothing<IMeterGlucoseRepository, MeterGlucose>(_mg);
        if (type == "cal") Retired<ICalibrationRepository, Calibration>(_cal, [Id], []); else RetiresNothing<ICalibrationRepository, Calibration>(_cal);
    }

    [Theory]
    [InlineData("sgv", "mbg")]
    [InlineData("mbg", "sgv")]
    [InlineData("cal", "sgv")]
    [InlineData("sgv", "cal")]
    [InlineData("cal", "mbg")]
    [InlineData("mbg", "cal")]
    public async Task An_invalid_edit_that_changes_the_type_deletes_the_reading_where_it_is_stored(string from, string to)
    {
        StoredAs(from);
        var entry = to switch { "sgv" => Sgv(Id), "mbg" => Mbg(Id), _ => Cal(Id) };
        entry.IsValid = false;

        var result = (InvalidatingDecomposition<Entry>)await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        RetiredOnlyIn(from);
        _sgWritten.Should().BeEmpty();
        _mgWritten.Should().BeEmpty();
        _calWritten.Should().BeEmpty();
        result.Invalidated.Should().ContainSingle().Which.Should().BeSameAs(entry);
        _sg.Verify(r => r.StoreDeletedAsync(It.IsAny<IReadOnlyCollection<SensorGlucose>>(), It.IsAny<CancellationToken>()), Times.Never);
        _mg.Verify(r => r.StoreDeletedAsync(It.IsAny<IReadOnlyCollection<MeterGlucose>>(), It.IsAny<CancellationToken>()), Times.Never);
        _cal.Verify(r => r.StoreDeletedAsync(It.IsAny<IReadOnlyCollection<Calibration>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_invalid_edit_of_a_reading_named_by_its_prefix_deletes_the_row_it_reaches()
    {
        var stored = new SensorGlucose { Id = Guid.CreateVersion7() };
        Serves(_sg, stored);
        var entry = Mbg(MongoObjectId.FromGuid(stored.Id));
        entry.IsValid = false;

        await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        Retired<ISensorGlucoseRepository, SensorGlucose>(_sg, [], [stored.Id]);
        _mgWritten.Should().BeEmpty();
    }

    [Fact]
    public async Task An_invalid_edit_of_an_id_no_table_holds_live_deletes_nothing()
    {
        _sg.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { Id }, new HashSet<string> { Id }));
        var entry = Mbg(Id);
        entry.IsValid = false;

        var result = (InvalidatingDecomposition<Entry>)await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        RetiresNothing<ISensorGlucoseRepository, SensorGlucose>(_sg);
        result.Invalidated.Should().BeEmpty();
    }

    [Fact]
    public async Task An_invalid_edit_of_a_reading_served_live_while_a_person_deletes_its_id_deletes_the_row_and_keeps_the_persons_delete()
    {
        StoredAs("sgv");
        _sg.Setup(r => r.GetHeldLegacyIdsAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HeldLegacyIds(new HashSet<string> { Id }, new HashSet<string> { Id }));
        var entry = Mbg(Id);
        entry.IsValid = false;

        var result = (InvalidatingDecomposition<Entry>)await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        RetiredOnlyIn("sgv");
        _sg.Verify(r => r.StoreDeletedAsync(It.IsAny<IReadOnlyCollection<SensorGlucose>>(), It.IsAny<CancellationToken>()), Times.Never);
        _mgWritten.Should().BeEmpty();
        result.Invalidated.Should().ContainSingle().Which.Should().BeSameAs(entry);
    }

    [Theory]
    [InlineData("cal")]
    [InlineData("sgv")]
    [InlineData("mbg")]
    public async Task An_invalid_edit_deletes_the_reading_in_every_other_table_that_holds_its_id_and_names_the_edit_once(string type)
    {
        var others = new[] { "sgv", "mbg", "cal" }.Where(t => t != type).ToArray();
        foreach (var other in others)
            StoredAs(other);
        var entry = type switch { "sgv" => Sgv(Id), "mbg" => Mbg(Id), _ => Cal(Id) };
        entry.IsValid = false;

        var result = (InvalidatingDecomposition<Entry>)await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        foreach (var table in new[] { "sgv", "mbg", "cal" })
        {
            var retires = others.Contains(table);
            switch (table)
            {
                case "sgv" when retires: Retired<ISensorGlucoseRepository, SensorGlucose>(_sg, [Id], []); break;
                case "sgv": RetiresNothing<ISensorGlucoseRepository, SensorGlucose>(_sg); break;
                case "mbg" when retires: Retired<IMeterGlucoseRepository, MeterGlucose>(_mg, [Id], []); break;
                case "mbg": RetiresNothing<IMeterGlucoseRepository, MeterGlucose>(_mg); break;
                case "cal" when retires: Retired<ICalibrationRepository, Calibration>(_cal, [Id], []); break;
                default: RetiresNothing<ICalibrationRepository, Calibration>(_cal); break;
            }
        }
        result.Invalidated.Should().ContainSingle().Which.Should().BeSameAs(entry);
        _sgWritten.Should().BeEmpty();
        _mgWritten.Should().BeEmpty();
        _calWritten.Should().BeEmpty();
    }

    [Fact]
    public async Task A_same_type_invalid_edit_deletes_the_row_of_its_own_table_and_the_one_of_another_table()
    {
        StoredAs("sgv");
        StoredAs("mbg");
        _sg.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SensorGlucose { Id = Guid.CreateVersion7(), LegacyId = Id }]);
        var entry = Sgv(Id);
        entry.IsValid = false;

        var result = (InvalidatingDecomposition<Entry>)await _decomposer.DecomposeAsync(entry, WriteOrigin.Live);

        Retired<ISensorGlucoseRepository, SensorGlucose>(_sg, [Id], []);
        Retired<IMeterGlucoseRepository, MeterGlucose>(_mg, [Id], []);
        result.Invalidated.Should().ContainSingle().Which.Should().BeSameAs(entry);
    }

    [Fact]
    public async Task An_invalid_upload_of_another_type_under_a_stored_id_deletes_nothing()
    {
        StoredAs("sgv");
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
        RetiredOnlyIn(type);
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
