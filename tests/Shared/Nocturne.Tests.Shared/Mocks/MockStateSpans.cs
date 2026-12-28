using Moq;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.Tests.Shared.Mocks;

public static class MockStateSpans
{
    /// <summary>A store with no state spans, answering a read by category as the repository does.</summary>
    public static Mock<IStateSpanRepository> Empty() => With();

    /// <summary>A store holding <paramref name="spans"/>, answering a read by category with the spans of each category asked for.</summary>
    public static Mock<IStateSpanRepository> With(params StateSpan[] spans)
    {
        var store = new Mock<IStateSpanRepository>();
        Hold(store, spans);
        return store;
    }

    /// <summary>Makes <paramref name="store"/> hold <paramref name="spans"/> in place of what it held.</summary>
    public static void Hold(Mock<IStateSpanRepository> store, params StateSpan[] spans)
    {
        store
            .Setup(s => s.GetDataExclusionsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime from, DateTime to, CancellationToken _) => spans
                .Where(s => s.Category == StateSpanCategory.DataExclusion
                    && s.StartTimestamp <= to && (s.EndTimestamp is null || s.EndTimestamp > from))
                .ToList());
        store
            .Setup(s => s.GetByCategories(
                It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<StateSpanCategory> categories, DateTime? _, DateTime? _, CancellationToken _) =>
                categories.ToDictionary(c => c, c => spans.Where(s => s.Category == c).ToList()));
    }

    /// <summary>A pump suspension from <paramref name="start"/> to <paramref name="end"/>, open when that is null.</summary>
    public static StateSpan Suspension(long start, long? end) => new()
    {
        Category = StateSpanCategory.PumpMode,
        State = nameof(PumpModeState.Suspended),
        StartTimestamp = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
        EndTimestamp = end is { } e ? DateTimeOffset.FromUnixTimeMilliseconds(e).UtcDateTime : null,
    };
}
