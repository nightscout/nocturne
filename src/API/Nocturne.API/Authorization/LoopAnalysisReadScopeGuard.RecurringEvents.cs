using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.API.Authorization;

/// <summary>
/// The Recurring events page. Every rule reads glucose and the doses, carbs or exercise around it,
/// and each occurrence places them in time, so without <c>glucose.read</c> and
/// <c>treatments.read</c> none of it is served; the counts alone would say where lows, meals and
/// boluses fell. A long high's site day is read off device events, so it needs <c>devices.read</c>
/// as well; without it the controller reads no site change, and the breakdown falls back to time of day.
/// </summary>
internal static partial class LoopAnalysisReadScopeGuard
{
    /// <summary>The Recurring events the caller's scopes withhold, as <see cref="WithheldDailyProfile"/> is for the Daily profile.</summary>
    public static HashSet<LoopAnalysisSeries> WithheldRecurringEvents(IReadOnlySet<string> grantedScopes)
    {
        var withheld = new HashSet<LoopAnalysisSeries>();
        Withhold(
            withheld,
            !AnalyticsReadScopes.Allows(grantedScopes, Scope.GlucoseRead)
                || !AnalyticsReadScopes.Allows(grantedScopes, Scope.TreatmentsRead),
            LoopAnalysisSeries.RecurringEvents);
        Withhold(withheld, !AnalyticsReadScopes.Allows(grantedScopes, Scope.DevicesRead), LoopAnalysisSeries.RecurringEventSiteDays);
        return withheld;
    }

    /// <summary>
    /// A site-day breakdown goes with the site days: its buckets are site days. The controller reads
    /// no site change for such a caller, so this guards a response built some other way.
    /// </summary>
    private static void NarrowRecurringEvents(LoopAnalysisResponse response, HashSet<LoopAnalysisSeries> withheld)
    {
        var report = (RecurringEventsReport)response;
        if (withheld.Contains(LoopAnalysisSeries.RecurringEvents))
        {
            report.Primary = null;
            report.Comparison = null;
            return;
        }
        if (!withheld.Contains(LoopAnalysisSeries.RecurringEventSiteDays))
            return;
        foreach (var range in new[] { report.Primary, report.Comparison })
        {
            foreach (var result in range?.Events ?? [])
            {
                foreach (var occurrence in result.Occurrences)
                    occurrence.SiteDay = null;
                if (result.Breakdown?.Kind == RecurringEventBreakdownKind.SiteDay)
                    result.Breakdown = null;
            }
        }
    }
}
