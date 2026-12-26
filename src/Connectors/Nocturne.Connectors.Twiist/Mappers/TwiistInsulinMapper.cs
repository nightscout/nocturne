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

    private static readonly TwiistUnnamedRecords<TwiistInsulinDose, Bolus> Unnamed = new(
        (start, place) => place == 1 ? LegacyIds.Of("bolus", start.Ticks) : LegacyIds.Of("bolus", start.Ticks, place),
        dose => (double)dose.Value!.Value,
        row => row.Insulin,
        row => ((IPersonEditable)row).HoldsEdit(nameof(Bolus.Insulin)));

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    /// Maps Twiist insulin doses to Bolus records, filtering to bolus-type doses only.
    /// </summary>
    /// <param name="doses">The doses.</param>
    /// <param name="stored">The rows held under <see cref="StoredIds"/>, by legacy id.</param>
    public IEnumerable<Bolus> MapBoluses(
        List<TwiistInsulinDose>? doses, IReadOnlyDictionary<string, Bolus>? stored = null) =>
        (doses ?? [])
            .Where(d => IsBolusDose(d.DoseType) && !string.IsNullOrEmpty(d.Identifier))
            .Select(d => (Record: d, Id: LegacyIds.Of("bolus", d.Identifier)))
            .Concat(UnnamedByStart(doses).SelectMany(sameStart =>
                Unnamed.Named(sameStart.Key, sameStart.Value, stored ?? new Dictionary<string, Bolus>())))
            .Select(d => ConvertBolus(d.Record, d.Id))
            .Where(b => b is { Insulin: > 0 })
            .Cast<Bolus>()
            .OrderBy(b => b.Mills)
            .ToList();

    /// <summary>The ids the boluses without an identifier can be stored under.</summary>
    public IReadOnlyList<string> StoredIds(List<TwiistInsulinDose>? doses) =>
        [.. UnnamedByStart(doses).SelectMany(sameStart => Unnamed.StoredIdsAt(sameStart.Key, sameStart.Value.Count))];

    /// <summary>The legacy ids of the boluses with an identifier that now give no insulin.</summary>
    public IReadOnlyList<string> BolusesOfNothing(List<TwiistInsulinDose>? doses) =>
        [.. (doses ?? []).Where(d => IsBolusDose(d.DoseType) && d.Value == 0 && !string.IsNullOrEmpty(d.Identifier))
            .Select(d => LegacyIds.Of("bolus", d.Identifier))];

    /// <summary>
    /// The boluses of <paramref name="doses"/>. <see cref="MapBoluses"/> leaves out one with no amount or no time.
    /// </summary>
    /// <remarks>
    /// No capture shows whether a bolus that still runs has an amount. One without an amount is therefore passed over until
    /// its end is past <paramref name="now"/>, or with no end for <see cref="LongestRun"/> from its start. A package
    /// holds the last hours again, so a later sync judges it.
    /// </remarks>
    public IReadOnlyList<FeedRecord> BolusRecords(List<TwiistInsulinDose>? doses, DateTime now) =>
    [
        .. (doses ?? []).Where(d => IsBolusDose(d.DoseType) && !CanStillRun(d, now)).Select(d => new FeedRecord(
            UnreadRecord.KeyOf("bolus", string.IsNullOrEmpty(d.Identifier) ? (d.StartDate ?? d.EndDate)?.ToUniversalTime().Ticks : d.Identifier),
            (d.StartDate ?? d.EndDate)?.ToUniversalTime(),
            IsUnread: d.Value is null or < 0 || (d.StartDate is null && d.Value > 0))),
    ];

    /// <summary>How long a bolus with no amount and no end is taken to run.</summary>
    internal static readonly TimeSpan LongestRun = TimeSpan.FromHours(1);

    private static bool CanStillRun(TwiistInsulinDose dose, DateTime now) =>
        dose is { Value: null, StartDate: { } start }
        && (dose.EndDate?.ToUniversalTime() ?? start.ToUniversalTime() + LongestRun) > now;

    /// <summary>
    /// What the history says of the stored boluses, or null when it says nothing: from its first bolus, since boluses can
    /// reach back less far than its other doses, to its last dose. <paramref name="mapped"/> are its boluses as
    /// <see cref="MapBoluses"/> names them. At a start time with a bolus that has no identifier and was not mapped, any
    /// stored one can be that bolus, so all of them are named.
    /// </summary>
    public SourceAnswer? AnswerOf(List<TwiistInsulinDose>? doses, IReadOnlyList<Bolus> mapped)
    {
        if (doses is null || doses.Exists(d => d.StartDate is null || string.IsNullOrEmpty(d.DoseType)))
            return null;

        var boluses = doses.Where(d => IsBolusDose(d.DoseType)).ToList();
        if (boluses.Count == 0)
            return null;

        var ids = mapped.Select(b => b.LegacyId!).ToHashSet(StringComparer.Ordinal);
        var byStart = UnnamedByStart(doses);
        var unread = boluses.Where(d => string.IsNullOrEmpty(d.Identifier) && d.Value is not > 0).Select(d => StartOf(d)!.Value)
            .Concat(byStart.Where(sameStart => Unnamed.StoredIdsAt(sameStart.Key, sameStart.Value.Count).Count(ids.Contains) < sameStart.Value.Count)
                .Select(sameStart => sameStart.Key))
            .Distinct();
        ids.UnionWith(boluses.Where(d => !string.IsNullOrEmpty(d.Identifier)).Select(d => LegacyIds.Of("bolus", d.Identifier)));
        ids.UnionWith(unread.SelectMany(start => Unnamed.StoredIdsAt(start, byStart.GetValueOrDefault(start)?.Count ?? 0)));
        return new SourceAnswer(boluses.Min(d => StartOf(d)!.Value), LastDose(doses)!.Value.AddMilliseconds(1), ids);
    }

    /// <summary>The start of the newest dose of any type.</summary>
    public static DateTime? LastDose(List<TwiistInsulinDose>? doses) => doses?.Max(StartOf);

    private static DateTime? StartOf(TwiistInsulinDose dose) => dose.StartDate?.ToUniversalTime();

    /// <summary>
    /// The boluses without an identifier. The pump gives one bolus at a time, so those alike in everything are one entry
    /// listed twice.
    /// </summary>
    private static Dictionary<DateTime, List<TwiistInsulinDose>> UnnamedByStart(List<TwiistInsulinDose>? doses) =>
        (doses ?? [])
            .Where(d => IsBolusDose(d.DoseType) && string.IsNullOrEmpty(d.Identifier) && d.Value is > 0 && StartOf(d) is not null)
            .GroupBy(d => StartOf(d)!.Value)
            .ToDictionary(
                sameStart => sameStart.Key,
                sameStart => sameStart.DistinctBy(d => (d.EndDate, d.Value)).OrderBy(d => d.EndDate).ToList());

    private Bolus? ConvertBolus(TwiistInsulinDose dose, string legacyId)
    {
        try
        {
            if (dose.StartDate == null || dose.Value == null)
                return null;

            return new Bolus
            {
                Timestamp = dose.StartDate.Value.ToUniversalTime(),
                LegacyId = legacyId,
                SyncIdentifier = legacyId,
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
