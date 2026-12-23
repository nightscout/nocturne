namespace Nocturne.Core.Contracts.Repositories;

/// <summary>The keys of the pump suspensions a person corrected.</summary>
/// <param name="Deleted">Those whose span a person deleted, so the store refuses another under the key.</param>
/// <param name="Ended">
/// Those whose live span ends where no other suspension and no resume event ends it, as one does whose end a person set.
/// </param>
public sealed record CorrectedPumpSuspensions(IReadOnlySet<string> Deleted, IReadOnlySet<string> Ended);
