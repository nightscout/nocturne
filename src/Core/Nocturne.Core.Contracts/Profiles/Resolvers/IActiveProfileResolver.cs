using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Contracts.Profiles.Resolvers;

/// <summary>
/// The active profile at a point in time, and how its schedules are adjusted, as
/// <see cref="IProfileActivationResolver"/> resolves it.
/// </summary>
public interface IActiveProfileResolver
{
    /// <summary>
    /// Returns the name of the stored profile the activation applying at the given time names, or null
    /// if none applies. The store read then is <see cref="GetProfileNameAsync"/>.
    /// </summary>
    Task<string?> GetActiveProfileNameAsync(long timeMills, CancellationToken ct = default);

    /// <summary>
    /// Returns the name of the stored profile read at the given time: the one the activation applying
    /// then names, when the profile store in force holds it, else
    /// <see cref="GetDefaultProfileNameAsync"/>.
    /// </summary>
    Task<string> GetProfileNameAsync(long timeMills, CancellationToken ct = default);

    /// <summary>
    /// Returns the name of the default store of the profile store in force at the given time, or
    /// "Default" when there is no stored profile.
    /// </summary>
    Task<string> GetDefaultProfileNameAsync(long timeMills, CancellationToken ct = default);

    /// <summary>
    /// Returns the percentage and timeshift to apply to the active profile's schedules at the given
    /// time, or null when there are none to apply: no activation, or one whose schedules already
    /// have them applied.
    /// </summary>
    Task<CircadianAdjustment?> GetCircadianAdjustmentAsync(long timeMills, CancellationToken ct = default);

    /// <summary>
    /// Returns the schedules to read in place of the stored profile's at the given time, or null when
    /// they come from the store; see <see cref="ResolvedProfileActivation.Schedules"/>.
    /// </summary>
    Task<ProfileActivationSnapshot?> GetActiveSchedulesAsync(long timeMills, CancellationToken ct = default);

    /// <summary>
    /// Returns [fromMs, toMs) cut wherever the stored profile read (<see cref="GetProfileNameAsync"/>)
    /// or the activation applying changes, in chronological order without overlap or gap. An empty or
    /// inverted range is read as the instant <paramref name="fromMs"/>. Used by batch resolvers to avoid
    /// per-timestamp DB queries.
    /// </summary>
    Task<IReadOnlyList<ProfileSpan>> GetProfileSpansForRangeAsync(
        long fromMs, long toMs, CancellationToken ct = default);

    /// <summary>
    /// The store profile and the activation in force at each of <paramref name="timesMills"/>, in
    /// order, from one read of the activations spanning them.
    /// </summary>
    Task<IReadOnlyList<ActiveProfileAt>> GetActiveAtAsync(IReadOnlyList<long> timesMills, CancellationToken ct = default);

    /// <summary>
    /// The store profile and activation in force at <paramref name="timeMills"/> with temporary activations
    /// left out: the permanent one a temporary one runs over; see
    /// <see cref="IProfileActivationResolver.GetPermanentAtAsync"/>.
    /// </summary>
    Task<ActiveProfileAt> GetPermanentActiveAtAsync(long timeMills, CancellationToken ct = default);

    /// <summary>
    /// The insulin pharmacokinetic configuration the activation in force at each of
    /// <paramref name="timesMills"/> was uploaded with, in order, or null where it carried none (e.g. a
    /// non-AAPS source), from one read of the activations spanning them.
    /// </summary>
    Task<IReadOnlyList<TreatmentInsulinContext?>> GetActiveInsulinContextsAsync(
        IReadOnlyList<long> timesMills, CancellationToken ct = default);
}

/// <summary>The profile in force at a time: its store profile, and the activation that selects it, if any.</summary>
/// <param name="ProfileName">The store profile, the activation's or else the default one.</param>
/// <param name="Active">The activation in force, or null when none is and the default store is read.</param>
public sealed record ActiveProfileAt(string ProfileName, ResolvedProfileActivation? Active);

/// <summary>
/// A percentage and timeshift to apply to a profile's schedules, as <see cref="ScheduleShift"/> applies them.
/// </summary>
/// <remarks>
/// <para>
/// A stored percentage at or below 0 means no adjustment (100%) in every reader, so no reader
/// multiplies a basal by it or divides a sensitivity or carb ratio by it. The v4 API refuses a
/// percentage outside 30 to 250; only a v1 or v3 upload or a connector stores one at or below 0.
/// </para>
/// <para>
/// NIGHTSCOUT-COMPAT: v1, v2 and v3 output reads the same rule. Nightscout 15.0.9 agrees for a
/// switch that is not a <c>CircadianPercentageProfile</c>, whose percentage it ignores. For a
/// <c>CircadianPercentageProfile</c> switch it multiplies the basal by the percentage and divides the
/// sensitivity and carb ratio by it, so 0 gives a basal of 0 and an infinite sensitivity and carb
/// ratio. Nocturne's <c>/api/v1/properties</c>, Pebble, bolus wizard preview and the stored rate of a
/// percent temp basal read these resolvers, System.Text.Json cannot write an infinite value, a basal
/// of 0 from a stored 0 is not what the pump runs, and Trio's onboarding import of
/// <c>/api/v1/profile.json</c> aborts on a basal, sensitivity or carb ratio at or below 0, or a null one.
/// </para>
/// </remarks>
/// <param name="Percentage">Basal rate percentage (100 = no change), as stored.</param>
/// <param name="TimeshiftMs">Time shift in milliseconds applied to the schedule.</param>
public record CircadianAdjustment(double Percentage, long TimeshiftMs)
{
    /// <summary>The basal rate percentage to scale by: the stored one, or 100 when it is at or below 0.</summary>
    public double Percentage { get; } = Percentage > 0 ? Percentage : 100;

    /// <summary>The percentage and timeshift <paramref name="activation"/> names, the shift within one day.</summary>
    public static CircadianAdjustment Of(ProfileActivation activation) =>
        new(activation.Percentage, activation.TimeshiftMs % TimeSpan.MillisecondsPerDay);
}

/// <summary>
/// A stretch of time one stored profile is read over, under one profile activation or none, for batch
/// resolution.
/// </summary>
/// <param name="ProfileName">The stored profile read; see <see cref="IActiveProfileResolver.GetProfileNameAsync"/>.</param>
/// <param name="StartMills">The first Unix millisecond of the stretch.</param>
/// <param name="EndMills">The Unix millisecond the stretch stops before, or null when it runs to the end of the range read.</param>
/// <param name="Adjustment">The activation's percentage and timeshift, or null; see <see cref="IActiveProfileResolver.GetCircadianAdjustmentAsync"/>.</param>
/// <param name="Schedules">The schedules to read in place of the store's; see <see cref="ResolvedProfileActivation.Schedules"/>.</param>
/// <param name="AppliedAdjustment">
/// The activation's percentage and timeshift when <paramref name="Schedules"/> already has them applied
/// (<see cref="ProfileScheduleSource.CustomizedSnapshot"/>), so they are not in <paramref name="Adjustment"/>.
/// </param>
public record ProfileSpan(
    string ProfileName,
    long StartMills,
    long? EndMills,
    CircadianAdjustment? Adjustment,
    ProfileActivationSnapshot? Schedules = null,
    CircadianAdjustment? AppliedAdjustment = null);
