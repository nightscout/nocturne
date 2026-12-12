using Microsoft.Extensions.Logging;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>
///     Places a pump's bolus settings in the profile store the basal programs were mapped into.
/// </summary>
/// <remarks>
///     A bolus profile named like a basal program belongs to it (pumps whose personal profiles bundle
///     basal and bolus settings). A pump that keeps one global bolus profile (Omnipod 5 names it
///     "Profile") names no basal program, so its settings go to every basal program, into the schedules
///     that are empty. No schedule is ever filled from anything but the pump's own bolus profile.
/// </remarks>
internal static class GlookoBolusProfiles
{
    public static void Apply(
        Dictionary<string, ProfileData> store,
        IReadOnlyDictionary<string, ProfileData> bolusProfiles,
        ILogger logger,
        string connectorSource)
    {
        var unmatched = new List<KeyValuePair<string, ProfileData>>();

        foreach (var bolus in bolusProfiles)
        {
            if (store.TryGetValue(bolus.Key, out var basalProgram))
                Fill(bolus.Value, basalProgram);
            else
                unmatched.Add(bolus);
        }

        if (unmatched.Count == 1 && store.Count > 0)
        {
            var filled = store.Values.Count(basalProgram => Fill(unmatched[0].Value, basalProgram));

            if (filled == 0)
                logger.LogDebug(
                    "[{ConnectorSource}] Bolus profile '{BolusProfile}' names no basal program and filled nothing: every basal program already has its schedules",
                    connectorSource, unmatched[0].Key);
            else
                logger.LogDebug(
                    "[{ConnectorSource}] Bolus profile '{BolusProfile}' names no basal program: filled {Count} of {Total} basal program(s)",
                    connectorSource, unmatched[0].Key, filled, store.Count);
            return;
        }

        if (unmatched.Count > 0 && store.Count > 0)
            logger.LogInformation(
                "[{ConnectorSource}] {Count} bolus profile(s) name no basal program and cannot be assigned to one: kept as their own entries",
                connectorSource, unmatched.Count);

        foreach (var bolus in unmatched)
            store[bolus.Key] = bolus.Value;
    }

    private static bool Fill(ProfileData from, ProfileData to)
    {
        var filled = false;
        if (to.Sens.Count == 0 && from.Sens.Count > 0)
        {
            to.Sens = [.. from.Sens];
            filled = true;
        }
        if (to.CarbRatio.Count == 0 && from.CarbRatio.Count > 0)
        {
            to.CarbRatio = [.. from.CarbRatio];
            filled = true;
        }
        if (to.TargetLow.Count == 0 && from.TargetLow.Count > 0)
        {
            to.TargetLow = [.. from.TargetLow];
            filled = true;
        }
        if (to.TargetHigh.Count == 0 && from.TargetHigh.Count > 0)
        {
            to.TargetHigh = [.. from.TargetHigh];
            filled = true;
        }
        return filled;
    }
}
