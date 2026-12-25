using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.ProfileActivations;

/// <summary>Whose reading of an activation's percentage and timeshift a scope follows.</summary>
public enum ScheduleReading
{
    /// <summary>AndroidAPS's: every activation applies both.</summary>
    Aaps,

    /// <summary>Nightscout 15.0.9's, which the v1 and v2 API follow.</summary>
    Nightscout,
}

/// <summary>
/// The <see cref="ScheduleReading"/> of the current scope: AAPS's unless <see cref="Configuration.ScheduleConventionFilter"/>
/// set Nightscout's for a v1 or v2 request. A cache of anything read through an activation's adjustment
/// keys by <see cref="Reading"/>.
/// </summary>
public sealed class ScheduleConvention
{
    public ScheduleReading Reading { get; set; } = ScheduleReading.Aaps;

    /// <summary>
    /// Runs <paramref name="read"/> under <paramref name="reading"/>, for a value that is stored and so must not
    /// depend on which API version wrote it. Nothing else may read in the scope meanwhile.
    /// </summary>
    public async Task<T> UnderAsync<T>(ScheduleReading reading, Func<Task<T>> read)
    {
        var own = Reading;
        Reading = reading;
        try
        {
            return await read();
        }
        finally
        {
            Reading = own;
        }
    }

    /// <summary>The percentage and timeshift the scope applies to <paramref name="activation"/>'s schedules.</summary>
    /// <remarks>
    /// Nightscout 15.0.9 (<c>lib/profilefunctions.js</c> <c>getValueByTime</c>) applies a
    /// <c>CircadianPercentageProfile</c> switch's percentage but reads its schedule unshifted, applies
    /// both to an AAPS 3.x switch carrying <c>profileJson</c> and a numeric percentage
    /// (<c>aapsSwitchAdjustment</c>), and neither to any other switch. A switch that was never a
    /// Nightscout treatment, so has no legacy id (recorded in Nocturne, uploaded through v4 or copied from
    /// another instance), has no Nightscout counterpart and applies both.
    /// </remarks>
    public CircadianAdjustment? AdjustmentOf(ProfileActivation activation)
    {
        var adjustment = CircadianAdjustment.Of(activation);
        if (Reading == ScheduleReading.Aaps || activation.LegacyId is null)
            return adjustment;

        if (StateSpanMetadataExtensions.IsTrue(
                activation.AdditionalProperties?.GetValueOrDefault(ProfileSpanMetadata.CircadianPercentageProfileKey)))
            return adjustment with { TimeshiftMs = 0 };

        var percentageUploaded = activation.AdditionalProperties?.ContainsKey(
            ProfileActivationLegacyFields.PercentageOmittedKey) != true;
        return activation.Snapshot is { HasSchedules: true } && percentageUploaded ? adjustment : null;
    }
}
