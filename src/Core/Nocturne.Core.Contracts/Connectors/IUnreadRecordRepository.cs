using Nocturne.Core.Models.Connectors;

namespace Nocturne.Core.Contracts.Connectors;

/// <summary>
/// The records the scope tenant's connectors could not read. A record is kept until a sync reads it, also when a
/// person dismissed it, so a source that sends it on every sync does not bring it back.
/// </summary>
public interface IUnreadRecordRepository
{
    /// <summary>Every record <paramref name="connectorName"/> still has to read, the dismissed ones included.</summary>
    Task<IReadOnlyList<StandingUnreadRecord>> GetAsync(string connectorName, CancellationToken ct = default);

    /// <summary>The records of every connector that no person dismissed.</summary>
    Task<IReadOnlyList<StandingUnreadRecord>> GetShownAsync(CancellationToken ct = default);

    /// <summary>
    /// Forgets the records under the keys of <paramref name="read"/> and keeps those of <paramref name="leftOut"/>. One
    /// already kept takes the new values; when its kind changed, it counts as neither announced nor dismissed.
    /// </summary>
    /// <returns>False, with nothing kept, when the tenant has no configuration of the connector.</returns>
    Task<bool> ApplyAsync(
        string connectorName, IReadOnlyCollection<UnreadRecord> leftOut, IReadOnlyCollection<string> read,
        CancellationToken ct = default);

    Task MarkAnnouncedAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>Dismisses the records <paramref name="connectorName"/> first left out no later than <paramref name="through"/>.</summary>
    /// <returns>How many were dismissed.</returns>
    Task<int> DismissAsync(string connectorName, DateTime through, CancellationToken ct = default);
}
