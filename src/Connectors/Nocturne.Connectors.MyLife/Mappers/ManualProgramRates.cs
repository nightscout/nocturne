using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Handlers;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.MyLife.Mappers;

/// <summary>
///     Finds the rates that the pump reported without the temporary mark, and the amounts, while a temp basal program
///     that a person set was running.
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
///     An amount can hold time from before the program, or of two rates, so one that is not the program's rate does
///     not show a stop. Only the schedule's amount from before the program does. An amount never carries the mark,
///     so one after a marked rate says nothing about it.
/// </remarks>
internal static class ManualProgramRates
{
    /// <summary>Floating-point noise guard, in U/h.</summary>
    private const double RateTolerance = 0.005;

    /// <returns>Each event of a program, with the record of that program.</returns>
    internal static Dictionary<MyLifeEvent, TempBasal> Of(IEnumerable<MyLifeEvent> events)
    {
        var ofPrograms = new Dictionary<MyLifeEvent, TempBasal>();
        TempBasal? program = null;
        var markedSinceStart = false;
        double? scheduleRate = null;

        // A program comes before a rate of the same instant, which is the first the pump reported under it.
        var ordered = events
            .Where(ev => !ev.Deleted && ev.EventTypeId
                is MyLifeEventType.TempBasal or MyLifeEventType.BasalRate or MyLifeEventType.Basal)
            .OrderBy(ev => ev.EventDateTime)
            .ThenBy(ev => ev.EventTypeId != MyLifeEventType.TempBasal);

        foreach (var ev in ordered)
        {
            if (ev.EventTypeId == MyLifeEventType.TempBasal)
            {
                program = TempBasalHandler.ProgramOf(ev);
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
            if (program is null || !(at < program.EndTimestamp))
            {
                program = null;
                scheduleRate = rate;
                continue;
            }

            var atStart = at == program.StartTimestamp;
            var isProgramRate = program.Rate is { } programRate && IsSameRate(rate, programRate);
            var isNotTheSchedule = atStart || scheduleRate is not { } before || !IsSameRate(rate, before);
            var isOfProgram = (isAmount || atStart || !markedSinceStart)
                && (isProgramRate || ((isAmount || program.Rate is null) && isNotTheSchedule));

            if (isOfProgram)
            {
                ofPrograms.Add(ev, program);
            }
            else if (!atStart)
            {
                program = null;
                scheduleRate = rate;
            }
        }

        return ofPrograms;
    }

    private static bool IsSameRate(double a, double b) => Math.Abs(a - b) <= RateTolerance;
}
