namespace Nocturne.Core.Models.Analytics;

/// <summary>
/// How much of a period glucose covers now, how much it covered at the time, and the gaps: those still open and
/// those that late readings filled.
/// </summary>
public class GlucoseGapsReport
{
    /// <summary>The share of the period the stored readings cover (0-100); null when there are none.</summary>
    public double? CoverageNowPercent { get; set; }

    /// <summary>
    /// The share of the known part of the period (<see cref="KnownFromMills"/>, <see cref="NotKnown"/>) that readings
    /// covered at the time (0-100); null when no part of it is known.
    /// </summary>
    public double? CoverageAtTheTimePercent { get; set; }

    /// <summary>A reading that arrives more than this many minutes after its own time is late.</summary>
    public int LateAfterMinutes { get; set; }

    /// <summary>
    /// When the known part begins, if that is after the start of the period: before it no connection sent readings as
    /// they came, so what is stored was imported.
    /// </summary>
    public long? KnownFromMills { get; set; }

    /// <summary>Later stretches that are not known either, because only imported readings are stored for them.</summary>
    public List<GlucoseTimeSpan> NotKnown { get; set; } = [];

    /// <summary>Newest first.</summary>
    public List<GlucoseGap> Gaps { get; set; } = [];
}

public class GlucoseTimeSpan
{
    public long StartMills { get; set; }

    public long EndMills { get; set; }
}

/// <summary>A stretch with no glucose at the time.</summary>
public class GlucoseGap : GlucoseTimeSpan
{
    public double DurationMinutes { get; set; }

    /// <summary>When enough late readings were there to close the gap; null while it is open.</summary>
    public long? FilledAtMills { get; set; }

    /// <summary>The gap runs up to now, so <see cref="GlucoseTimeSpan.EndMills"/> is not its end.</summary>
    public bool Ongoing { get; set; }
}
