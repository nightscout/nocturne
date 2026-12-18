using System.Data.Common;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.ConnectorPublishing;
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
    private readonly TreatmentPublisher _publisher;

    public TreatmentPublisherRedateTests()
    {
        _basalRates.Setup(r => r.BuildResolverAsync(It.IsAny<long>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Func<long, double?>)(_ => 0.8));
        _calculations.Setup(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<BolusCalculation>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, BolusCalculation row, WriteOrigin _, CancellationToken _) => row);
        _tempBasals.Setup(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<TempBasal>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, TempBasal row, WriteOrigin _, CancellationToken _) => row);
        _publisher = new TreatmentPublisher(
            Mock.Of<ITreatmentService>(),
            TestLegacyRepositories.Of(bolusCalculations: _calculations.Object, tempBasals: _tempBasals.Object),
            Mock.Of<IBasalInjectionRepository>(),
            Mock.Of<IPatientInsulinRepository>(),
            _basalRates.Object,
            Mock.Of<IPatientDeviceStamper>(),
            new TestAuditActor(),
            new PublishSkipTally(),
            new SettableTenantAccessor(),
            Mock.Of<IDocumentProcessingService>(),
            NullLogger<TreatmentPublisher>.Instance);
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
        _calculations.Verify(r => r.UpdateAsync(moved.Id, It.Is<BolusCalculation>(c => c.Timestamp == Noon.AddHours(-1)),
            WriteOrigin.Backfill, It.IsAny<CancellationToken>()), Times.Once);
        _calculations.Verify(r => r.UpdateAsync(twice.Id, It.Is<BolusCalculation>(c => c.Timestamp == Noon.AddHours(-2)),
            WriteOrigin.Backfill, It.IsAny<CancellationToken>()), Times.Once);
        _calculations.Verify(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<BolusCalculation>(), It.IsAny<WriteOrigin>(),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
        anotherSources.Timestamp.Should().Be(Noon);
    }

    [Fact]
    public async Task A_row_deleted_before_its_update_is_left_and_the_rest_are_written()
    {
        var deleted = Calculation("a", Noon);
        var live = Calculation("b", Noon);
        Stored(deleted, live);
        _calculations.Setup(r => r.UpdateAsync(deleted.Id, It.IsAny<BolusCalculation>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KeyNotFoundException());

        var redated = await _publisher.RedateBolusCalculationsAsync(
            [Calculation("a", Noon.AddHours(-1)), Calculation("b", Noon.AddHours(-1))], Source);

        redated.Should().BeTrue();
        _calculations.Verify(r => r.UpdateAsync(live.Id, It.IsAny<BolusCalculation>(), WriteOrigin.Backfill, It.IsAny<CancellationToken>()), Times.Once);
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
        _tempBasals.Verify(r => r.UpdateAsync(stored.Id, It.Is<TempBasal>(b =>
                b.StartTimestamp == Noon.AddHours(-1) && b.EndTimestamp == Noon.AddMinutes(30)
                && b.OriginEvidence == TempBasalOriginEvidence.Reported),
            WriteOrigin.Backfill, It.IsAny<CancellationToken>()), Times.Once);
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
            Source, keepLengthAt: Noon.AddHours(-5));

        redated.Should().BeTrue();
        _tempBasals.Verify(r => r.UpdateAsync(open.Id, It.Is<TempBasal>(b =>
                b.StartTimestamp == Noon.AddHours(-5) && b.EndTimestamp == Noon),
            WriteOrigin.Backfill, It.IsAny<CancellationToken>()), Times.Once);
        _tempBasals.Verify(r => r.UpdateAsync(closed.Id, It.Is<TempBasal>(b =>
                b.StartTimestamp == Noon.AddHours(-6) && b.EndTimestamp == Noon.AddHours(-5)),
            WriteOrigin.Backfill, It.IsAny<CancellationToken>()), Times.Once);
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
        _tempBasals.Verify(r => r.UpdateAsync(It.IsAny<Guid>(), It.IsAny<TempBasal>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed class StoreDown() : DbException("The store is down.");
}
