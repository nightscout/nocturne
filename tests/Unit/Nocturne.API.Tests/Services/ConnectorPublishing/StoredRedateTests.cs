using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

public class StoredRedateTests
{
    private static readonly DateTime Noon = new(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);

    private static BolusCalculation Calculation(DateTime at, int offset) =>
        new() { Timestamp = at, UtcOffset = offset, CarbInput = 20, LegacyId = "tandem_boluscalc_7_50" };

    [Fact]
    public void A_record_takes_the_time_and_offset_its_source_now_reads_and_keeps_everything_else()
    {
        var stored = Calculation(Noon, -300);
        var mapped = Calculation(Noon.AddHours(-1), -240);
        mapped.CarbInput = 40;

        StoredRedate.Record(stored, mapped).Should().BeTrue();

        stored.Should().Match<BolusCalculation>(c => c.Timestamp == Noon.AddHours(-1) && c.UtcOffset == -240 && c.CarbInput == 20);
    }

    [Theory]
    [InlineData(0, -300, false)]
    [InlineData(-60, -300, true)]
    [InlineData(0, -240, true)]
    public void A_record_moves_when_its_time_or_its_offset_differs(int minutes, int offset, bool moves)
    {
        var stored = Calculation(Noon, -300);

        StoredRedate.Record(stored, Calculation(Noon.AddMinutes(minutes), offset)).Should().Be(moves);

        (stored.Timestamp, stored.UtcOffset).Should().Be((Noon.AddMinutes(minutes), offset));
    }

    [Theory]
    [InlineData("Timestamp", 0)]
    [InlineData("Insulin", -60)]
    public void A_time_a_person_set_stays_the_offset_follows_the_source_and_a_second_run_moves_nothing(string edited, int minutes)
    {
        var stored = new Bolus { Timestamp = Noon, UtcOffset = -300, EditedFields = [edited] };
        var read = new Bolus { Timestamp = Noon.AddHours(-1), UtcOffset = -240 };

        StoredRedate.Record(stored, read).Should().BeTrue();
        StoredRedate.Record(stored, read).Should().BeFalse();

        (stored.Timestamp, stored.UtcOffset).Should().Be((Noon.AddMinutes(minutes), -240));
    }

    [Fact]
    public void A_snapshot_takes_the_time_offset_and_clock_its_source_now_reads()
    {
        var stored = new PumpSnapshot { LegacyId = "s", Timestamp = Noon, UtcOffset = -300, Clock = "old" };
        var read = new PumpSnapshot { LegacyId = "s", Timestamp = Noon.AddHours(-1), UtcOffset = -240, Clock = "new" };

        StoredRedate.Snapshot(stored, read).Should().BeTrue();

        (stored.Timestamp, stored.UtcOffset, stored.Clock).Should().Be((Noon.AddHours(-1), -240, "new"));
    }

    [Fact]
    public void A_snapshot_that_reads_as_stored_keeps_its_clock()
    {
        var stored = new PumpSnapshot { LegacyId = "s", Timestamp = Noon, UtcOffset = -300, Clock = "old" };
        var read = new PumpSnapshot { LegacyId = "s", Timestamp = Noon, UtcOffset = -300, Clock = "other" };

        StoredRedate.Snapshot(stored, read).Should().BeFalse();

        stored.Clock.Should().Be("old");
    }

    private static TempBasal Span(DateTime start, DateTime? end, int offset, TempBasalOrigin origin = TempBasalOrigin.Scheduled) =>
        new() { StartTimestamp = start, EndTimestamp = end, UtcOffset = offset, Origin = origin, Rate = 0.8, LegacyId = "tandem_basal_7_100" };

    [Fact]
    public void A_span_takes_the_start_end_offset_and_origin_its_source_now_reads()
    {
        var stored = Span(Noon, Noon.AddHours(1), -300);

        StoredRedate.Span(stored, Span(Noon.AddHours(-1), Noon.AddMinutes(30), -240, TempBasalOrigin.Algorithm), keepLength: false)
            .Should().BeTrue();

        stored.Should().Match<TempBasal>(b => b.StartTimestamp == Noon.AddHours(-1) && b.EndTimestamp == Noon.AddMinutes(30)
            && b.UtcOffset == -240 && b.Origin == TempBasalOrigin.Algorithm && b.Rate == 0.8);
    }

    [Theory]
    [InlineData(-300, 600, -300)]
    [InlineData(300, 600, 300)]
    public void A_span_told_to_keep_its_length_moves_its_end_with_its_start(int startMinutes, int storedLength, int movedBy)
    {
        var stored = Span(Noon, Noon.AddMinutes(storedLength), -300);

        StoredRedate.Span(stored, Span(Noon.AddMinutes(startMinutes), Noon.AddMinutes(1), -300), keepLength: true)
            .Should().BeTrue();

        (stored.StartTimestamp, stored.EndTimestamp).Should().Be(
            (Noon.AddMinutes(movedBy), Noon.AddMinutes(storedLength + movedBy)));
    }

    [Fact]
    public void A_span_told_to_keep_its_length_keeps_no_end_it_has_none_of_and_a_second_run_moves_nothing()
    {
        var stored = Span(Noon, null, -300);
        var read = Span(Noon.AddHours(-1), Noon.AddMinutes(1), -300);

        StoredRedate.Span(stored, read, keepLength: true).Should().BeTrue();
        StoredRedate.Span(stored, read, keepLength: true).Should().BeFalse();

        (stored.StartTimestamp, stored.EndTimestamp).Should().Be((Noon.AddHours(-1), (DateTime?)null));
    }

    [Fact]
    public void A_span_told_to_keep_its_length_that_moved_is_not_moved_by_a_second_run()
    {
        var stored = Span(Noon, Noon.AddHours(1), -300);
        var read = Span(Noon.AddHours(-1), Noon.AddMinutes(1), -300);

        StoredRedate.Span(stored, read, keepLength: true).Should().BeTrue();
        StoredRedate.Span(stored, read, keepLength: true).Should().BeFalse();

        stored.EndTimestamp.Should().Be(Noon);
    }

    [Theory]
    [InlineData(0, 60, -300, false, false)]
    [InlineData(-60, 60, -300, false, true)]
    [InlineData(0, 30, -300, false, true)]
    [InlineData(0, 30, -300, true, false)]
    [InlineData(-60, 30, -300, true, true)]
    [InlineData(0, 60, -240, false, true)]
    public void A_span_moves_when_its_start_its_end_or_its_offset_differs(int start, int end, int offset, bool keepLength, bool moves)
    {
        var stored = Span(Noon, Noon.AddHours(1), -300, TempBasalOrigin.Scheduled);

        StoredRedate.Span(stored, Span(Noon.AddMinutes(start), Noon.AddMinutes(end), offset, TempBasalOrigin.Algorithm), keepLength)
            .Should().Be(moves);

        stored.Origin.Should().Be(moves ? TempBasalOrigin.Algorithm : TempBasalOrigin.Scheduled);
    }

    /// <summary>The minutes the stored span ends and the record starts and ends after noon, where the stored one starts.</summary>
    [Theory]
    [InlineData(20, 0, 60, null, true)]
    [InlineData(90, 0, 60, null, true)]
    [InlineData(null, 0, 60, null, true)]
    [InlineData(60, 0, 60, null, false)]
    [InlineData(20, 0, null, null, false)]
    [InlineData(20, 5, 60, null, false)]
    [InlineData(20, 0, 60, "EndTimestamp", false)]
    [InlineData(20, 0, 60, "Rate", true)]
    public void A_span_takes_another_end_that_is_known_from_a_record_that_starts_with_it_unless_a_person_set_its_own(
        int? storedEnd, int start, int? end, string? edited, bool takes)
    {
        DateTime? After(int? minutes) => minutes is { } known ? Noon.AddMinutes(known) : null;
        var stored = Span(Noon, After(storedEnd), -300);
        stored.EditedFields = edited is null ? null : [edited];

        StoredRedate.End(stored, Span(Noon.AddMinutes(start), After(end), -240, TempBasalOrigin.Algorithm)).Should().Be(takes);

        (stored.StartTimestamp, stored.EndTimestamp, stored.UtcOffset, stored.Origin).Should().Be(
            (Noon, After(takes ? end : storedEnd), (int?)-300, TempBasalOrigin.Scheduled));
    }

    private static BolusCalculation Row(string legacyId, string source) =>
        new() { Id = Guid.CreateVersion7(), Timestamp = Noon, LegacyId = legacyId, DataSource = source };

    [Fact]
    public async Task The_read_finds_the_live_rows_of_the_source_only_a_chunk_of_ids_at_a_time()
    {
        var ids = Enumerable.Range(0, StoredRedate.LookupChunk + 1).Select(i => $"id-{i}").ToList();
        var repository = new Mock<ILegacyKeyedRepository<BolusCalculation>>();
        var asked = new List<int>();
        repository.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<string> chunk, CancellationToken _) =>
            {
                var list = chunk.ToList();
                asked.Add(list.Count);
                return list.Where(id => id is "id-0" or "id-1000")
                    .Select(id => Row(id, "tandem"))
                    .Append(Row("id-1", "another"))
                    .ToList();
            });

        var stored = await StoredRedate.ReadAsync(repository.Object, ids, "tandem", CancellationToken.None);

        asked.Should().Equal(StoredRedate.LookupChunk, 1);
        stored.Keys.Should().BeEquivalentTo(["id-0", "id-1000"]);
    }

    [Fact]
    public async Task The_write_updates_each_row_counts_a_deleted_one_skipped_and_prepares_them_first()
    {
        var rows = new List<BolusCalculation> { Row("a", "tandem"), Row("b", "tandem"), Row("c", "tandem") };
        var repository = new Mock<ILegacyKeyedRepository<BolusCalculation>>();
        var prepared = false;
        repository.Setup(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<BolusCalculation>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>()))
            .Returns((Guid id, BolusCalculation row, WriteOrigin _, CancellationToken _) =>
            {
                prepared.Should().BeTrue("the rows are prepared before any is written");
                return id == rows[1].Id ? throw new KeyNotFoundException() : Task.FromResult(row);
            });

        var write = await StoredRedate.WriteAsync(
            repository.Object, rows, (_, _) => { prepared = true; return Task.CompletedTask; }, CancellationToken.None, CancellationToken.None);

        write.Should().Be(new StoredWrite(Written: 2, Skipped: 1, Stopped: false));
        repository.Verify(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<BolusCalculation>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task A_write_told_to_stop_writes_no_further_row_and_says_so()
    {
        var rows = new List<BolusCalculation> { Row("a", "tandem"), Row("b", "tandem") };
        using var stop = new CancellationTokenSource();
        var repository = new Mock<ILegacyKeyedRepository<BolusCalculation>>();
        repository.Setup(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<BolusCalculation>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>()))
            .Returns((Guid _, BolusCalculation row, WriteOrigin _, CancellationToken _) =>
            {
                stop.Cancel();
                return Task.FromResult(row);
            });

        var write = await StoredRedate.WriteAsync(repository.Object, rows, null, stop.Token, CancellationToken.None);

        write.Should().Be(new StoredWrite(Written: 1, Skipped: 0, Stopped: true));
    }

    /// <summary>A run made again finds these rows moved, so what is to be sent of them is known only here.</summary>
    [Fact]
    public async Task A_write_that_fails_after_the_commit_of_a_row_names_it_among_the_changed()
    {
        var rows = new List<BolusCalculation> { Row("a", "tandem"), Row("b", "tandem"), Row("c", "tandem") };
        var repository = new Mock<ILegacyKeyedRepository<BolusCalculation>>();
        repository.Setup(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<BolusCalculation>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>()))
            .Returns((Guid id, BolusCalculation row, WriteOrigin _, CancellationToken _) =>
            {
                if (id == rows[0].Id)
                    return Task.FromResult(row);
                var failure = new KeyNotFoundException();
                CommittedWrite.Attach(failure, new BulkWrite<BolusCalculation>([row], 0) { Updated = [row] });
                return Task.FromException<BolusCalculation>(failure);
            });
        List<BolusCalculation> changed = [];

        var write = () => StoredRedate.WriteAsync(
            repository.Object, rows, null, CancellationToken.None, CancellationToken.None, changed);

        await write.Should().ThrowAsync<KeyNotFoundException>("the row is stored, and only what followed failed");
        changed.Should().Equal(rows[0], rows[1]);
    }

    [Fact]
    public async Task A_write_of_no_rows_prepares_nothing()
    {
        var prepared = false;

        var write = await StoredRedate.WriteAsync(
            Mock.Of<ILegacyKeyedRepository<BolusCalculation>>(), [], (_, _) => { prepared = true; return Task.CompletedTask; },
            CancellationToken.None, CancellationToken.None);

        prepared.Should().BeFalse();
        write.Should().Be(new StoredWrite(0, 0, Stopped: false));
    }
}
