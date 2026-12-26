using Moq;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.Connectors.Nightscout.Tests.TestSupport;

/// <summary>What a sink records its sends in, for tests that do not look at it.</summary>
internal static class SentRecords
{
    public static IWriteBackSentRecords None => Of<IWriteBackSentRecords>().Object;

    /// <summary>Records that run each removal they are given.</summary>
    public static Mock<T> Of<T>() where T : class, IWriteBackSends => new Mock<T>().RunsRemovals();

    public static Mock<T> RunsRemovals<T>(this Mock<T> records) where T : class, IWriteBackSends
    {
        records.Setup(r => r.RecordRemovalAsync(It.IsAny<string>(), It.IsAny<Func<Task<bool>>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, Func<Task<bool>> remove, CancellationToken _) => remove());
        return records;
    }
}
