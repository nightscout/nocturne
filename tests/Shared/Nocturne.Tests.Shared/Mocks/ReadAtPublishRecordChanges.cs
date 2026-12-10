using Nocturne.Core.Contracts.Events;

namespace Nocturne.Tests.Shared.Mocks;

/// <summary>
/// Records each published batch's types with what <paramref name="read"/> returns as it is published,
/// so a test can tell a write announced after its commit from one announced before.
/// </summary>
public sealed class ReadAtPublishRecordChanges<T>(Func<Task<T>> read) : IRecordChangePublisher
{
    private readonly List<(IReadOnlyList<Type> Types, T Read)> _published = [];

    public IReadOnlyList<(IReadOnlyList<Type> Types, T Read)> Published => _published;

    /// <summary>What the read returned at each publish, every one of which names <paramref name="recordType"/> alone.</summary>
    /// <exception cref="InvalidOperationException">A batch named another type.</exception>
    public IReadOnlyList<T> ReadsAtEachPublishOf(Type recordType) =>
    [
        .. _published.Select(published => published.Types.SequenceEqual([recordType])
            ? published.Read
            : throw new InvalidOperationException($"A batch named {string.Join(", ", published.Types)}")),
    ];

    public async Task PublishAsync(RecordsChanged batch, CancellationToken ct) =>
        _published.Add(([.. batch.Changes.Select(change => change.RecordType)], await read()));
}
