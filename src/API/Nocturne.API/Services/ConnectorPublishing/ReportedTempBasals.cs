using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.ConnectorPublishing;

/// <summary>
/// How a connector's temp basals are stored: their programmed rate, origin, automatic flag and origin
/// evidence, which each follow from the record's start.
/// </summary>
internal static class ReportedTempBasals
{
    /// <summary>Floating-point noise guard. Real pump precision is ≥0.025 U/hr; algorithm-driven adjustments differ by far more.</summary>
    private const double RateTolerance = 0.005;

    /// <summary>
    /// Connectors that flatten algorithm-driven adjustments (e.g. Tandem Control-IQ via Glooko's
    /// ScheduledBasal stream) emit <see cref="TempBasalOrigin.Scheduled"/> records whose
    /// <see cref="TempBasal.Rate"/> reflects what the pump actually delivered, not the user's
    /// programmed basal profile. Compare each Scheduled record's rate against the resolved
    /// schedule rate; when they diverge, reclassify as <see cref="TempBasalOrigin.Algorithm"/>
    /// so downstream chart code emits the correct overlay. In either case, overwrite
    /// <see cref="TempBasal.ScheduledRate"/> with the resolved programmed rate (some connectors
    /// copy Rate into ScheduledRate, which makes the chart's reference line track the algorithm).
    /// A record with no schedule in force at its start is left as it is. A record that comes with no
    /// origin evidence is the source's statement (<see cref="TempBasalOriginEvidence.Reported"/>), and a reported
    /// origin carries its automatic flag. Other evidence is kept, so
    /// <see cref="Infrastructure.Data.Services.TempBasalOriginCorroborator"/> still judges a default.
    /// </summary>
    /// <returns>How many records were reclassified.</returns>
    public static async Task<int> SettleAsync(
        IBasalRateResolver basalRates, List<TempBasal> records, CancellationToken cancellationToken)
    {
        var reclassified = await ReclassifyAsync(basalRates, records, cancellationToken);

        foreach (var record in records)
        {
            record.OriginEvidence ??= TempBasalOriginEvidence.Reported;
            if (record.OriginEvidence is TempBasalOriginEvidence.Reported)
                record.AdditionalProperties = TempBasalAutomaticFlag.Keep(
                    record.AdditionalProperties, TempBasalAutomaticFlag.Of(record.Origin));
        }

        return reclassified;
    }

    private static async Task<int> ReclassifyAsync(
        IBasalRateResolver basalRates, List<TempBasal> records, CancellationToken cancellationToken)
    {
        var scheduledRecords = records
            .Where(r => r.Origin == TempBasalOrigin.Scheduled)
            .ToList();
        if (scheduledRecords.Count == 0) return 0;

        var minMills = scheduledRecords.Min(r => r.StartMills);
        var maxMills = scheduledRecords.Max(r => r.StartMills);

        // The range is half-open, and the last record's own start has to fall inside it.
        var resolve = await basalRates.BuildResolverAsync(minMills, maxMills + 1, cancellationToken);

        var reclassified = 0;
        foreach (var record in scheduledRecords)
        {
            if (resolve(record.StartMills) is not { } programmedRate)
                continue;

            record.ScheduledRate = programmedRate;

            if (record.Rate is { } rate && Math.Abs(rate - programmedRate) > RateTolerance)
            {
                record.Origin = TempBasalOrigin.Algorithm;
                reclassified++;
            }
        }

        return reclassified;
    }
}
