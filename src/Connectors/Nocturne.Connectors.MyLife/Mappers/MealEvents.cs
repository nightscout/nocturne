using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Handlers;
using Nocturne.Connectors.MyLife.Models;

namespace Nocturne.Connectors.MyLife.Mappers;

/// <summary>
/// The boluses and carb entries whose carbs a sync decides. Which of them stores the carbs of a meal depends on the
/// events within two minutes, and what those store on the events beside them in turn. So a run of them, each within
/// two minutes of the next, is decided as a whole when one of them is new or gone, whatever part of it an earlier
/// sync stored.
/// </summary>
internal static class MealEvents
{
    private const long Window = MyLifeTimeConstants.CarbSuppressionWindowMs * 10_000L;

    /// <param name="events">The events of the month to publish. A run belongs to the month of its first event.</param>
    /// <param name="earlier">The events of the month before, when it was read.</param>
    /// <param name="later">The events of the month after, when it was read.</param>
    /// <param name="touched">Whether an event is one this sync stores or deletes.</param>
    /// <param name="readFrom">The first instant the sync read, in the ticks of an event.</param>
    /// <param name="readTo">The first instant after what it read.</param>
    /// <returns>
    /// The live events to decide. One with a neighbour that may not have been read is left as it is stored.
    /// </returns>
    internal static List<MyLifeEvent> ToDecide(
        IReadOnlyCollection<MyLifeEvent> events,
        IReadOnlyCollection<MyLifeEvent> earlier,
        IReadOnlyCollection<MyLifeEvent> later,
        Func<MyLifeEvent, bool> touched,
        long readFrom,
        long readTo)
    {
        var ofMonth = events.ToHashSet<MyLifeEvent>(ReferenceEqualityComparer.Instance);
        var decided = new List<MyLifeEvent>();
        var run = new List<MyLifeEvent>();
        foreach (var ev in earlier.Concat(events).Concat(later)
            .Where(ev => BolusHandler.IsBolus(ev) || ev.EventTypeId == MyLifeEventType.CarbCorrection)
            .OrderBy(ev => ev.EventDateTime))
        {
            if (run.Count > 0 && ev.EventDateTime - run[^1].EventDateTime > Window)
                EndRun();
            run.Add(ev);
        }

        EndRun();
        return decided;

        void EndRun()
        {
            if (run.Count > 0 && ofMonth.Contains(run[0]) && run.Any(touched))
            {
                decided.AddRange(run.Where(ev =>
                    !ev.Deleted && ev.EventDateTime - Window >= readFrom && ev.EventDateTime + Window < readTo));
            }

            run.Clear();
        }
    }
}
