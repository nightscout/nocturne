using Nocturne.Core.Models.Connectors;

namespace Nocturne.Connectors.Core.Interfaces;

/// <summary>
///     Keeps what the runs of a connector could not read until a later run reads it, and tells people of it.
///     A source is named by its data source id, as for <see cref="IConnectorStateStore"/>.
/// </summary>
public interface IUnreadRecordKeeper
{
    /// <summary>The kind of each record the source still has to read, by <see cref="UnreadRecord.Key"/>.</summary>
    Task<IReadOnlyDictionary<string, UnreadRecordKind>> StandingAsync(string source, CancellationToken cancellationToken = default);

    /// <summary>
    ///     Takes what one run of the source left out, and the keys of the standing records it read. Every run calls it,
    ///     also with nothing of either.
    /// </summary>
    Task KeepAsync(
        string source, IReadOnlyCollection<UnreadRecord> leftOut, IReadOnlyCollection<string> read,
        CancellationToken cancellationToken = default);
}
