using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;
using Nocturne.Widget.Contracts.Helpers;

namespace Nocturne.Widget.Contracts.Live;

/// <summary>How the word of a loop card is colored.</summary>
public enum LoopCardTone
{
    /// <summary>There is no word.</summary>
    None,

    /// <summary>The loop runs closed.</summary>
    Good,

    /// <summary>The loop runs open, or is late.</summary>
    Warning,

    /// <summary>The loop is urgently late, or its cycle failed.</summary>
    Urgent,
}

/// <summary>What a loop card says about the newest cycle of a loop, now.</summary>
/// <param name="Word">The state of the loop. Empty when the mode of a cycle that enacted nothing is not known.</param>
/// <param name="Tone">The color of <paramref name="Word"/>.</param>
/// <param name="AgeMills">How long ago the cycle ran, in milliseconds.</param>
/// <param name="Iob">The insulin on board of the cycle, or null when it reported none or is stale.</param>
/// <param name="EventualBg">The eventual glucose of the cycle in mg/dL, or null when it reported none or is stale.</param>
public sealed record LoopCard(string Word, LoopCardTone Tone, long AgeMills, double? Iob, double? EventualBg)
{
    /// <summary>
    /// The card of <paramref name="page"/>, or null when it has no cycle. The cycle is aged by the server's clock of
    /// <paramref name="summary"/>, and by <paramref name="localNow"/> only while there is no summary.
    /// </summary>
    public static LoopCard? Of(LoopPage page, SummarySnapshot? summary, DateTimeOffset localNow)
    {
        if (page.Cycle is not { } cycle)
            return null;

        var age = (summary?.ServerNowMills ?? localNow.ToUnixTimeMilliseconds()) - cycle.Mills;
        var (word, tone) = StateOf(cycle, age, summary?.Summary.Loop);
        var stale = TimeAgoHelper.IsStaleMilliseconds(age);
        return new LoopCard(word, tone, age, stale ? null : cycle.Iob, stale ? null : cycle.EventualBg);
    }

    private static (string Word, LoopCardTone Tone) StateOf(ApsSnapshot cycle, long age, V4LoopStatus? served)
    {
        if (Failed(cycle, served))
            return ("Error", LoopCardTone.Urgent);

        var (lateAfter, urgentAfter) = Limits(served);
        if (age >= lateAfter)
            return ("Not recent", age >= urgentAfter ? LoopCardTone.Urgent : LoopCardTone.Warning);

        return cycle.ClosedLoop switch
        {
            true => ("Looping", LoopCardTone.Good),
            false => ("Open loop", LoopCardTone.Warning),
            null when cycle.Enacted => ("Looping", LoopCardTone.Good),
            null => ("", LoopCardTone.None),
        };
    }

    /// <summary>
    /// Whether <paramref name="cycle"/> failed, by its own status, since the summary can hold another cycle. For the
    /// same cycle the server's word counts too: a newer server can know a failure that this client does not.
    /// </summary>
    private static bool Failed(ApsSnapshot cycle, V4LoopStatus? served) =>
        ApsStoredColumns.LoopFailure(cycle.LoopJson) is not null
        || (served is { Failure: not null } && served.CycleMills == cycle.Mills);

    /// <summary>
    /// The ages the server calls late. The summary can hold another cycle than the page, so the limits are taken as
    /// ages, not as instants. It has none for a cycle of more than some hours, and an older server sends none.
    /// </summary>
    private static (long LateAfter, long UrgentAfter) Limits(V4LoopStatus? served) =>
        served is { CycleMills: > 0 } loop && loop.WarnFromMills > loop.CycleMills && loop.UrgentFromMills > loop.CycleMills
            ? (loop.WarnFromMills - loop.CycleMills, loop.UrgentFromMills - loop.CycleMills)
            : (LoopConstants.LateAfterMinutes * 60_000L, LoopConstants.UrgentAfterMinutes * 60_000L);
}
