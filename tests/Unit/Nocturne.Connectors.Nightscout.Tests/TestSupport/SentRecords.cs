using Moq;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.Connectors.Nightscout.Tests.TestSupport;

/// <summary>What a sink records its sends in, for tests that do not look at it.</summary>
internal static class SentRecords
{
    public static IWriteBackSentRecords None => Of<IWriteBackSentRecords>().Object;

    /// <summary>Records that run each removal they are given.</summary>
    public static Mock<T> Of<T>() where T : class, IWriteBackSends
    {
        var records = new Mock<T>().RunsRemovals();
        if (records is Mock<IWriteBackSentRecords> treatments)
            treatments.NoneStayed();
        return records;
    }

    public static Mock<IWriteBackSentRecords> NoneStayed(this Mock<IWriteBackSentRecords> records)
    {
        records.Setup(r => r.GetStayedDocumentsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<SentDocument>>());
        records.Setup(r => r.GetSentRowsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<Guid>());
        records.Setup(r => r.GetRowsWithLiveCopiesAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<Guid>());
        records.Setup(r => r.GetRowsInTheirDocumentAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<Guid>());
        records.Setup(r => r.GetCarbsOfMealAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<Guid>());
        records.Setup(r => r.GetLiveRowsUnderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<Guid, Type>());
        return records;
    }

    public static Mock<T> RunsRemovals<T>(this Mock<T> records) where T : class, IWriteBackSends
    {
        records.Setup(r => r.RecordRemovalAsync(It.IsAny<string>(), It.IsAny<Func<Task<bool>>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, Func<Task<bool>> remove, CancellationToken _) => remove());
        return records;
    }
}
