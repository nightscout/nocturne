using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Twiist.Configurations;
using Nocturne.Connectors.Twiist.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.Twiist.Mappers;

/// <summary>
/// Maps Twiist insulin dose history to V4 Bolus models.
/// Only bolus-type doses are mapped; basal/temp-basal/suspend/resume are skipped.
/// </summary>
public class TwiistInsulinMapper(ILogger logger)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<TwiistConnectorConfiguration>();

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    /// Maps Twiist insulin doses to Bolus records, filtering to bolus-type doses only.
    /// </summary>
    public IEnumerable<Bolus> MapBoluses(List<TwiistInsulinDose>? doses)
    {
        if (doses == null || doses.Count == 0) return [];

        return doses
            .Where(d => IsBolusDose(d.DoseType))
            .Select(d => ConvertBolus(d))
            .Where(b => b is { Insulin: > 0 })
            .Cast<Bolus>()
            .OrderBy(b => b.Mills)
            .ToList();
    }

    /// <summary>The legacy ids of the boluses with an identifier that now give no insulin.</summary>
    public IReadOnlyList<string> BolusesOfNothing(List<TwiistInsulinDose>? doses) =>
        [.. (doses ?? []).Where(d => IsBolusDose(d.DoseType) && d.Value == 0 && !string.IsNullOrEmpty(d.Identifier))
            .Select(d => LegacyIds.Of("bolus", d.Identifier))];

    /// <summary>
    /// The boluses of <paramref name="doses"/>. <see cref="MapBoluses"/> leaves out one with no amount or no time.
    /// </summary>
    /// <remarks>
    /// No capture shows whether a bolus that still runs has an amount. One without an amount is therefore passed over until
    /// its end is past <paramref name="now"/>, or with no such end for <see cref="LongestRun"/> from its start. A package
    /// holds the last hours again, so a later sync judges it.
    /// </remarks>
    public IReadOnlyList<FeedRecord> BolusRecords(List<TwiistInsulinDose>? doses, DateTime now) =>
    [
        .. (doses ?? []).Where(d => IsBolusDose(d.DoseType) && !CanStillRun(d, now)).Select(d => new FeedRecord(
            UnreadRecord.KeyOf("bolus", string.IsNullOrEmpty(d.Identifier) ? (d.StartDate ?? d.EndDate)?.ToUniversalTime().Ticks : d.Identifier),
            (d.StartDate ?? d.EndDate)?.ToUniversalTime(),
            IsUnread: d.Value is null or < 0 || (d.StartDate is null && d.Value > 0))),
    ];

    /// <summary>How long a bolus with no amount and no end that has passed is taken to run.</summary>
    internal static readonly TimeSpan LongestRun = TimeSpan.FromHours(1);

    private static bool CanStillRun(TwiistInsulinDose dose, DateTime now) =>
        dose is { Value: null, StartDate: { } start }
        && !(dose.EndDate?.ToUniversalTime() <= now)
        && now - start.ToUniversalTime() < LongestRun;

    private Bolus? ConvertBolus(TwiistInsulinDose dose)
    {
        try
        {
            if (dose.StartDate == null || dose.Value == null)
                return null;

            var timestamp = dose.StartDate.Value.ToUniversalTime();

            return new Bolus
            {
                Timestamp = timestamp,
                LegacyId = LegacyIds.Of("bolus", dose.Identifier ?? timestamp.Ticks.ToString()),
                // A time alone does not say that a dose of another amount is the same one.
                SyncIdentifier = string.IsNullOrEmpty(dose.Identifier) ? null : LegacyIds.Of("bolus", dose.Identifier),
                Device = DataSources.TwiistConnector,
                Insulin = (double)dose.Value,
                Programmed = (double)dose.Value,
                Delivered = (double)dose.Value,
                BolusType = BolusType.Normal,
                Kind = BolusKind.Manual,
            };
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Error converting Twiist insulin dose: {Identifier}", dose.Identifier);
            return null;
        }
        catch (FormatException ex)
        {
            _logger.LogWarning(ex, "Error converting Twiist insulin dose: {Identifier}", dose.Identifier);
            return null;
        }
        catch (OverflowException ex)
        {
            _logger.LogWarning(ex, "Error converting Twiist insulin dose: {Identifier}", dose.Identifier);
            return null;
        }
    }

    private static bool IsBolusDose(string? doseType)
    {
        if (string.IsNullOrEmpty(doseType))
            return false;

        return doseType.Equals("bolus", StringComparison.OrdinalIgnoreCase);
    }
}
