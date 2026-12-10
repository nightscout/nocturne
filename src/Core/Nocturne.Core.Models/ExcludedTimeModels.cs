namespace Nocturne.Core.Models;

/// <summary>
/// The time in a period, up to now, that statistics leave out: the <see cref="StateSpanCategory.DataExclusion"/>
/// spans of every state clipped to the period, with overlapping spans counted once.
/// </summary>
public class ExcludedTimeSummary
{
    /// <summary>The minutes left out, to one decimal place.</summary>
    public double Minutes { get; set; }

    /// <summary>The separate periods left out, after overlapping and touching spans are joined.</summary>
    public int Periods { get; set; }
}
