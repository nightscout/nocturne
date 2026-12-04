namespace Nocturne.Core.Contracts.Profiles.Resolvers;

/// <summary>
/// Resolves the scheduled basal rate (U/hr) at a given point in time,
/// accounting for profile switches and CircadianPercentageProfile adjustments.
/// </summary>
public interface IBasalRateResolver
{
    /// <summary>
    /// Returns the effective basal rate in U/hr at the given time,
    /// applying CCP percentage scaling when active, or null where no schedule is in force.
    /// </summary>
    Task<double?> GetBasalRateAsync(long timeMills, string? specProfile = null, CancellationToken ct = default);

    /// <summary>
    /// The scheduled rate in force at each of <paramref name="timesMills"/>, in order, as
    /// <see cref="GetBasalRateAsync"/> resolves it: one read of the activations spanning them, and the
    /// schedules of the profiles they select.
    /// </summary>
    Task<IReadOnlyList<double?>> FindBasalRatesAsync(IReadOnlyList<long> timesMills, CancellationToken ct = default);

    /// <summary>
    /// Pre-fetches all profile data for [fromMs, toMs) in a fixed number of DB queries
    /// and returns a synchronous delegate that resolves any timestamp in that range without
    /// further DB access. Use this instead of calling GetBasalRateAsync in a loop. The delegate answers
    /// null where no schedule is in force.
    /// </summary>
    /// <remarks>
    /// A profile change at or after <paramref name="toMs"/> is not seen: a time there reads the
    /// range's last stretch. A caller resolving <paramref name="toMs"/> itself passes <c>toMs + 1</c>.
    /// </remarks>
    Task<Func<long, double?>> BuildResolverAsync(long fromMs, long toMs, CancellationToken ct = default);
}
