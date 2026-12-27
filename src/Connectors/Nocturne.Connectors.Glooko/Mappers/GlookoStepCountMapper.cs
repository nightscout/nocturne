using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>
///     Maps the SSV2 <c>validic/routines</c> feed (daily activity summary) to <see cref="StepCount"/> records.
///     <c>steps</c> is the day's total step count (a fractional double, rounded to an int). Each record is an
///     absolute daily total, so <see cref="StepCount.Source"/> is flagged with bit 0 (absolute-total) rather
///     than a delta. Keyed on the stable Glooko guid via a deterministic GUID <see cref="StepCount.Id"/> so
///     re-syncs upsert in place; soft-delete aware; zero/empty step records skipped.
/// </summary>
public class GlookoStepCountMapper(string connectorSource, GlookoTimeMapper timeMapper, ILogger logger)
{
    /// <summary>xDrip source bitmask: bit 0 set ⇒ the metric is an absolute total (not a delta).</summary>
    private const int AbsoluteTotalSource = 1;

    private readonly string _connectorSource = connectorSource ?? throw new ArgumentNullException(nameof(connectorSource));
    private readonly GlookoTimeMapper _timeMapper = timeMapper ?? throw new ArgumentNullException(nameof(timeMapper));
    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public List<StepCount> MapSsv2Routines(IReadOnlyList<GlookoSsv2Routine> routines)
    {
        var results = new List<StepCount>();

        foreach (var r in ConnectorFaults.NonNullRecords(routines, _logger, _connectorSource, "SSV2 routine"))
        {
            try
            {
                if (r.SoftDeleted || r.Steps is not > 0) continue;

                var correctedTimestamp = _timeMapper.GetCorrectedGlookoTime(RawTime(r));

                var steps = Whole(r);
                if (steps <= 0) continue;

                results.Add(new StepCount
                {
                    Id = IdOf(r),
                    Timestamp = correctedTimestamp,
                    Metric = steps,
                    Source = AbsoluteTotalSource,
                    Device = _connectorSource,
                    EnteredBy = _connectorSource,
                });
            }
            catch (Exception ex) when (ConnectorFaults.IsMalformedRecord(ex))
            {
                _logger.LogWarning(ex, "[{ConnectorSource}] Skipped malformed SSV2 routine {Guid}", _connectorSource, r.Guid);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} step counts from SSV2 validic/routines feed", _connectorSource, results.Count);

        return results;
    }

    /// <summary>The ids of the step counts whose routines Glooko deleted.</summary>
    public IReadOnlySet<string> DeletedIds(IReadOnlyList<GlookoSsv2Routine> routines) => GlookoDeletions.RowIds(routines, IdOf);

    /// <inheritdoc cref="GlookoDeletions.UnsettledFrom{T}"/>
    public DateTime? UnsettledFrom(IEnumerable<GlookoSsv2Routine?> routines) => GlookoDeletions.UnsettledFrom(routines, RawTime);

    private DateTime RawTime(GlookoSsv2Routine routine) => _timeMapper.GetRawGlookoDate(routine.Timestamp ?? string.Empty, null);

    private static int Whole(GlookoSsv2Routine routine) => (int)Math.Round(routine.Steps ?? 0, MidpointRounding.AwayFromZero);

    private string IdOf(GlookoSsv2Routine routine) =>
        GlookoHealthIds.Derive(
            "ssv2_routine",
            !string.IsNullOrEmpty(routine.Guid) ? routine.Guid : $"ssv2_routine:{RawTime(routine).Ticks}:{Whole(routine)}").ToString();
}
