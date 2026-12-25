using Nocturne.Core.Contracts.Treatments;

namespace Nocturne.API.Tests.TestDoubles;

/// <summary>An <see cref="IWriteBackSentRecords"/> with nothing sent: no row holds an accepted send and no pulled copy is known.</summary>
internal sealed class NothingSentRecords : IWriteBackSentRecords
{
    public Task RecordSentAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default) => Task.CompletedTask;

    public Task RecordAppliedAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default) => Task.CompletedTask;

    public Task RecordSendingAsync(IReadOnlyList<WriteBackSentRecord> records, CancellationToken ct = default) => Task.CompletedTask;

    public Task<IReadOnlySet<Guid>> GetSentRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>());

    public Task<IReadOnlySet<Guid>> GetSentDeletedRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        GetSentRowsAsync(rowIds, ct);

    public Task<IReadOnlySet<Guid>> GetConnectorsOwnRowsAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        GetSentRowsAsync(rowIds, ct);

    public Task<IReadOnlySet<string>> GetDeletedSentKeysAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

    public Task<IReadOnlySet<Guid>> GetRowsWithLiveCopiesAsync(IReadOnlyCollection<Guid> rowIds, CancellationToken ct = default) =>
        GetSentRowsAsync(rowIds, ct);

    public Task<string?> GetPulledCopyLegacyIdAsync(Guid recordId, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);
}
