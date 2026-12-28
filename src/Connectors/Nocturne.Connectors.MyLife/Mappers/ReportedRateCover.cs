using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Handlers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.MyLife.Mappers;

/// <summary>
///     Finds the basal amounts (event 22) of time for which the pump also reported a rate (event 17). The two report
///     one delivery, and the rate is the exact one.
/// </summary>
/// <remarks>
///     As far as is known, a pump that an algorithm drives reports each rate it sets, beside the amounts it delivered,
///     and both come in one month without covering the same time when the pump or its mode changed in that month.
///     No capture of such a month exists, so this follows from what the events say: a rate holds until the next one,
///     readable or not, and for at most <see cref="TempBasal.MaxDuration"/>, as readers take any record with no end.
///     A rate that cannot be read covers nothing, since the amounts then say more than it does.
///     After a change back to amounts, the last rate therefore still hides up to a day of them. No event is known to
///     show that change, and it is not known whether both kinds of event of one pump carry the same device id.
/// </remarks>
internal static class ReportedRateCover
{
    internal static HashSet<MyLifeEvent> AmountsOf(IEnumerable<MyLifeEvent> events)
    {
        var covered = new HashSet<MyLifeEvent>();
        long? coveredUntil = null;

        // Of two rates at one instant a readable one counts, and it covers an amount of that instant.
        var ordered = events
            .Where(ev => !ev.Deleted && ev.EventTypeId is MyLifeEventType.Basal or MyLifeEventType.BasalRate)
            .OrderBy(ev => ev.EventDateTime)
            .ThenBy(ev => ev.EventTypeId == MyLifeEventType.Basal)
            .ThenBy(ev => ev.EventTypeId == MyLifeEventType.BasalRate && BasalRateHandler.RateOf(ev) is not null);

        foreach (var ev in ordered)
        {
            if (ev.EventTypeId == MyLifeEventType.BasalRate)
                coveredUntil = BasalRateHandler.RateOf(ev) is null
                    ? null
                    : ev.EventDateTime + TempBasal.MaxDuration.Ticks;
            else if (ev.EventDateTime < coveredUntil)
                covered.Add(ev);
        }

        return covered;
    }
}
