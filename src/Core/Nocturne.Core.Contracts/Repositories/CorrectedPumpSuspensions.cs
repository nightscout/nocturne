namespace Nocturne.Core.Contracts.Repositories;

/// <summary>The keys of the pump suspensions a person corrected.</summary>
/// <param name="Deleted">Those whose span a person deleted, so the store refuses another under the key.</param>
/// <param name="Edited">
/// Those whose live span has ended and a person edited. An edit is known by its audit row, so one older than the
/// tenant's audit retention is not seen.
/// </param>
public sealed record CorrectedPumpSuspensions(IReadOnlySet<string> Deleted, IReadOnlySet<string> Edited);
