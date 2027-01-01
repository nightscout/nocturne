using System.Data.Common;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Services.ProfileActivations;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

[Trait("Category", "Unit")]
public class TreatmentPublisherRedateTests
{
    private const string Source = "tconnectsync-connector";

    private static readonly DateTime Noon = new(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);

    private readonly Mock<IBolusCalculationRepository> _calculations = new();
    private readonly Mock<ITempBasalRepository> _tempBasals = new();
    private readonly Mock<IBasalRateResolver> _basalRates = new();
    private readonly List<(Guid Id, DateTime At)[]> _written = [];
    private readonly List<TempBasal> _writtenSpans = [];
    private readonly List<Guid[]> _sent = [];
    private Guid? _unchanged;
    private readonly TreatmentPublisher _publisher;

    public TreatmentPublisherRedateTests()
    {
        _basalRates.Setup(r => r.BuildResolverAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Func<long, double?>)(_ => 0.8));
        _calculations.Setup(r => r.BulkUpsertAsync(It.IsAny<IEnumerable<BolusCalculation>>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<BolusCalculation> rows, WriteOrigin _, CancellationToken _) =>
                _written.Add([.. rows.Select(row => (row.Id, row.Timestamp))]))
            .ReturnsAsync((IEnumerable<BolusCalculation> rows, WriteOrigin _, CancellationToken _) => Written(rows));
        _tempBasals.Setup(r => r.BulkUpsertAsync(It.IsAny<IEnumerable<TempBasal>>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<TempBasal> rows, WriteOrigin _, CancellationToken _) => _writtenSpans.AddRange(rows))
            .ReturnsAsync((IEnumerable<TempBasal> rows, WriteOrigin _, CancellationToken _) => Written(rows));
        _publisher = new TreatmentPublisher(
            new Mock<ITreatmentService>().RunsConnectorWrites(rows => _sent.Add([.. rows.Select(row => row.Id)])).Object,
            TestLegacyRepositories.Of(bolusCalculations: _calculations.Object, tempBasals: _tempBasals.Object),
            Mock.Of<IBasalInjectionRepository>(),
            Mock.Of<IPatientInsulinRepository>(),
            _basalRates.Object, new ScheduleConvention(),
            Mock.Of<IPatientDeviceStamper>(),
            TestAuditHorizon.NeverPurged(),
            new AuditContext(),
            new PublishSkipTally(),
            new SettableTenantAccessor(),
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<TreatmentPublisher>.Instance);
    }

    private BulkWrite<T> Written<T>(IEnumerable<T> rows) where T : IV4Record
    {
        List<T> written = [.. rows];
        return new BulkWrite<T>(written, 0) { Updated = [.. written.Where(row => row.Id != _unchanged)] };
    }

    private static BolusCalculation Calculation(string? legacyId, DateTime at, string source = Source) =>
        new() { Id = Guid.CreateVersion7(), LegacyId = legacyId, DataSource = source, Timestamp = at, UtcOffset = -300 };

    private void Stored(params BolusCalculation[] rows) =>
        _calculations.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<string> ids, CancellationToken _) => rows.Where(row => ids.Contains(row.LegacyId)).ToList());

    [Fact]
    public async Task Only_the_sources_stored_rows_that_moved_are_written_each_at_the_last_time_read_for_it()
    {
        var moved = Calculation("a", Noon);
        var unmoved = Calculation("b", Noon);
        var anotherSources = Calculation("c", Noon, source: "nightscout-connector");
        var twice = Calculation("e", Noon);
        Stored(moved, unmoved, anotherSources, twice);

        var redated = await _publisher.RedateBolusCalculationsAsync(
            [Calculation("a", Noon.AddHours(-1)), Calculation("b", Noon), Calculation("c", Noon.AddHours(-1)),
                Calculation(null, Noon.AddHours(-1)), Calculation("e", Noon.AddHours(-3)), Calculation("e", Noon.AddHours(-2))],
            Source);

        redated.Should().BeTrue();
        _calculations.Verify(r => r.GetByLegacyIdsAsync(
            It.Is<IEnumerable<string>>(ids => ids.Order().SequenceEqual(new[] { "a", "b", "c", "e" })), It.IsAny<CancellationToken>()), Times.Once);
        _written.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new[] { (moved.Id, Noon.AddHours(-1)), (twice.Id, Noon.AddHours(-2)) });
        anotherSources.Timestamp.Should().Be(Noon);
    }

    /// <summary>A row that holds what the source reads for it by the time it is written is not among them.</summary>
    [Fact]
    public async Task What_a_redate_changed_is_sent_upstream()
    {
        var (moved, unchanged) = (Calculation("a", Noon), Calculation("b", Noon));
        Stored(moved, unchanged);
        _unchanged = unchanged.Id;

        await _publisher.RedateBolusCalculationsAsync(
            [Calculation("a", Noon.AddHours(-1)), Calculation("b", Noon.AddHours(-1))], Source);

        _sent.Should().ContainSingle().Which.Should().Equal(moved.Id);
    }

    [Fact]
    public async Task What_a_write_committed_before_it_failed_is_sent_upstream()
    {
        var moved = Calculation("a", Noon);
        Stored(moved);
        _calculations.Setup(r => r.BulkUpsertAsync(It.IsAny<IEnumerable<BolusCalculation>>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<BolusCalculation> rows, WriteOrigin _, CancellationToken _) =>
            {
                var failure = new StoreDown();
                CommittedWrite.Attach(failure, Written(rows));
                return Task.FromException<BulkWrite<BolusCalculation>>(failure);
            });

        (await _publisher.RedateBolusCalculationsAsync([Calculation("a", Noon.AddHours(-1))], Source)).Should().BeFalse();

        _sent.Should().ContainSingle().Which.Should().Equal(moved.Id);
    }

    [Fact]
    public async Task What_a_batch_wrote_is_sent_upstream_when_a_later_one_fails()
    {
        var hours = Enumerable.Range(0, StoredRedate.WriteChunk + 1).ToList();
        Stored([.. hours.Select(hour => Calculation($"calculation-{hour}", Noon.AddHours(hour)))]);
        _calculations.Setup(r => r.BulkUpsertAsync(
                It.Is<IEnumerable<BolusCalculation>>(rows => rows.Count() == 1), WriteOrigin.Backfill, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StoreDown());

        var redated = await _publisher.RedateBolusCalculationsAsync(
            hours.Select(hour => Calculation($"calculation-{hour}", Noon.AddHours(hour - 1))), Source);

        redated.Should().BeFalse();
        _sent.Should().ContainSingle().Which.Should().HaveCount(StoredRedate.WriteChunk);
    }

    [Fact]
    public async Task Moved_rows_are_written_in_batches_newest_first()
    {
        var hours = Enumerable.Range(0, StoredRedate.WriteChunk + 1).ToList();
        Stored([.. hours.Select(hour => Calculation($"calculation-{hour}", Noon.AddHours(hour)))]);

        var redated = await _publisher.RedateBolusCalculationsAsync(
            hours.Select(hour => Calculation($"calculation-{hour}", Noon.AddHours(hour - 1))), Source);

        redated.Should().BeTrue();
        _written.Select(batch => batch.Length).Should().Equal(StoredRedate.WriteChunk, 1);
        _written.SelectMany(batch => batch).Select(row => row.At).Should().Equal(
            hours.Select(hour => Noon.AddHours(hour - 1)).Reverse());
    }

    [Fact]
    public async Task A_store_that_fails_fails_the_redate()
    {
        _calculations.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new StoreDown());

        var redated = await _publisher.RedateBolusCalculationsAsync([Calculation("a", Noon)], Source);

        redated.Should().BeFalse();
    }

    private static TempBasal Span(string legacyId, DateTime start, DateTime end) => new()
    {
        Id = Guid.CreateVersion7(),
        LegacyId = legacyId,
        DataSource = Source,
        StartTimestamp = start,
        EndTimestamp = end,
        UtcOffset = -300,
        Rate = 0.8,
        Origin = TempBasalOrigin.Algorithm,
    };

    [Fact]
    public async Task A_moved_span_takes_its_new_end_and_its_origin_is_settled_before_it_is_written()
    {
        var stored = Span("a", Noon, Noon.AddHours(1));
        _tempBasals.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([stored]);

        var redated = await _publisher.RedateTempBasalsAsync([Span("a", Noon.AddHours(-1), Noon.AddMinutes(30))], Source);

        redated.Should().BeTrue();
        _writtenSpans.Should().ContainSingle().Which.Should().Match<TempBasal>(b =>
            b.Id == stored.Id && b.StartTimestamp == Noon.AddHours(-1) && b.EndTimestamp == Noon.AddMinutes(30)
            && b.OriginEvidence == TempBasalOriginEvidence.Reported);
    }

    [Fact]
    public async Task The_span_the_fetch_could_not_close_keeps_its_length_and_the_others_take_their_ends()
    {
        var open = Span("open", Noon, Noon.AddHours(5));
        var closed = Span("closed", Noon, Noon.AddHours(5));
        _tempBasals.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([open, closed]);

        var redated = await _publisher.RedateTempBasalsAsync(
            [Span("open", Noon.AddHours(-5), Noon.AddHours(-4)), Span("closed", Noon.AddHours(-6), Noon.AddHours(-5))],
            Source, keepLengthOf: new HashSet<string> { "open" });

        redated.Should().BeTrue();
        _writtenSpans.Select(b => (b.Id, b.StartTimestamp, b.EndTimestamp)).Should().BeEquivalentTo(
            new (Guid, DateTime, DateTime?)[]
            {
                (open.Id, Noon.AddHours(-5), Noon),
                (closed.Id, Noon.AddHours(-6), Noon.AddHours(-5)),
            });
    }

    [Fact]
    public async Task With_a_start_to_move_from_only_a_row_still_there_moves_and_keeps_its_length()
    {
        var there = Span("there", Noon, Noon.AddHours(5));
        var movedByAPerson = Span("moved", Noon.AddMinutes(7), Noon.AddHours(1));
        var unnamed = Span("unnamed", Noon, Noon.AddHours(1));
        _tempBasals.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<string> ids, CancellationToken _) =>
                [.. new[] { there, movedByAPerson, unnamed }.Where(row => ids.Contains(row.LegacyId))]);

        var redated = await _publisher.RedateTempBasalsAsync(
            [.. new[] { "there", "moved", "unnamed" }.Select(id => Span(id, Noon.AddHours(-1), Noon))], Source,
            movesFrom: new Dictionary<string, DateTime> { ["there"] = Noon, ["moved"] = Noon });

        redated.Should().BeTrue();
        _writtenSpans.Select(b => (b.Id, b.StartTimestamp, b.EndTimestamp)).Should()
            .Equal((there.Id, Noon.AddHours(-1), Noon.AddHours(4)));
    }

    /// <summary>The rate of a suspension is stored as 0, so an origin taken from the record would erase the amount.</summary>
    [Theory]
    [InlineData(TempBasalOrigin.Manual, TempBasalOrigin.Suspended, TempBasalOrigin.Manual)]
    [InlineData(TempBasalOrigin.Manual, TempBasalOrigin.Scheduled, TempBasalOrigin.Manual)]
    [InlineData(TempBasalOrigin.Algorithm, TempBasalOrigin.Scheduled, TempBasalOrigin.Scheduled)]
    public async Task With_a_start_to_move_from_a_row_keeps_the_origin_a_person_gave_it(
        TempBasalOrigin stored, TempBasalOrigin sent, TempBasalOrigin settledFrom)
    {
        var row = Span("a", Noon, Noon.AddHours(1));
        row.Origin = stored;
        _tempBasals.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([row]);
        var record = Span("a", Noon.AddHours(-1), Noon);
        record.Origin = sent;

        await _publisher.RedateTempBasalsAsync(
            [record], Source, movesFrom: new Dictionary<string, DateTime> { ["a"] = Noon });

        var written = _writtenSpans.Should().ContainSingle().Which;
        written.StartTimestamp.Should().Be(Noon.AddHours(-1));
        written.Origin.Should().Be(settledFrom);
        written.Rate.Should().Be(0.8);
    }

    [Fact]
    public async Task Spans_that_did_not_move_are_neither_settled_nor_written()
    {
        var stored = Span("a", Noon, Noon.AddHours(1));
        _tempBasals.Setup(r => r.GetByLegacyIdsAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([stored]);

        var redated = await _publisher.RedateTempBasalsAsync([Span("a", Noon, Noon.AddHours(1))], Source);

        redated.Should().BeTrue();
        _basalRates.Verify(r => r.BuildResolverAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
        _writtenSpans.Should().BeEmpty();
    }

    private sealed class StoreDown() : DbException("The store is down.");
}
