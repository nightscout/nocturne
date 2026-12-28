using Nocturne.API.Authorization;
using Nocturne.API.Models.Requests.V4;
using Nocturne.Core.Constants;
using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.LoopAnalysis;

namespace Nocturne.API.Services.Analytics;

/// <summary>A Loop Analysis request resolved against the tenant clock and the caller.</summary>
/// <param name="Filter">
/// Null when there is nothing to analyse: when <see cref="Zone"/> is null, since without a zone the
/// dates cannot be placed, and when <see cref="RangeOutsideHistory"/>.
/// </param>
/// <param name="Zone">The tenant's time zone; null when it has none to resolve.</param>
/// <param name="Reason">Why there is no zone; null when there is one.</param>
/// <param name="PrimaryRange">The range analysed; null without a zone.</param>
/// <param name="ComparisonRange">The range compared against; null without a zone, when none was asked for, and for a history-clamped caller.</param>
/// <param name="Masks">The masks left once those the caller may not use are dropped.</param>
/// <param name="IgnoredFilters">The query parameters the caller passed that were dropped or overridden.</param>
/// <param name="UnavailableFilters">The filters the caller's scopes do not allow.</param>
/// <param name="HistoryClamped">Whether the caller is history-clamped.</param>
/// <param name="RangeOutsideHistory">See <see cref="LoopAnalysisResponse.RangeOutsideHistory"/>.</param>
/// <param name="NarrowerThanHistoryWindow">See <see cref="LoopAnalysisResponse.NarrowerThanHistoryWindow"/>.</param>
internal sealed record LoopAnalysisRequest(
    LoopAnalysisFilter? Filter,
    TimeZoneInfo? Zone,
    TimeZoneUnavailableReason? Reason,
    LoopAnalysisResolvedRange? PrimaryRange,
    LoopAnalysisResolvedRange? ComparisonRange,
    LoopAnalysisMasks Masks,
    List<string> IgnoredFilters,
    List<LoopAnalysisUnavailableFilter> UnavailableFilters,
    bool HistoryClamped,
    bool RangeOutsideHistory = false,
    bool NarrowerThanHistoryWindow = false)
{
    /// <summary>
    /// For a history-clamped caller, the whole window, so the envelope can list the profiles the
    /// caller may filter by even when <see cref="Filter"/> is null.
    /// </summary>
    public LoopAnalysisFilter? HistoryWindowFilter { get; init; }

    /// <summary>Writes what every page reports about how its request was read into <paramref name="response"/>.</summary>
    public T Fill<T>(T response) where T : LoopAnalysisResponse
    {
        response.HistoryClamped = HistoryClamped;
        response.RangeOutsideHistory = RangeOutsideHistory;
        response.NarrowerThanHistoryWindow = NarrowerThanHistoryWindow;
        response.TimeZoneUnavailableReason = Reason;
        response.PrimaryRange = PrimaryRange;
        response.ComparisonRange = ComparisonRange;
        response.AppliedFilters = Masks;
        response.IgnoredFilters = IgnoredFilters;
        response.UnavailableFilters = UnavailableFilters;
        return response;
    }
}

/// <summary>
/// Turns a <see cref="LoopAnalysisQuery"/> into the <see cref="LoopAnalysisFilter"/> the service
/// computes from, for the Loop Analysis endpoints and the report datasets that read the same pages.
/// </summary>
internal sealed class LoopAnalysisRequestResolver(TenantClockResolver tenantClock, TimeProvider timeProvider)
{
    private static readonly DateOnly EarliestDate = new(1970, 1, 1);
    private static readonly DateOnly LatestDate = new(2999, 12, 31);

    /// <summary>Why the query's dates cannot be resolved, or null when they can.</summary>
    public static string? Problem(LoopAnalysisQuery query)
    {
        if (OutOfRange(query.StartDate) || OutOfRange(query.EndDate))
            return "startDate and endDate must be dates between 1970 and 2999.";
        if (query.EndDate < query.StartDate)
            return "endDate must not be before startDate.";

        var custom = query.Compare == LoopAnalysisComparison.Custom;
        if (custom != (query.CompareStartDate.HasValue && query.CompareEndDate.HasValue)
            || (!custom && (query.CompareStartDate.HasValue || query.CompareEndDate.HasValue)))
            return "compareStartDate and compareEndDate are given together, and only with compare=custom.";
        if (query is { CompareStartDate: { } compareStart, CompareEndDate: { } compareEnd })
        {
            if (OutOfRange(compareStart) || OutOfRange(compareEnd))
                return "compareStartDate and compareEndDate must be dates between 1970 and 2999.";
            if (compareEnd < compareStart)
                return "compareEndDate must not be before compareStartDate.";
        }
        return null;
    }

    /// <summary>
    /// Drops the masks the caller may not use (<see cref="LoopAnalysisReadScopeGuard.NarrowFilter"/>)
    /// and resolves the local dates to instants in the tenant zone (<see cref="LoopAnalysisRanges"/>).
    /// A history-clamped caller is analysed over the part of that range inside its last
    /// <see cref="HistoryClamp.Window"/>, with no comparison; a range that ends before the window is
    /// empty and flagged <see cref="LoopAnalysisRequest.RangeOutsideHistory"/>. An empty range has no
    /// filter. Every resolved range ends no later than now. The query must have no <see cref="Problem"/>.
    /// </summary>
    /// <param name="query">The filter and the local dates the caller asked for.</param>
    /// <param name="granted">The caller's scopes, which decide the masks it may use.</param>
    /// <param name="clamped">Whether the caller is history-clamped.</param>
    /// <param name="passed">The parameters the caller sent; only those are reported as ignored.</param>
    /// <param name="ct">Stops the reads the range is resolved from.</param>
    /// <param name="within">
    /// The instants a caller that asks in instants rather than days asked for (a report panel). A
    /// clamped caller's range is cut to them as well, since its window is not whole days anyway; an
    /// unclamped caller is read over the whole local days they touch, as on the pages.
    /// </param>
    /// <param name="asOf">The instant <paramref name="within"/> was resolved against, so a range that ends then ends now; defaults to the clock.</param>
    public async Task<LoopAnalysisRequest> ResolveAsync(
        LoopAnalysisQuery query,
        IReadOnlySet<string> granted,
        bool clamped,
        IReadOnlySet<string> passed,
        CancellationToken ct,
        (DateTime From, DateTime To)? within = null,
        DateTime? asOf = null)
    {
        var masks = query.ToMasks();
        var ignored = LoopAnalysisReadScopeGuard.NarrowFilter(masks, granted);
        var unavailable = LoopAnalysisReadScopeGuard.UnavailableFilters(granted);
        string[] comparisonParameters = ["compare", "compareStartDate", "compareEndDate"];

        var (zone, reason) = await tenantClock.ResolveAsync(ct);
        if (zone is null)
        {
            if (clamped)
                ignored.AddRange(["startDate", "endDate", .. comparisonParameters]);
            ignored = [.. ignored.Where(passed.Contains)];
            return new LoopAnalysisRequest(null, null, reason, null, null, masks, ignored, unavailable, clamped);
        }

        var maxDays = V4ApiLimits.MaxAnalyticsSpanDays;
        var now = asOf ?? timeProvider.GetUtcNow().UtcDateTime;
        var primary = LoopAnalysisRanges.Resolve(query.StartDate, query.EndDate, zone, maxDays, now);
        DateTime? visibleFrom = null;
        var outside = false;
        var narrower = false;
        if (clamped)
        {
            var windowStart = now - HistoryClamp.Window;
            visibleFrom = windowStart;
            if (primary.From < windowStart)
                ignored.Add("startDate");
            if (primary.To <= windowStart)
                ignored.Add("endDate");
            ignored.AddRange(comparisonParameters);
            outside = primary.To <= windowStart || within?.To <= windowStart;
            var (from, to) = within is { } asked
                ? (TimeBounds.Later(asked.From, windowStart), TimeBounds.Earlier(asked.To, now))
                : (windowStart, now);
            primary = LoopAnalysisRanges.Intersect(primary, from, to, zone);
            narrower = !outside && primary.To > primary.From && (primary.From > windowStart || primary.To < now);
        }
        ignored = [.. ignored.Where(passed.Contains)];

        var comparison = clamped ? null : query.Compare switch
        {
            LoopAnalysisComparison.Previous => LoopAnalysisRanges.Previous(primary, zone),
            LoopAnalysisComparison.Custom => LoopAnalysisRanges.Resolve(
                query.CompareStartDate!.Value, query.CompareEndDate!.Value, zone, maxDays, now),
            _ => null,
        };

        var readProfileNames = !LoopAnalysisReadScopeGuard.WithheldEnvelope(granted).Contains(LoopAnalysisSeries.ProfileNames);
        var readLoopSuspensions = LoopAnalysisReadScopeGuard.ReadsLoopSuspensions(granted);
        var filter = primary.To <= primary.From ? null : new LoopAnalysisFilter
        {
            From = primary.From,
            To = primary.To,
            CompareFrom = comparison?.From,
            CompareTo = comparison?.To,
            Now = now,
            Masks = masks,
            ReadProfileNames = readProfileNames,
            ReadLoopSuspensions = readLoopSuspensions,
            HistoryVisibleFrom = visibleFrom,
        };
        var windowFilter = visibleFrom is { } edge
            ? new LoopAnalysisFilter
            {
                From = edge,
                To = now,
                Now = now,
                Masks = masks,
                ReadProfileNames = readProfileNames,
                ReadLoopSuspensions = readLoopSuspensions,
                HistoryVisibleFrom = edge,
            }
            : null;
        return new LoopAnalysisRequest(filter, zone, null, primary, comparison, masks, ignored, unavailable, clamped, outside, narrower)
        {
            HistoryWindowFilter = windowFilter,
        };
    }

    private static bool OutOfRange(DateOnly date) => date < EarliestDate || date > LatestDate;
}
