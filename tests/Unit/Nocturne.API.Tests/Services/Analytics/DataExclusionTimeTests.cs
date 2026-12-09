using Nocturne.API.Services.Analytics;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Tests.Services.Analytics;

public class DataExclusionTimeTests
{
    private static readonly DateTime First = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task The_posted_readings_read_the_spans_from_their_first_to_their_last_reading()
    {
        var readings = new[] { Reading(First.AddMinutes(20)), Reading(First), Reading(First.AddMinutes(40)), Reading(First.AddMinutes(10)) };
        var spans = new Mock<IStateSpanRepository>();
        (DateTime? From, DateTime? To) asked = default;
        spans.Setup(s => s.GetByCategories(It.IsAny<IEnumerable<StateSpanCategory>>(), It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<StateSpanCategory> _, DateTime? from, DateTime? to, CancellationToken _) => asked = (from, to))
            .ReturnsAsync(new Dictionary<StateSpanCategory, List<StateSpan>>
            {
                [StateSpanCategory.DataExclusion] =
                [
                    new StateSpan { Category = StateSpanCategory.DataExclusion, StartTimestamp = First.AddMinutes(10), EndTimestamp = First.AddMinutes(20) },
                    new StateSpan { Category = StateSpanCategory.DataExclusion, StartTimestamp = First.AddMinutes(40) },
                ],
            });

        var excluded = await DataExclusionTime.ReadAsync(spans.Object, readings, CancellationToken.None);

        asked.Should().Be(((DateTime?)First, (DateTime?)First.AddMinutes(40)));
        readings.Where(r => excluded.Contains(r.Mills)).Select(r => r.Timestamp)
            .Should().BeEquivalentTo([First.AddMinutes(10), First.AddMinutes(40)], "a span covers its start and not its end, and an open span runs on");
    }

    [Fact]
    public async Task No_posted_readings_read_no_spans()
    {
        var spans = new Mock<IStateSpanRepository>(MockBehavior.Strict);

        (await DataExclusionTime.ReadAsync(spans.Object, [], CancellationToken.None)).Should().Be(Nocturne.Core.Clinical.LoopAnalysis.IntervalSet.Empty);
    }

    private static SensorGlucose Reading(DateTime at) => new() { Id = Guid.NewGuid(), Timestamp = at, Mgdl = 120 };
}
