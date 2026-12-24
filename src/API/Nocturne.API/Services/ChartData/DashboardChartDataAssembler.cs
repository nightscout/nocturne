using Nocturne.Core.Models;

namespace Nocturne.API.Services.ChartData;

/// <summary>
/// Assembles a <see cref="DashboardChartData"/> DTO by copying fields from a fully-populated
/// <see cref="ChartDataContext"/> after all pipeline stages have run.
/// </summary>
/// <seealso cref="IChartDataAssembler"/>
internal sealed class DashboardChartDataAssembler : IChartDataAssembler
{
    public DashboardChartData Assemble(ChartDataContext context)
    {
        return new DashboardChartData
        {
            IobSeries = context.IobSeries,
            CobSeries = context.CobSeries,
            IobMissingSettings = context.IobSeries.Any(point => point.Value is null) ? [MissingTherapySetting.InsulinActionTime] : null,
            BasalSeries = context.BasalSeries,
            DefaultBasalRate = context.DefaultBasalRate,
            MaxBasalRate = context.MaxBasalRate,
            MinIob = context.MinIob,
            MaxIob = context.MaxIob,
            MaxCob = context.MaxCob,
            CobMissingSettings = context.CobMissingSettings,
            GlucoseData = context.GlucoseData,
            GlucoseGapLimitMinutes = context.GlucoseGapLimitMinutes,
            InvalidGlucoseData = context.InvalidGlucoseData,
            Thresholds = context.Thresholds,
            BolusMarkers = context.BolusMarkers,
            CarbMarkers = context.CarbMarkers,
            DeviceEventMarkers = context.DeviceEventMarkers,
            BasalInjectionMarkers = context.BasalInjectionMarkers,
            BgCheckMarkers = context.BgCheckMarkers,
            PumpModeSpans = context.PumpModeSpans,
            ProfileSpans = context.ProfileSpans,
            OverrideSpans = context.OverrideSpans,
            TemporaryTargetSpans = context.TemporaryTargetSpans,
            ActivitySpans = context.ActivitySpans,
            DataExclusionSpans = context.DataExclusionSpans,
            TempBasalSpans = context.TempBasalSpans,
            BasalDeliverySpans = context.BasalDeliverySpans,
            LastPumpSyncMills = context.LastPumpSyncMills,
            SystemEventMarkers = context.SystemEventMarkers,
            TrackerMarkers = context.TrackerMarkers,
            HeartRateSeries = context.HeartRateSeries,
            StepSeries = context.StepSeries,
            FluidMarkers = context.FluidMarkers,
        };
    }
}
