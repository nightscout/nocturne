using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Treatments;

/// <summary>
/// Shared rules for preferring device-reported IOB/COB over locally-computed values.
/// </summary>
/// <remarks>
/// <para>
/// An AID system (Loop, OpenAPS, AAPS, Trio) uploads the IOB and COB it acted on, and a pump reports
/// its own active insulin. Nocturne's own curve is an approximation of those, so where a recent
/// device value exists it is the better answer and every display path should agree on which one
/// that is. <see cref="IobCalculator"/>, <see cref="CobCalculator"/> and <see cref="IobCobSeries"/>
/// all choose through <see cref="DeviceReadings.At"/>, and every COB reading is built by
/// <see cref="DeviceReading.FromAps"/>, so the status pill, alerts, the chart and
/// <c>/api/v4/summary</c> cannot disagree about which COB holds at an instant.
/// </para>
/// <para>
/// IOB and COB are chosen apart. IOB takes the first source that reports it, the APS snapshot, then
/// the pump snapshot, then the calculation; a pump reports no COB, so COB reads the APS snapshots and
/// then the calculation. Of each source only the newest snapshot in the window counts, except for COB:
/// it takes the snapshot that reports a COB with the latest COB time
/// (<see cref="DeviceReading.CobMills"/>), and drops it once that time is more than
/// <see cref="CobRecencyThresholdMs"/> before the instant, as Nightscout does. The window reaches
/// <see cref="RecencyThresholdMs"/> back from the instant, and past it only for a live reading, the
/// newest instant, where a snapshot stamped up to <see cref="DeviceClockSkew.ToleranceMs"/> later is
/// the device's clock running ahead of the server's.
/// At an instant already past, a later snapshot is later data.
/// </para>
/// </remarks>
public static class DeviceReportedValues
{
    /// <summary>
    /// How old a device snapshot may be and still be preferred over a locally-computed value.
    /// </summary>
    public const long RecencyThresholdMs = 30 * 60 * 1000;

    /// <summary>
    /// How old a device COB may be, measured from when the device computed it, and still be preferred
    /// over the calculation.
    /// </summary>
    public const long CobRecencyThresholdMs = 10 * 60 * 1000;

    /// <summary>The snapshots that count at <paramref name="at"/>, inclusive at both ends.</summary>
    public static (long From, long To) Window(long at, bool live) =>
        (at - RecencyThresholdMs, live ? at + DeviceClockSkew.ToleranceMs : at);
}

/// <summary>Which device a reported value came from.</summary>
public enum DeviceSource
{
    Aps,
    Pump,
}

/// <summary>One device snapshot's IOB and COB, as <see cref="DeviceReadings"/> chooses between them.</summary>
/// <param name="Iob">The total IOB the device reported; for a pump, its bolus IOB when it reports no total.</param>
/// <param name="Name">The source name a result reports, e.g. "Loop", "OpenAPS" or "Pump".</param>
/// <param name="Device">The device that uploaded the snapshot.</param>
/// <param name="Activity">The insulin activity the device reported with its IOB; null when it reported none.</param>
/// <param name="ReadingMills">When the device computed the IOB; null when the snapshot does not say, and <paramref name="Mills"/> stands.</param>
/// <param name="CobMills">When the device computed the COB; null when the snapshot does not say, and <paramref name="Mills"/> stands.</param>
public readonly record struct DeviceReading(
    long Mills,
    DeviceSource Source,
    double? Iob,
    double? Cob = null,
    double? BolusIob = null,
    double? BasalIob = null,
    string? Name = null,
    string? Device = null,
    long? ReadingMills = null,
    double? Activity = null,
    long? CobMills = null)
{
    /// <summary>The <see cref="Name"/> of a Loop snapshot.</summary>
    public const string LoopName = "Loop";

    /// <summary>The <see cref="Name"/> of an OpenAPS, AAPS or Trio snapshot.</summary>
    public const string OpenApsName = "OpenAPS";

    /// <summary>
    /// An APS snapshot's reading, its COB and the time it was computed chosen by
    /// <see cref="ApsStoredColumns.DeviceCob(double?, long, ApsCobFacts)"/>: the one place a COB reading is built.
    /// </summary>
    public static DeviceReading FromAps(ApsIobCobPoint point)
    {
        var mills = point.Timestamp.ToMills();
        var cob = ApsStoredColumns.DeviceCob(point.Cob, mills, point.CobFacts);
        return new DeviceReading(
            mills, DeviceSource.Aps, point.Iob, cob?.Cob,
            Name: point.CobFacts.Algorithm == AidAlgorithm.Loop ? LoopName : OpenApsName,
            CobMills: cob?.Mills);
    }

    public static DeviceReading FromPump(PumpIobPoint point) =>
        new(point.Timestamp.ToMills(), DeviceSource.Pump, point.Iob ?? point.BolusIob, BolusIob: point.BolusIob, Name: "Pump");
}

/// <summary>The device readings that hold at one instant, each null where the calculation holds instead.</summary>
public readonly record struct DeviceIobCob(DeviceReading? Iob, DeviceReading? Cob);

/// <summary>
/// The APS and pump snapshots of a span, from which <see cref="At"/> chooses the device values that
/// hold at an instant by the rule <see cref="DeviceReportedValues"/> states.
/// </summary>
public sealed class DeviceReadings
{
    private readonly DeviceReading[] _aps;
    private readonly DeviceReading[] _pump;

    public DeviceReadings(IEnumerable<DeviceReading> aps, IEnumerable<DeviceReading> pump)
    {
        _aps = [.. aps.OrderBy(r => r.Mills)];
        _pump = [.. pump.OrderBy(r => r.Mills)];
    }

    public static DeviceReadings Of(IEnumerable<ApsIobCobPoint>? aps, IEnumerable<PumpIobPoint>? pump) =>
        new((aps ?? []).Select(DeviceReading.FromAps), (pump ?? []).Select(DeviceReading.FromPump));

    /// <param name="live">Whether <paramref name="at"/> is the newest instant, which admits device clock skew.</param>
    public DeviceIobCob At(long at, bool live)
    {
        var (from, to) = DeviceReportedValues.Window(at, live);
        var aps = Newest(_aps, from, to);
        var pump = Newest(_pump, from, to);

        DeviceReading? iob = aps?.Iob is not null ? aps : pump?.Iob is not null ? pump : null;
        DeviceReading? cob = NewestCob(_aps, from, to, at);
        return new DeviceIobCob(iob, cob);
    }

    private static DeviceReading? NewestCob(DeviceReading[] readings, long from, long to, long at)
    {
        DeviceReading? best = null;
        var end = FirstAfter(readings, to);
        for (var i = FirstAtOrAfter(readings, from); i < end; i++)
        {
            if (readings[i].Cob is not null && (best is null || CobMillsOf(readings[i]) >= CobMillsOf(best.Value)))
                best = readings[i];
        }
        return best is { } found && at - CobMillsOf(found) <= DeviceReportedValues.CobRecencyThresholdMs ? found : null;
    }

    private static long CobMillsOf(DeviceReading reading) => reading.CobMills ?? reading.Mills;

    private static DeviceReading? Newest(DeviceReading[] readings, long from, long to)
    {
        var after = FirstAfter(readings, to);
        return after > 0 && readings[after - 1].Mills >= from ? readings[after - 1] : null;
    }

    private static int FirstAfter(DeviceReading[] readings, long mills)
    {
        int lo = 0, hi = readings.Length;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (readings[mid].Mills <= mills)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    private static int FirstAtOrAfter(DeviceReading[] readings, long mills)
    {
        int lo = 0, hi = readings.Length;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (readings[mid].Mills < mills)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }
}
