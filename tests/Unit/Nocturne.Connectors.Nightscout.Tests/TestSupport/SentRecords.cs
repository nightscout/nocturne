using Moq;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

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

    /// <summary>So a part that an edit lacks is one that was taken out here.</summary>
    private static readonly HashSet<Type> EveryKind =
        [typeof(Bolus), typeof(CarbIntake), typeof(BolusCalculation), typeof(BGCheck), typeof(Note), typeof(DeviceEvent), typeof(TempBasal), typeof(ProfileActivation), typeof(StateSpan)];

    public static Mock<IWriteBackSentRecords> NoneStayed(this Mock<IWriteBackSentRecords> records)
    {
        records.Setup(r => r.GetStayedDocumentsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<SentDocument>>());
        records.Setup(r => r.GetSentRowsAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<Guid>());
        records.Setup(r => r.GetRowsWithLiveCopiesAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<Guid>());
        records.Setup(r => r.GetRowsInTheirDocumentAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<Guid>());
        records.Setup(r => r.GetCarbsOfMealAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<Guid>());
        records.Setup(r => r.GetLiveRowsUnderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<Guid, Type>());
        records.Setup(r => r.GetEverStoredAsync(It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EverStored(EveryKind, [], DateTimeOffset.UnixEpoch));
        return records;
    }

    public static Mock<T> RunsRemovals<T>(this Mock<T> records) where T : class, IWriteBackSends
    {
        records.Setup(r => r.RecordRemovalAsync(It.IsAny<string>(), It.IsAny<Func<Task<bool>>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, Func<Task<bool>> remove, CancellationToken _) => remove());
        return records;
    }
}
