namespace Nocturne.Core.Contracts.V4.Repositories;

/// <summary>
/// Counts the records a connector sent under a legacy id that a stored row of another source holds, which
/// the store left unwritten. Scoped with the connector's publishers, so a sync reads the count it caused.
/// </summary>
public interface IHeldByAnotherSourceTally
{
    void AddHeldByAnotherSource(int count);
}
