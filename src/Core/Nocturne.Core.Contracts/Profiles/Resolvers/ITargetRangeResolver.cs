using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Profiles.Resolvers;

/// <summary>
/// Resolves the blood glucose target range (low/high in mg/dL) at a given point in time,
/// accounting for profile switches. Target ranges are not adjusted by CCP.
/// </summary>
public interface ITargetRangeResolver
{
    /// <summary>
    /// Returns the low BG target in mg/dL at the given time.
    /// </summary>
    Task<double> GetLowBGTargetAsync(long timeMills, string? specProfile = null, CancellationToken ct = default);

    /// <summary>
    /// Returns the high BG target in mg/dL at the given time.
    /// </summary>
    Task<double> GetHighBGTargetAsync(long timeMills, string? specProfile = null, CancellationToken ct = default);

    /// <summary>
    /// Returns the low and high BG targets in mg/dL at the given time from a single resolution.
    /// </summary>
    Task<(double Low, double High)> GetBGTargetRangeAsync(long timeMills, string? specProfile = null, CancellationToken ct = default);

    /// <summary>
    /// As <see cref="GetBGTargetRangeAsync"/>, but null when no schedule gives a range at that time
    /// in place of the defaults.
    /// </summary>
    Task<(double Low, double High)?> FindBGTargetRangeAsync(long timeMills, string? specProfile = null, CancellationToken ct = default);

    /// <summary>
    /// The schedule entry in effect at the given time, whose range <see cref="FindBGTargetRangeAsync"/>
    /// returns and whose very-low, tight-high and very-high boundaries it carries; null when no schedule
    /// gives one.
    /// </summary>
    Task<TargetRangeEntry?> FindBGTargetEntryAsync(long timeMills, string? specProfile = null, CancellationToken ct = default);

    /// <summary>
    /// The first instant after <paramref name="at"/> at which <see cref="FindBGTargetEntryAsync"/> can give
    /// another entry with no write: where the schedule changes entry in local time, or where the profile
    /// activation, the stored version or the timezone it is read with changes. At most a day ahead, which
    /// is returned when nothing changes before it.
    /// </summary>
    Task<DateTime> BGTargetHoldsUntilAsync(DateTime at, CancellationToken ct = default);

    /// <summary>
    /// The target range schedule in force at the given time for a report window, in local time. It is
    /// read as the resolvers read it, from the permanent activation in force with temporary ones left
    /// out: its snapshot's targets, shifted by its timeshift, or with no snapshot the stored profile's
    /// version. Null when that has no targets.
    /// </summary>
    Task<TargetRangeSchedule?> FindPermanentScheduleAsync(long timeMills, CancellationToken ct = default);
}
