using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models.Sleep.Report;

/// <summary>
/// Pre-wake glucose trend in the final 2 hours before the session ended.
/// Null on the report when fewer than 4 CGM readings exist in the window.
/// Negative DeltaBg indicates a declining pre-wake trend (no dawn rise).
/// </summary>
public class SleepDawnPhenomenon
{
    public DateTime WindowStart { get; set; }
    public DateTime WindowEnd { get; set; }
    public int TroughBg { get; set; }
    public int PeakBg { get; set; }
    /// <summary>The side of the sensor's range <see cref="TroughBg"/> was past, so it is a stand-in; null when it was measured.</summary>
    public SensorRangeSide? TroughOutsideSensorRange { get; set; }
    /// <summary>As <see cref="TroughOutsideSensorRange"/>, for <see cref="PeakBg"/>.</summary>
    public SensorRangeSide? PeakOutsideSensorRange { get; set; }
    /// <summary>The change is taken from or to a stand-in, so <see cref="DeltaBg"/> and the rate are estimates.</summary>
    public bool ChangeIsEstimate { get; set; }
    /// <summary>Peak minus trough. Negative means glucose declined in the pre-wake window.</summary>
    public int DeltaBg { get; set; }
    /// <summary>Rate of change from trough to peak in mg/dL per hour. Negative = declining.</summary>
    public double RateOfClimbPerHour { get; set; }
}
