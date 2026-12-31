using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>
///     Takes the insulin sensitivities and glucose targets out of a pump's settings when their unit is not known: Glooko
///     named none, or a value is one that no pump takes in the unit it named. The size of a value never names the unit.
/// </summary>
internal static class GlookoProfileGlucose
{
    /// <summary>22.2 mmol/L read as mg/dL. No mg/dL target is this low, and no mmol/L target higher.</summary>
    private const double HighestMmolTargetAsMgdl = 22.2;

    /// <summary>The highest target in mg/dL, which is 22.2 mmol/L.</summary>
    private const double HighestTargetMgdl = 400;

    /// <summary>The highest sensitivity a pump takes, in mg/dL per unit.</summary>
    private const double HighestSensitivityMgdl = 600;

    /// <summary>A limit in mmol/L can come out up to this much over the same limit in mg/dL.</summary>
    private const double Rounding = 0.5;

    /// <summary>
    ///     The profiles to store, and the ids of those that lost their sensitivities and targets. A profile that holds
    ///     nothing else is left out.
    /// </summary>
    public static (List<Profile> Profiles, IReadOnlySet<string> WithoutGlucose) KeepKnown(IEnumerable<Profile> mapped)
    {
        var profiles = new List<Profile>();
        var withoutGlucose = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in mapped)
        {
            if (profile.Store.Values.All(IsKnown))
            {
                profiles.Add(profile);
                continue;
            }

            withoutGlucose.Add(profile.Id!);
            foreach (var program in profile.Store.Values)
                (program.Sens, program.TargetLow, program.TargetHigh) = ([], [], []);
            if (profile.Store.Values.Any(program => program.Basal.Count > 0 || program.CarbRatio.Count > 0))
                profiles.Add(profile);
        }

        return (profiles, withoutGlucose);
    }

    private static bool IsKnown(ProfileData program)
    {
        var targets = program.TargetLow.Concat(program.TargetHigh).ToList();
        if (targets.Count == 0 && program.Sens.Count == 0)
            return true;

        return GlucoseUnits.Parse(program.Units) is { } unit
            && targets.All(target => GlucoseUnits.ToMgdl(target.Value, unit) is > HighestMmolTargetAsMgdl and <= HighestTargetMgdl + Rounding)
            && program.Sens.All(sens => GlucoseUnits.ToMgdl(sens.Value, unit) <= HighestSensitivityMgdl + Rounding);
    }
}
