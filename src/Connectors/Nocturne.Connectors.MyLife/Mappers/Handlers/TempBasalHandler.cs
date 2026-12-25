using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.MyLife.Mappers.Handlers;

/// <summary>
///     Handler for MyLife TempBasal events (event ID 4) - Temporary basal rate program.
///     These events represent user-initiated temporary basal programs (not algorithm-adjusted).
///     Produces TempBasal records.
/// </summary>
internal sealed class TempBasalHandler : IMyLifeStateSpanHandler
{
    public bool CanHandleStateSpan(MyLifeEvent ev)
    {
        return ev.EventTypeId == MyLifeEventType.TempBasal;
    }

    public IEnumerable<TempBasal> HandleStateSpan(MyLifeEvent ev, MyLifeContext context) => [ProgramOf(ev)];

    /// <summary>The record of the program, with no end when the event gives no duration.</summary>
    internal static TempBasal ProgramOf(MyLifeEvent ev)
    {
        var info = MyLifeMapperHelpers.ParseInfo(ev.InformationFromDevice);

        // mylife counts from no delivery: 50 is half.
        double? percentage =
            MyLifeMapperHelpers.TryGetInfoDouble(info, MyLifeJsonKeys.Percentage, out var named) && named >= 0
                ? named
                : null;

        // A program can be set as a percentage with no absolute rate. What the percentage is relative to is not
        // known, so only 0 % gives a rate, and only when the event names no rate: one that cannot be read is unknown.
        double? rate = null;
        if (
            MyLifeMapperHelpers.TryGetInfoDouble(
                info,
                MyLifeJsonKeys.ValueInUperH,
                out var absoluteRate
            )
        )
            rate = ReportedBasalRate.Known(absoluteRate);
        else if (
            !MyLifeMapperHelpers.HoldsText(info, MyLifeJsonKeys.ValueInUperH)
            && percentage == 0
        )
            rate = 0;

        // TempBasal events (event ID 4) are user-initiated temporary basal programs, so the origin is
        // Manual whatever the rate. A 0 U/h or 0 % program is still a temp basal the user set, not a
        // suspension - mylife reports suspension as its own PumpSuspend/PumpResume event pair.
        var origin = TempBasalOrigin.Manual;

        var tempBasal = MyLifeStateSpanFactory.CreateTempBasal(ev, rate, origin);
        tempBasal.ReportedPercent = percentage - 100;

        // For user-initiated temp basals, we can calculate the end time
        // since the duration is explicit in the event
        if (
            MyLifeMapperHelpers.TryGetInfoDouble(
                info,
                MyLifeJsonKeys.Minutes,
                out var durationMinutes
            )
        )
        {
            tempBasal.EndTimestamp = tempBasal.StartTimestamp.AddMinutes(durationMinutes);
        }

        return tempBasal;
    }

    /// <summary>Whether the program gives a percentage and no rate, so that its rate is not one that could not be read.</summary>
    internal static bool GivesAPercentageAlone(MyLifeEvent ev) =>
        MyLifeMapperHelpers.ParseInfo(ev.InformationFromDevice) is var info
        && !MyLifeMapperHelpers.HoldsText(info, MyLifeJsonKeys.ValueInUperH)
        && MyLifeMapperHelpers.TryGetInfoDouble(info, MyLifeJsonKeys.Percentage, out var named) && named >= 0;

    /// <summary>Whether the program gives a rate in U/h that can be read. A 0 % program gives none.</summary>
    internal static bool NamesARate(MyLifeEvent ev) =>
        MyLifeMapperHelpers.TryGetInfoDouble(
            MyLifeMapperHelpers.ParseInfo(ev.InformationFromDevice), MyLifeJsonKeys.ValueInUperH, out var rate)
        && ReportedBasalRate.Known(rate) is not null;
}
