namespace Nocturne.Core.Models;

/// <summary>
/// How long a <see cref="StateSpan"/> stored with no end can still be running. Some sources never send the end of an
/// exercise or of a pump connection problem, so past this time nobody knows whether it still runs. A span with an end
/// runs to that end, however long. The limit is of the category, whatever the span's state, which is the source's text.
/// </summary>
public static class StateSpanLongestRun
{
    /// <summary>The longest run of every category that has one.</summary>
    public static readonly TimeSpan Duration = TimeSpan.FromHours(24);

    /// <summary>
    /// The longest run of an open span of <paramref name="category"/>. Null when it has none: an illness, a trip, a
    /// disabled loop or an indefinite override can last for weeks, so it runs until something ends it.
    /// </summary>
    public static TimeSpan? Of(StateSpanCategory category) => category switch
    {
        StateSpanCategory.Exercise or StateSpanCategory.PumpConnectivity => Duration,
        _ => null,
    };
}
