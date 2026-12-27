using System.Globalization;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Models;
using Nocturne.Connectors.Core.Utilities;

namespace Nocturne.Connectors.Glooko.Mappers;

/// <summary>
///     Maps the two SSV2 app-logged exercise feeds to <see cref="Activity"/> records:
///     <c>exercises</c> (camelCase, duration in <b>seconds</b>, numeric intensity) and
///     <c>cgm/exercise_events</c> (snake_case, duration in <b>minutes</b>, string intensity). Both are
///     normalized to a single Activity shape: duration in <b>minutes</b> (what <c>Activity.Duration</c>
///     expects) and intensity as a string. Records are keyed on their stable Glooko guid (raw-timestamp
///     hash fallback) via <see cref="Activity.Id"/> — the dedup key carried through to the StateSpan's
///     OriginalId — so re-correction upserts in place; soft-delete aware.
/// </summary>
public class GlookoActivityMapper(string connectorSource, GlookoTimeMapper timeMapper, ILogger logger)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<GlookoConnectorConfiguration>();

    private readonly string _connectorSource = connectorSource ?? throw new ArgumentNullException(nameof(connectorSource));
    private readonly GlookoTimeMapper _timeMapper = timeMapper ?? throw new ArgumentNullException(nameof(timeMapper));
    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <summary>
    /// Maps the SSV2 <c>exercises</c> feed (camelCase). <c>duration</c> is in seconds → normalized to
    /// minutes; <c>intensity</c> is numeric → stringified.
    /// </summary>
    public List<Activity> MapSsv2Exercises(IReadOnlyList<GlookoSsv2Exercise> exercises)
    {
        var results = new List<Activity>();

        foreach (var ex in ConnectorFaults.NonNullRecords(exercises, _logger, _connectorSource, "SSV2 exercise"))
        {
            try
            {
                if (ex.SoftDeleted) continue;

                var correctedTimestamp = _timeMapper.GetCorrectedGlookoTime(RawTime(ex));

                // Source duration is seconds; Activity.Duration is minutes.
                var durationMinutes = ex.Duration > 0 ? ex.Duration / 60.0 : (double?)null;
                var intensity = ex.Intensity?.ToString(CultureInfo.InvariantCulture);

                results.Add(BuildActivity(correctedTimestamp, IdOf(ex), ex.Name, durationMinutes, intensity));
            }
            catch (Exception e) when (ConnectorFaults.IsMalformedRecord(e))
            {
                _logger.LogWarning(e, "[{ConnectorSource}] Skipped malformed SSV2 exercise {Guid}", _connectorSource, ex.Guid);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} activities from SSV2 exercises feed", _connectorSource, results.Count);

        return results;
    }

    /// <summary>
    /// Maps the SSV2 <c>cgm/exercise_events</c> feed (snake_case). <c>duration</c> is already in minutes;
    /// <c>intensity</c> is a string ("light"/"moderate"/"vigorous"). Uses <c>display_time</c> (falling
    /// back to <c>event_time</c>). This feed carries no activity name.
    /// </summary>
    public List<Activity> MapSsv2ExerciseEvents(IReadOnlyList<GlookoSsv2ExerciseEvent> exerciseEvents)
    {
        var results = new List<Activity>();

        foreach (var ev in ConnectorFaults.NonNullRecords(exerciseEvents, _logger, _connectorSource, "SSV2 exercise event"))
        {
            try
            {
                if (ev.SoftDeleted) continue;

                var correctedTimestamp = _timeMapper.GetCorrectedGlookoTime(RawTime(ev));

                // Source duration is already minutes — no conversion.
                var durationMinutes = ev.Duration > 0 ? ev.Duration : (double?)null;

                results.Add(BuildActivity(correctedTimestamp, IdOf(ev), name: null, durationMinutes, ev.Intensity));
            }
            catch (Exception e) when (ConnectorFaults.IsMalformedRecord(e))
            {
                _logger.LogWarning(e, "[{ConnectorSource}] Skipped malformed SSV2 exercise event {Guid}", _connectorSource, ev.Guid);
            }
        }

        _logger.LogInformation(
            "[{ConnectorSource}] Transformed {Count} activities from SSV2 exercise_events feed", _connectorSource, results.Count);

        return results;
    }

    /// <summary>The ids of the activities whose exercises Glooko deleted.</summary>
    public IReadOnlySet<string> DeletedIds(IReadOnlyList<GlookoSsv2Exercise> exercises) => GlookoDeletions.RowIds(exercises, IdOf);

    /// <inheritdoc cref="DeletedIds(IReadOnlyList{GlookoSsv2Exercise})"/>
    public IReadOnlySet<string> DeletedIds(IReadOnlyList<GlookoSsv2ExerciseEvent> exerciseEvents) =>
        GlookoDeletions.RowIds(exerciseEvents, IdOf);

    /// <inheritdoc cref="GlookoDeletions.UnsettledFrom{T}"/>
    public DateTime? UnsettledFrom(IEnumerable<GlookoSsv2Exercise?> exercises) => GlookoDeletions.UnsettledFrom(exercises, RawTime);

    /// <inheritdoc cref="GlookoDeletions.UnsettledFrom{T}"/>
    public DateTime? UnsettledFrom(IEnumerable<GlookoSsv2ExerciseEvent?> exerciseEvents) =>
        GlookoDeletions.UnsettledFrom(exerciseEvents, RawTime);

    private DateTime RawTime(GlookoSsv2Exercise exercise) => _timeMapper.GetRawGlookoDate(exercise.Timestamp ?? string.Empty, null);

    // display_time wins over event_time: GetRawGlookoDate prefers its second arg when present.
    private DateTime RawTime(GlookoSsv2ExerciseEvent exercise) =>
        _timeMapper.GetRawGlookoDate(exercise.EventTime ?? string.Empty, exercise.DisplayTime);

    private string IdOf(GlookoSsv2Exercise exercise) =>
        !string.IsNullOrEmpty(exercise.Guid)
            ? LegacyIds.Of("exercise", exercise.Guid)
            : LegacyIds.Hashed("ssv2_exercise", RawTime(exercise).Ticks, $"name:{exercise.Name}_dur:{exercise.Duration}");

    private string IdOf(GlookoSsv2ExerciseEvent exercise) =>
        !string.IsNullOrEmpty(exercise.Guid)
            ? LegacyIds.Of("exercise_event", exercise.Guid)
            : LegacyIds.Hashed("ssv2_exercise_event", RawTime(exercise).Ticks, $"dur:{exercise.Duration}_int:{exercise.Intensity}");

    private Activity BuildActivity(
        DateTime timestamp, string legacyId, string? name, double? durationMinutes, string? intensity) =>
        new()
        {
            // Id is the stable dedup key: it flows through to the StateSpan's OriginalId on publish.
            Id = legacyId,
            Mills = timestamp.ToMills(),
            // "exercise" maps to StateSpanCategory.Exercise; the specific activity name is kept in Name.
            Type = "exercise",
            Name = name,
            Duration = durationMinutes,
            Intensity = intensity,
            EnteredBy = _connectorSource,
        };
}
