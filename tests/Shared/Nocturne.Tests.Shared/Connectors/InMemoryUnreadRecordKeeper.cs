using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Tests.Shared.Connectors;

/// <summary>
///     What one connector still has to read, as the store keeps it between runs. Every source shares the records, so
///     give each connector under test its own.
/// </summary>
public sealed class InMemoryUnreadRecordKeeper : IUnreadRecordKeeper
{
    public Dictionary<string, UnreadRecord> Standing { get; } = new(StringComparer.Ordinal);

    public Task<IReadOnlyDictionary<string, UnreadRecordKind>> StandingAsync(
        string source, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, UnreadRecordKind>>(Standing.ToDictionary(r => r.Key, r => r.Value.Kind));

    public Task KeepAsync(
        string source, IReadOnlyCollection<UnreadRecord> leftOut, IReadOnlyCollection<string> read,
        CancellationToken cancellationToken = default)
    {
        foreach (var key in read)
            Standing.Remove(key);
        foreach (var record in leftOut)
            Standing[record.Key] = record;
        return Task.CompletedTask;
    }
}
