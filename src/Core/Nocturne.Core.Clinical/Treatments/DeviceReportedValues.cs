using Nocturne.Core.Contracts.V4.Repositories;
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
/// all choose through <see cref="DeviceReadings.At"/>, and every APS reading is built by
/// <see cref="DeviceReading.FromAps"/>, so the status pill, alerts, the chart and
/// <c>/api/v4/summary</c> cannot disagree about which IOB or COB holds at an instant.
/// </para>
/// <para>
/// IOB and COB are chosen apart, each as Nightscout does. A device status gives one IOB: its APS
/// snapshot's, else its pump snapshot's, the two tied together by <see cref="DeviceReading.CorrelationId"/>;
/// a pump snapshot tied to no APS snapshot reporting an IOB stands as a status of its own.
/// Of those, a Loop IOB beats any other, and among the rest the one with the latest IOB time
/// (<see cref="DeviceReading.IobMills"/>, a pump's being its status time) wins. A pump reports no COB, so
/// COB takes the APS snapshot that reports a COB with the latest COB time (<see cref="DeviceReading.CobMills"/>),
/// and drops it once that time is more than <see cref="CobRecencyThresholdMs"/> before the instant. A tie
/// goes to the later status. The window reaches <see cref="RecencyThresholdMs"/> back from the instant by
/// status time, and past it only for a live reading, the newest instant, where a snapshot stamped up to
/// <see cref="DeviceClockSkew.ToleranceMs"/> later is the device's clock running ahead of the server's.
/// At an instant already past, a later snapshot is later data.
/// </para>
/// <para>
/// A live reading has no recency limit: the device's latest IOB and COB hold however old they are, as
/// the latest glucose reading does, rather than giving way to the calculation once the loop goes quiet
/// (a phone left behind). The calculation cannot reproduce the loop's model, and reporting it as the
/// current IOB or COB presents an estimate, which can run far from what the loop last said, as the loop's.
/// The reading's time says how old it is. A site with no device IOB or COB still gets the calculation,
/// and a past instant (the chart, replay, reports) keeps the windows above.
/// </para>
/// <para>
/// An IOB or COB the device gave no time for is dated by its status: an IOB by <see cref="DeviceReading.IobTime"/>
/// and a COB by <see cref="ApsStoredColumns.DeviceCob(double?, long, ApsCobFacts)"/>. A value with no time is no
/// newer than the status that carried it. Nightscout 15.0.9 dates an undated COB the same way
/// (<c>lib/client-core/devicestatus/cob.js</c>).
/// NIGHTSCOUT-COMPAT: Nightscout 15.0.9 dates an undated IOB with <c>moment(undefined)</c>, the time of the request
/// (<c>lib/plugins/iob.js</c>, <c>fromDeviceStatus</c>), so an undated IOB from an old status sorts as the newest
/// and looks current.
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

    /// <summary>The snapshots that count at <paramref name="at"/>, inclusive at both ends; a live reading's reaches back without limit.</summary>
    public static (long From, long To) Window(long at, bool live) =>
        (live ? long.MinValue : at - RecencyThresholdMs, live ? at + DeviceClockSkew.ToleranceMs : at);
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
/// <param name="IobMills">When the device computed the IOB; null when the snapshot does not say, and <paramref name="Mills"/> stands.</param>
/// <param name="Activity">The insulin activity the device reported with its IOB; null when it reported none.</param>
/// <param name="CobMills">When the device computed the COB; null when the snapshot does not say, and <paramref name="Mills"/> stands.</param>
/// <param name="CorrelationId">Shared by the APS and pump snapshots of one device status.</param>
public readonly record struct DeviceReading(
    long Mills,
    DeviceSource Source,
    double? Iob,
    double? Cob = null,
    double? BolusIob = null,
    double? BasalIob = null,
    string? Name = null,
    string? Device = null,
    long? IobMills = null,
    double? Activity = null,
    long? CobMills = null,
    Guid? CorrelationId = null)
{
    /// <summary>The <see cref="Name"/> of a Loop snapshot.</summary>
    public const string LoopName = "Loop";

    /// <summary>The <see cref="Name"/> of an OpenAPS, AAPS or Trio snapshot.</summary>
    public const string OpenApsName = "OpenAPS";

    /// <summary>
    /// An APS snapshot's reading, its COB and the time it was computed chosen by
    /// <see cref="ApsStoredColumns.DeviceCob(double?, long, ApsCobFacts)"/>: the one place an APS reading is built.
    /// </summary>
    public static DeviceReading FromAps(ApsIobCobPoint point)
    {
        var mills = point.Timestamp.ToMills();
        var cob = ApsStoredColumns.DeviceCob(point.Cob, mills, point.CobFacts);
        return new DeviceReading(
            mills, DeviceSource.Aps, point.Iob, cob?.Cob, point.BolusIob, point.BasalIob,
            point.CobFacts.Algorithm == AidAlgorithm.Loop ? LoopName : OpenApsName,
            point.Device, point.IobMills, point.IobActivity, cob?.Mills, point.CorrelationId);
    }

    /// <summary>When the IOB holds from: <see cref="IobMills"/>, else the status time, as <see cref="DeviceReportedValues"/> states.</summary>
    public long IobTime => IobMills ?? Mills;

    /// <summary>When the COB holds from: <see cref="CobMills"/>, which <see cref="FromAps"/> always sets for a reading with a COB, else the status time.</summary>
    public long CobTime => CobMills ?? Mills;

    public static DeviceReading FromPump(PumpIobPoint point) =>
        new(point.Timestamp.ToMills(), DeviceSource.Pump, point.Iob ?? point.BolusIob, BolusIob: point.BolusIob,
            Name: "Pump", Device: point.Device, CorrelationId: point.CorrelationId);
}

/// <summary>The device readings that hold at one instant, each null where the calculation holds instead.</summary>
public readonly record struct DeviceIobCob(DeviceReading? Iob, DeviceReading? Cob);

/// <summary>
/// The APS and pump snapshots of a span, from which <see cref="At"/> chooses the device values that
/// hold at an instant by the rule <see cref="DeviceReportedValues"/> states.
/// </summary>
public sealed class DeviceReadings
{
    private const int MaxSnapshotsInWindow = 500;

    private readonly DeviceReading[] _aps;
    private readonly DeviceReading[] _pump;

    public DeviceReadings(IEnumerable<DeviceReading> aps, IEnumerable<DeviceReading> pump)
    {
        _aps = [.. aps.OrderBy(r => r.Mills)];
        _pump = [.. pump.OrderBy(r => r.Mills)];
    }

    public static DeviceReadings Of(IEnumerable<ApsIobCobPoint>? aps, IEnumerable<PumpIobPoint>? pump) =>
        new((aps ?? []).Select(DeviceReading.FromAps), (pump ?? []).Select(DeviceReading.FromPump));

    /// <summary>
    /// The device values that hold at <paramref name="at"/>, read from the snapshots of its window; a null
    /// <paramref name="pump"/> reads no pump snapshots.
    /// </summary>
    internal static async Task<DeviceIobCob> ReadAtAsync(
        IApsSnapshotRepository aps, IPumpSnapshotRepository? pump, long at, bool live, CancellationToken ct)
    {
        var (from, to) = DeviceReportedValues.Window(at, live);
        DateTime? fromTime = from == long.MinValue ? null : from.ToUtcDateTime();
        var toTime = to.ToUtcDateTime();

        var apsSnapshots = await aps.GetAsync(
            from: fromTime, to: toTime, device: null, source: null,
            limit: MaxSnapshotsInWindow, offset: 0, descending: true, ct: ct);
        var pumpSnapshots = pump is null
            ? []
            : await pump.GetAsync(
                from: fromTime, to: toTime, device: null, source: null,
                limit: MaxSnapshotsInWindow, offset: 0, descending: true, ct: ct);

        return Of(
            apsSnapshots.Select(ApsStoredColumns.IobCobPoint),
            pumpSnapshots.Select(PumpIobPoint.Of))
            .At(at, live);
    }

    /// <param name="live">Whether <paramref name="at"/> is the newest instant, which admits device clock skew.</param>
    public DeviceIobCob At(long at, bool live)
    {
        var (from, to) = DeviceReportedValues.Window(at, live);
        return new DeviceIobCob(NewestIob(from, to), NewestCob(_aps, from, to, at, live));
    }

    private DeviceReading? NewestIob(long from, long to)
    {
        int apsFrom = FirstAtOrAfter(_aps, from), apsTo = FirstAfter(_aps, to);
        DeviceReading? newest = null;
        var pumpTo = FirstAfter(_pump, to);
        for (var i = FirstAtOrAfter(_pump, from); i < pumpTo; i++)
        {
            if (_pump[i].Iob is not null && !ApsReportsIobOf(_pump[i].CorrelationId, apsFrom, apsTo))
                newest = LaterIob(newest, _pump[i]);
        }

        DeviceReading? loop = null;
        for (var i = apsFrom; i < apsTo; i++)
        {
            if (_aps[i].Iob is null)
                continue;
            newest = LaterIob(newest, _aps[i]);
            if (_aps[i].Name == DeviceReading.LoopName)
                loop = LaterIob(loop, _aps[i]);
        }
        return loop ?? newest;
    }

    private bool ApsReportsIobOf(Guid? correlationId, int apsFrom, int apsTo)
    {
        if (correlationId is not { } id || id == Guid.Empty)
            return false;

        for (var i = apsFrom; i < apsTo; i++)
        {
            if (_aps[i].CorrelationId == id && _aps[i].Iob is not null)
                return true;
        }
        return false;
    }

    private static DeviceReading LaterIob(DeviceReading? best, DeviceReading reading) =>
        best is { } current && (current.IobTime, current.Mills).CompareTo((reading.IobTime, reading.Mills)) > 0
            ? current
            : reading;

    private static DeviceReading? NewestCob(DeviceReading[] readings, long from, long to, long at, bool live)
    {
        DeviceReading? best = null;
        var end = FirstAfter(readings, to);
        for (var i = FirstAtOrAfter(readings, from); i < end; i++)
        {
            if (readings[i].Cob is not null && (best is null || readings[i].CobTime >= best.Value.CobTime))
                best = readings[i];
        }
        return best is { } found && (live || at - found.CobTime <= DeviceReportedValues.CobRecencyThresholdMs) ? found : null;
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
