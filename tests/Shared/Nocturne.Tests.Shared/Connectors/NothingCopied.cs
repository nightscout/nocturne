using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;

namespace Nocturne.Tests.Shared.Connectors;

/// <summary>A store that holds no copied record, so a connector has nothing to compare.</summary>
public sealed class NothingCopied : ICopiedRecords
{
    public Task<IReadOnlyList<CopiedRecord>> GetNewestAsync<T>(
        string source, DateTime? notAfter, int limit, CancellationToken cancellationToken = default)
        where T : class, IV4Record => Task.FromResult<IReadOnlyList<CopiedRecord>>([]);

    public Task<IReadOnlyDictionary<string, DateTime>> GetChangedByPersonAsync<T>(
        string source, DateTime from, DateTime to, CancellationToken cancellationToken = default)
        where T : class, IV4Record =>
        Task.FromResult<IReadOnlyDictionary<string, DateTime>>(new Dictionary<string, DateTime>());

    public Task<IReadOnlySet<string>> GetLeftWholeAsync<T>(
        IReadOnlyCollection<string> legacyIds, string source, CancellationToken cancellationToken = default)
        where T : class, IV4Record => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

    public Task<IReadOnlyDictionary<string, DateTime>> GetMovedByPersonAsync<T>(
        string source, DateTime storedSince, CancellationToken cancellationToken = default)
        where T : class, IV4Record => Task.FromResult<IReadOnlyDictionary<string, DateTime>>(new Dictionary<string, DateTime>());

    public Task<HeldLegacyIds> GetHeldAsync<T>(
        IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        where T : class, IV4Record => Task.FromResult(HeldLegacyIds.None);

    public Task<bool> CorrectAsync<T>(
        IReadOnlyCollection<T> records, string source, CancellationToken cancellationToken = default)
        where T : class, IV4Record => Task.FromResult(true);

    public Task<int> DeleteAsync<T>(
        string source, IReadOnlyCollection<string> legacyIds, CancellationToken cancellationToken = default)
        where T : class, IV4Record => Task.FromResult(0);

    public Task<IReadOnlyList<CopiedRow>> GetRowsAsync(
        CopiedRowKind kind, string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CopiedRow>>([]);

    public Task<IReadOnlyList<CopiedRow>> GetRowsChangedByPersonAsync(
        CopiedRowKind kind, string source, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<CopiedRow>>([]);

    public Task<IReadOnlySet<string>> GetHeldRowsAsync(
        CopiedRowKind kind, string source, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

    public Task<int> DeleteRowsAsync(
        CopiedRowKind kind, string source, IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default) =>
        Task.FromResult(0);
}
