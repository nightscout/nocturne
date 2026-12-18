using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Tandem.Configurations;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Tandem.Mappers;

/// <summary>
/// Maps Tandem user-mode change events (exercise start and stop) into <see cref="StateSpan"/>
/// records by pairing each start with its matching stop within the processed window. Mirrors
/// <c>tconnectsync</c>'s <c>process_user_mode.py</c>; an unmatched start is left open (no end), and a
/// start followed by another start ends at it.
/// Control-IQ Sleep-mode events are tracked only to close out an open Exercise span on a
/// "Stop All"; they no longer produce their own span because <c>StateSpanCategory.Sleep</c> was
/// removed (sleep data lives in the sleep_sessions tables, sourced from wearables/health
/// platforms — not from a pump activity mode).
/// </summary>
public sealed class TandemUserModeMapper(ILogger logger, TandemPumpClock clock, TandemPumpKey pump)
{
    private static readonly ConnectorLegacyIds LegacyIds = ConnectorLegacyIds.For<TandemConnectorConfiguration>();

    private static readonly string ExercisePrefix = LegacyIds.Of("usermode", "");

    private const string StartExercise = "Start Exercise";
    private const string StopExercise = "Stop Exercise";
    private const string StopAll = "Stop All";

    private readonly ILogger _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly TandemPumpClock _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    public List<StateSpan> Map(IEnumerable<TandemPumpEvent> events)
    {
        var ordered = events.OrderBy(e => (e.SequenceGroup, e.SeqNum)).ToList();
        var spans = new List<StateSpan>();

        TandemPumpEvent? exerciseStart = null;

        foreach (var ev in ordered)
        {
            var action = ev.EnumName("RequestedAction");
            switch (action)
            {
                case StartExercise:
                    if (exerciseStart != null)
                        spans.Add(BuildExercise(exerciseStart, ev, stoppedByTimer: false));
                    exerciseStart = ev;
                    break;
                case StopAll:
                case StopExercise:
                    if (exerciseStart != null)
                    {
                        spans.Add(BuildExercise(exerciseStart, ev, ev.EnumName("ExerciseStoppedByTimer") == "True"));
                        exerciseStart = null;
                    }
                    break;
            }
        }

        if (exerciseStart != null)
            spans.Add(BuildExercise(exerciseStart, null, stoppedByTimer: false));

        _logger.LogDebug("Mapped {Count} Tandem user-mode state spans", spans.Count);
        return spans;
    }

    /// <summary>
    /// Whether <paramref name="ev"/> starts or stops an exercise, so that no exercise before it is still running.
    /// </summary>
    public static bool ChangesExercise(TandemPumpEvent ev) =>
        ev.EnumName("RequestedAction") is StartExercise or StopExercise or StopAll;

    /// <summary>The id an exercise is stored under: its start event alone, while it runs and after it ends.</summary>
    public static string ExerciseId(TandemPumpKey pump, TandemPumpEvent start) =>
        LegacyIds.Of("usermode", TandemMapHelpers.EventKey(pump, start));

    /// <summary>Whether <paramref name="legacyId"/> is the id of an exercise of <paramref name="pump"/> (<see cref="ExerciseId"/>).</summary>
    public static bool IsExerciseOf(TandemPumpKey pump, string legacyId) =>
        legacyId.StartsWith(ExercisePrefix, StringComparison.Ordinal) && pump.Names(legacyId[ExercisePrefix.Length..]);

    private StateSpan BuildExercise(TandemPumpEvent start, TandemPumpEvent? end, bool stoppedByTimer)
    {
        var state = start.EnumName("ExerciseChoice") == "Timed" ? "Exercise (Timed)" : "Exercise";
        if (stoppedByTimer)
            state += " (Stopped by timer)";
        return new StateSpan
        {
            Category = StateSpanCategory.Exercise,
            State = state,
            StartTimestamp = _clock.ToUtc(start),
            EndTimestamp = end != null ? _clock.ToUtc(end) : null,
            OriginalId = ExerciseId(pump, start),
        };
    }
}
