using Moq;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.V4;
using Xunit;

namespace Nocturne.API.Tests.Services.Glucose;

public class DataExclusionServiceTests
{
    private const long Start = 1_780_000_000_000;
    private const long End = Start + 3_600_000;

    private readonly Mock<IStateSpanService> _spans = new();
    private readonly DataExclusionService _service;

    public DataExclusionServiceTests()
    {
        _spans.Setup(s => s.UpsertStateSpanAsync(It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StateSpan span, WriteOrigin _, CancellationToken _) => span);
        _spans.Setup(s => s.UpdateStateSpanAsync(It.IsAny<string>(), It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, StateSpan span, WriteOrigin _, CancellationToken _) => span);
        _spans.Setup(s => s.DeleteStateSpanAsync(It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StateSpan()]);
        _service = new DataExclusionService(_spans.Object);
    }

    [Fact]
    public async Task A_mark_is_a_data_exclusion_span_of_its_state_over_the_period()
    {
        var span = await _service.MarkAsync(
            DataExclusionState.UserMarked, Start, End, "erroneous-readings", WriteOrigin.Live, new Dictionary<string, object> { ["k"] = 1 });

        span.Should().BeEquivalentTo(new
        {
            Category = StateSpanCategory.DataExclusion,
            State = nameof(DataExclusionState.UserMarked),
            StartMills = Start,
            EndMills = (long?)End,
            Source = "erroneous-readings",
        });
        span.Metadata.Should().ContainKey("k");
    }

    [Fact]
    public async Task A_mark_without_metadata_carries_none()
    {
        var span = await _service.MarkAsync(DataExclusionState.UserMarked, Start, End, "erroneous-readings", WriteOrigin.Live);

        span.Metadata.Should().BeNull();
    }

    [Theory]
    [InlineData(End, End)]
    [InlineData(End, Start)]
    public async Task A_period_that_does_not_end_after_it_starts_is_refused_unwritten(long start, long end)
    {
        await _service.Invoking(s => s.MarkAsync(DataExclusionState.UserMarked, start, end, "x", WriteOrigin.Live))
            .Should().ThrowAsync<ArgumentException>();
        await _service.Invoking(s => s.UpdateMarkAsync("m", start, end, WriteOrigin.Live))
            .Should().ThrowAsync<ArgumentException>();

        _spans.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task An_edit_moves_a_persons_mark()
    {
        Stored("m", nameof(DataExclusionState.UserMarked));

        var moved = await _service.UpdateMarkAsync("m", Start + 60_000, End + 60_000, WriteOrigin.Live);

        moved!.StartMills.Should().Be(Start + 60_000);
        moved.EndMills.Should().Be(End + 60_000);
        _spans.Verify(s => s.UpdateStateSpanAsync("m", It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(nameof(DataExclusionState.SensorError))]
    [InlineData(nameof(DataExclusionState.CompressionLow))]
    public async Task A_span_that_is_not_a_persons_mark_is_neither_moved_nor_deleted(string state)
    {
        Stored("m", state);

        (await _service.UpdateMarkAsync("m", Start, End, WriteOrigin.Live)).Should().BeNull();
        (await _service.DeleteMarkAsync("m", WriteOrigin.Live)).Should().BeFalse();

        _spans.Verify(s => s.UpdateStateSpanAsync(It.IsAny<string>(), It.IsAny<StateSpan>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
        _spans.Verify(s => s.DeleteStateSpanAsync(It.IsAny<string>(), It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_span_of_another_category_in_the_same_state_is_not_a_mark()
    {
        _spans.Setup(s => s.GetStateSpanByIdAsync("m", It.IsAny<CancellationToken>())).ReturnsAsync(new StateSpan
        {
            Id = "m",
            Category = StateSpanCategory.Override,
            State = nameof(DataExclusionState.UserMarked),
        });

        (await _service.DeleteMarkAsync("m", WriteOrigin.Live)).Should().BeFalse();
    }

    [Fact]
    public async Task A_delete_removes_a_persons_mark_and_a_missing_one_is_not_found()
    {
        Stored("m", nameof(DataExclusionState.UserMarked));

        (await _service.DeleteMarkAsync("m", WriteOrigin.Live)).Should().BeTrue();
        (await _service.DeleteMarkAsync("other", WriteOrigin.Live)).Should().BeFalse();

        _spans.Verify(s => s.DeleteStateSpanAsync("m", It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_delete_that_removes_no_span_is_not_found()
    {
        Stored("m", nameof(DataExclusionState.UserMarked));
        _spans.Setup(s => s.DeleteStateSpanAsync("m", It.IsAny<WriteOrigin>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        (await _service.DeleteMarkAsync("m", WriteOrigin.Live)).Should().BeFalse();
    }

    private void Stored(string id, string state) =>
        _spans.Setup(s => s.GetStateSpanByIdAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new StateSpan
        {
            Id = id,
            Category = StateSpanCategory.DataExclusion,
            State = state,
            StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(Start).UtcDateTime,
            EndTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(End).UtcDateTime,
        });
}
