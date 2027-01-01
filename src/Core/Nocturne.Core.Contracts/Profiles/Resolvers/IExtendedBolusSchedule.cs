namespace Nocturne.Core.Contracts.Profiles.Resolvers;

/// <summary>
/// The scheduled basal rate at the start of an extended bolus that a source reports as a temp basal, which divides it
/// into basal and bolus for every reader alike, a public share among them.
/// </summary>
/// <remarks>
/// A reader that may not see therapy settings can work the rate out from the two parts, only for the time of such a
/// bolus. So this answers rates at the instants asked for and nothing else of the schedule, and its callers serve the
/// parts and not the rate.
/// </remarks>
public interface IExtendedBolusSchedule
{
    /// <summary>
    /// The profile's rate at each of <paramref name="starts"/>, scaled by the override in force, in Unix milliseconds. An
    /// instant that no profile covers is left out. Throws when the schedule cannot be read.
    /// </summary>
    Task<IReadOnlyDictionary<long, double>> RatesAtAsync(IReadOnlyCollection<long> starts, CancellationToken ct);
}
