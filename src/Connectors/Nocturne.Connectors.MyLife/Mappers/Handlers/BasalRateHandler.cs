using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.MyLife.Mappers.Constants;
using Nocturne.Connectors.MyLife.Mappers.Helpers;
using Nocturne.Connectors.MyLife.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Connectors.MyLife.Mappers.Handlers;

/// <summary>
///     Handler for MyLife BasalRate events (event ID 17) - Pump program basal rate changes.
///     These events report the current basal rate being delivered by the pump.
///     The IsTempBasalRate flag indicates if this is an algorithm-adjusted rate (CamAPS).
///     Produces TempBasal records.
/// </summary>
internal sealed class BasalRateHandler : IMyLifeStateSpanHandler
{
    public bool CanHandleStateSpan(MyLifeEvent ev)
    {
        return ev.EventTypeId == MyLifeEventType.BasalRate;
    }

    public IEnumerable<TempBasal> HandleStateSpan(MyLifeEvent ev, MyLifeContext context)
    {
        // The pump changed its rate here even when the new one cannot be read, so the record before it ends.
        var rate = RateOf(ev);

        // IsTempBasalRate = true is an algorithm adjustment (CamAPS), otherwise the rate comes from
        // a program that a person set (ManualProgramRates) or from the pump's programmed schedule. A
        // zero rate is still a rate on every path: CamAPS commands 0 U/h whenever it wants to withhold
        // basal, and a program or a profile segment can be set at 0 U/h.
        // Neither is a suspension - mylife reports that as its own PumpSuspend/PumpResume event pair,
        // which DeviceEventHandler maps.
        var program = context.ManualProgramRates.GetValueOrDefault(ev);
        var origin = IsMarkedTemporary(ev) ? TempBasalOrigin.Algorithm
            : program is not null ? TempBasalOrigin.Manual
            : TempBasalOrigin.Scheduled;

        var tempBasal = MyLifeStateSpanFactory.CreateTempBasal(ev, rate, origin);
        tempBasal.ReportedPercent = program?.ReportedPercent;
        return [tempBasal];
    }

    /// <summary>The rate in U/h, or null when it cannot be read.</summary>
    internal static double? RateOf(MyLifeEvent ev) =>
        MyLifeMapperHelpers.TryGetInfoDouble(
            MyLifeMapperHelpers.ParseInfo(ev.InformationFromDevice), MyLifeJsonKeys.BasalRate, out var reported)
            ? ReportedBasalRate.Known(reported)
            : null;

    internal static bool IsMarkedTemporary(MyLifeEvent ev) =>
        MyLifeMapperHelpers.TryGetInfoBool(
            MyLifeMapperHelpers.ParseInfo(ev.InformationFromDevice), MyLifeJsonKeys.IsTempBasalRate);
}
