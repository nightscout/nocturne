using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Handlers;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.MyLife.Mappers;

/// <summary>
///     Finds the origin of the basal that the pump reported without the temporary mark: set by a person when a temp
///     basal program of theirs was running, otherwise scheduled.
/// </summary>
/// <remarks>
///     mylife sends no event when a person stops a program early, but the pump then reports its schedule again. Three
///     rates show that. A program that names its rate delivers no other one, and a program set as a percentage does
///     not give the rate the schedule had before it. After a marked rate, an unmarked one means that no temporary
///     rate is in force, whether the mark was the algorithm's or the program's. From such a rate on, the program
///     counts as stopped. Every other unmarked rate inside the program counts as the program's: a new schedule
///     segment changes the rate of a percentage.
///     Two cases stay open, because the mapper does not know the profile. A program stopped in another schedule
///     segment than it started in is not seen to stop, so the schedule counts as set by the person until a rate that
///     shows the stop, or the program's end. A percentage of a new segment can equal the schedule rate before the
///     program, and then counts as a stop.
///     A basal amount follows the same rule, with the rate that <see cref="BasalAmountHandler"/> takes from it. The
///     rates of the month are read for it too, but no amount says anything about a rate: beside rates it only
///     confirms the delivery.
/// </remarks>
internal static class ManualProgramRates
{
    /// <summary>Floating-point noise guard, in U/h.</summary>
    private const double RateTolerance = 0.005;

    /// <summary>Whether the rule reads the event, so that a later month needs it as context.</summary>
    internal static bool Reads(MyLifeEvent ev) =>
        ev.EventTypeId is MyLifeEventType.TempBasal or MyLifeEventType.BasalRate or MyLifeEventType.Basal;

    /// <param name="programsUnseenBefore">
    ///     Set when the events before these could not be read: until then, a program from before them can still run.
    ///     Basal it can have set gets <see cref="TempBasalOrigin.Inferred"/>, which claims neither the schedule nor a
    ///     person, and which the comparison with the profile does not change to the algorithm's.
    /// </param>
    /// <returns>The origin of each unmarked rate and amount that is not known to be scheduled.</returns>
    internal static Dictionary<MyLifeEvent, TempBasalOrigin> Of(
        IEnumerable<MyLifeEvent> events, DateTime? programsUnseenBefore)
    {
        // The order of the type ids puts a program before a rate of the same instant, which is the first the pump
        // reported under it.
        var ordered = events
            .Where(ev => !ev.Deleted && Reads(ev))
            .OrderBy(ev => ev.EventDateTime)
            .ThenBy(ev => ev.EventTypeId)
            .ToList();

        var origins = Judge(ordered.Where(ev => ev.EventTypeId != MyLifeEventType.Basal), programsUnseenBefore);
        foreach (var (ev, origin) in Judge(ordered, programsUnseenBefore))
        {
            if (ev.EventTypeId == MyLifeEventType.Basal)
                origins[ev] = origin;
        }

        return origins;
    }

    private static Dictionary<MyLifeEvent, TempBasalOrigin> Judge(
        IEnumerable<MyLifeEvent> ordered, DateTime? programsUnseenBefore)
    {
        var origins = new Dictionary<MyLifeEvent, TempBasalOrigin>();
        TempBasal? program = null;
        var unseenUntil = programsUnseenBefore;
        var markedSinceStart = false;
        double? scheduleRate = null;

        foreach (var ev in ordered)
        {
            if (ev.EventTypeId == MyLifeEventType.TempBasal)
            {
                program = TempBasalHandler.ProgramOf(ev);
                unseenUntil = null;
                markedSinceStart = false;
                continue;
            }

            var isAmount = ev.EventTypeId == MyLifeEventType.Basal;
            if (!isAmount && BasalRateHandler.IsMarkedTemporary(ev))
            {
                markedSinceStart = true;
                continue;
            }

            if ((isAmount ? BasalAmountHandler.RateOf(ev) : BasalRateHandler.RateOf(ev)) is not { } rate)
                continue;

            var at = MyLifeMapperHelpers.FromInstantTicks(ev.EventDateTime).UtcDateTime;
            if (at < unseenUntil && !markedSinceStart)
            {
                origins[ev] = TempBasalOrigin.Inferred;
                continue;
            }

            if (program is null || !(at < program.EndTimestamp))
            {
                program = null;
                scheduleRate = rate;
                continue;
            }

            var atStart = at == program.StartTimestamp;
            var isOfProgram = (atStart || !markedSinceStart)
                && (program.Rate is { } programRate
                    ? IsSameRate(rate, programRate)
                    : atStart || scheduleRate is not { } before || !IsSameRate(rate, before));

            if (isOfProgram)
            {
                origins[ev] = TempBasalOrigin.Manual;
            }
            else if (!atStart)
            {
                program = null;
                scheduleRate = rate;
            }
        }

        return origins;
    }

    private static bool IsSameRate(double a, double b) => Math.Abs(a - b) <= RateTolerance;
}
