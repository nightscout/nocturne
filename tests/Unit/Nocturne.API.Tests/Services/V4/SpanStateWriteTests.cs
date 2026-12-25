using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Tests.Services.V4;

[Trait("Category", "Unit")]
public class SpanStateWriteTests
{
    private static readonly DateTime Start = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    private static StateSpan Span(string id, int hour) => new()
    {
        Category = StateSpanCategory.PumpMode,
        State = PumpModeState.Suspended.ToString(),
        StartTimestamp = Start.AddHours(hour),
        OriginalId = id,
    };

    /// <summary>
    /// A write that fails after its commit, as the repository's report of it can, carries what it
    /// committed. That is folded, the failure propagates, and nothing is written again one span at a time.
    /// </summary>
    [Fact]
    public async Task AnUpsertThatThrowsAfterItsCommit_FoldsWhatItCommitted_ThenFails_WithNoRetry()
    {
        var first = Span("first", 0);
        var second = Span("second", 1);
        var spans = new SpanState([]);
        spans.Open(first);
        spans.Open(second);

        var failure = new InvalidOperationException("report failed");
        CommittedWrite.Attach(failure, (IReadOnlyList<StateSpanUpsert>)
        [
            new StateSpanUpsert(first, UpsertOutcome.Created),
            new StateSpanUpsert(second, UpsertOutcome.Unchanged),
        ]);
        var service = new Mock<IStateSpanService>();
        service
            .Setup(s => s.UpsertStateSpansAsync(It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var result = new DecompositionResult();
        var rejected = 0;

        var act = () => spans.WriteAsync(service.Object, result, [], WriteOrigin.Live, default, (_, _) => rejected++);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
        result.CreatedRecords.Should().Equal(first);
        result.UnchangedRecords.Should().Equal(second);
        rejected.Should().Be(0);
        service.Verify(
            s => s.UpsertStateSpansAsync(It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ASpanARowOfAnotherSourceHolds_IsNeitherWrittenNorCountedAsDeleted()
    {
        var held = Span("held", 0);
        var written = Span("written", 1);
        var spans = new SpanState([]);
        spans.Open(held);
        spans.Open(written);
        var service = new Mock<IStateSpanService>();
        service
            .Setup(s => s.UpsertStateSpansAsync(It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<StateSpanUpsert>)
            [
                new StateSpanUpsert(new StateSpan { OriginalId = "held", Source = "another" }, null, HeldByAnotherSource: true),
                new StateSpanUpsert(written, UpsertOutcome.Created),
            ]);
        var result = new DecompositionResult();

        await spans.WriteAsync(service.Object, result, [], WriteOrigin.Live, default);

        result.CreatedRecords.Should().Equal(written);
        result.UpdatedRecords.Should().BeEmpty();
        result.UnchangedRecords.Should().BeEmpty();
        result.SkippedDeleted.Should().Be(0);
    }

    private static Mock<IStateSpanService> Refusing(string id, DbUpdateException refusal)
    {
        var service = new Mock<IStateSpanService>();
        service
            .Setup(s => s.UpsertStateSpansAsync(It.IsAny<IReadOnlyList<StateSpan>>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<StateSpan> sent, WriteOrigin _, CancellationToken _) => sent.Any(s => s.OriginalId == id)
                ? throw refusal
                : [.. sent.Select(s => new StateSpanUpsert(s, UpsertOutcome.Created))]);
        return service;
    }

    [Fact]
    public async Task WithNoRefusalHandler_ASpanTheHistoryClampRefusesStaysAsStored_AndTheRestAreWritten()
    {
        var written = Span("written", 1);
        var spans = new SpanState([]);
        spans.Open(Span("hidden", 0));
        spans.Open(written);
        var result = new DecompositionResult();

        await spans.WriteAsync(Refusing("hidden", new HistoryClampRefusalException()).Object, result, [], WriteOrigin.Live, default);

        result.CreatedRecords.Should().Equal(written);
        result.SkippedDeleted.Should().Be(0);
    }

    [Fact]
    public async Task WithNoRefusalHandler_AnyOtherRefusalFailsTheWrite()
    {
        var refusal = new DbUpdateException("refused", new Npgsql.PostgresException("too long", "ERROR", "ERROR", "22001"));
        var spans = new SpanState([]);
        spans.Open(Span("long", 0));
        spans.Open(Span("written", 1));
        var result = new DecompositionResult();

        var act = () => spans.WriteAsync(Refusing("long", refusal).Object, result, [], WriteOrigin.Live, default);

        (await act.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(refusal);
        result.CreatedRecords.Should().BeEmpty();
    }
}
