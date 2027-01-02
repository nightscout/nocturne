using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>An <see cref="IWriteBackSentRecords"/> with nothing sent: no row holds an accepted send and no other copy is known upstream.</summary>
internal sealed class NothingSentRecords : IWriteBackSentRecords
{
    public Task RecordSentAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default) => Task.CompletedTask;

    public Task RecordAppliedAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default) => Task.CompletedTask;

    public Task RecordSendingAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default) => Task.CompletedTask;

    public Task<IReadOnlySet<Guid>> GetSentRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

    public Task<IReadOnlySet<Guid>> GetRowsInTheirDocumentAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        GetSentRowsAsync(rowIds, ct);

    public Task<IReadOnlySet<Guid>> GetSentDeletedRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        GetSentRowsAsync(rowIds, ct);

    public Task<IReadOnlyList<CopyBehindAConnectors>> GetCopiesBehindConnectorsAsync(
        IReadOnlyCollection<Guid> rowIds, bool withTheirMeals = false, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CopyBehindAConnectors>>([]);

    public Task<IReadOnlySet<Guid>> GetRowsOnlyTheirDocumentHoldsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        GetSentRowsAsync(rowIds, ct);

    public Task<IReadOnlySet<Guid>> GetRowsWithASentCopyAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        GetSentRowsAsync(rowIds, ct);

    public Task<IReadOnlySet<Guid>> GetDeletedRowsWithADocumentAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        GetSentRowsAsync(rowIds, ct);

    public Task<IReadOnlySet<Guid>> GetConnectorsOwnRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        GetSentRowsAsync(rowIds, ct);

    public Task<bool> RecordRemovalAsync(string key, Func<Task<bool>> remove, CancellationToken ct = default) => remove();

    public Task<IReadOnlyList<DeletedDocument>> GetDeletedDocumentsAsync(
        IReadOnlyCollection<Guid> rowIds, bool asOneDocument = false, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DeletedDocument>>([]);

    public Task<IReadOnlyDictionary<Guid, IReadOnlyList<SentDocument>>> GetStayedDocumentsAsync(
        IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<SentDocument>>>(new Dictionary<Guid, IReadOnlyList<SentDocument>>());

    public Task<IReadOnlySet<Guid>> GetRowsWithLiveCopiesAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        GetSentRowsAsync(rowIds, ct);

    public Task<IReadOnlyList<TakenBackCopy>> GetCopiesOfTakenBackAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<TakenBackCopy>>([]);

    public Task<string?> GetHeldCopyKeyAsync(Guid recordId, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    public Task<string?> GetLegacyIdAsync(Guid rowId, CancellationToken ct = default) => Task.FromResult<string?>(null);

    public Task<IReadOnlySet<Guid>> GetCarbsOfMealAsync(Guid bolusId, CancellationToken ct = default) =>
        GetSentRowsAsync([bolusId], ct);

    public Task<IReadOnlyDictionary<Guid, Type>> GetLiveRowsUnderAsync(string key, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, Type>>(new Dictionary<Guid, Type>());

    public Task<EverStored> GetEverStoredAsync(string? key, IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        Task.FromResult(new EverStored(new HashSet<Type>(), [], DateTimeOffset.UnixEpoch));

    public Task<bool> IsWrittenOntoAsync(string key, CancellationToken ct = default) => Task.FromResult(false);
}
