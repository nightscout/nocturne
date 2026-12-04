namespace Nocturne.Core.Models;

/// <summary>
/// A soft-deleted row a client-sent id names: the full deleted record, kept so a v3 history read can
/// send it with <c>isValid: false</c>.
/// </summary>
/// <param name="Table">The table the row is stored in.</param>
/// <param name="Id">The row's own id.</param>
/// <param name="CorrelationId">The correlation the row was decomposed under, which ties it to the other rows of one document.</param>
/// <param name="DeletedByUser">Whether its latest delete was the user's rather than the system's.</param>
public sealed record StoredTombstone(string Table, Guid Id, Guid? CorrelationId, bool DeletedByUser);

/// <summary>The Nightscout v3 collections whose documents Nocturne stores in its own tables.</summary>
public enum V3Collection
{
    Entries,
    Treatments,
    DeviceStatus,
    Food,
    Profile,
    Settings,
}
