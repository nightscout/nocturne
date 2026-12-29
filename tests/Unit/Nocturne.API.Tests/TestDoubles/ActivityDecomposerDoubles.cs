using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.API.Services.Health;
using Nocturne.API.Services.Legacy;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Sleep;

namespace Nocturne.API.Tests.TestDoubles;

internal static class ActivityDecomposerDoubles
{
    /// <summary>A decomposer whose every collaborator is a loose double unless the test names it.</summary>
    public static ActivityDecomposer Build(
        IActivityRecordRepository? records = null,
        IStateSpanRepository? stateSpans = null,
        ISleepService? sleep = null,
        IDecomposedActivityKeys? keys = null,
        TimeProvider? time = null) =>
        new(
            records ?? Mock.Of<IActivityRecordRepository>(),
            stateSpans ?? Mock.Of<IStateSpanRepository>(),
            sleep ?? Mock.Of<ISleepService>(),
            keys ?? Mock.Of<IDecomposedActivityKeys>(),
            new DocumentProcessingService(TimeProvider.System, NullLogger<DocumentProcessingService>.Instance),
            time ?? TimeProvider.System,
            NullLogger<ActivityDecomposer>.Instance);

    /// <summary>Makes <paramref name="decomposer"/> answer that none of what is written was pulled.</summary>
    public static Mock<IActivityDecomposer> OutsideAPull(this Mock<IActivityDecomposer> decomposer)
    {
        decomposer
            .Setup(d => d.PointAtStoredAsync(It.IsAny<IReadOnlyList<Activity>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Activity, PulledCopy>(ReferenceEqualityComparer.Instance));
        return decomposer;
    }
}
