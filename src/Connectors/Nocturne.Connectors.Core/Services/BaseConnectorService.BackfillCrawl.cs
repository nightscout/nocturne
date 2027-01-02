using Nocturne.Connectors.Core.Constants;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Core.Services;

public abstract partial class BaseConnectorService<TConfig> : IBackfillBudgeted
{
    /// <summary>Outcome of one crawled collection, spanning every page of the crawl.</summary>
    /// <param name="Count">The records of the pages the store took, so none of a refused page.</param>
    /// <param name="Success">Whether the store took every page; a refused page ends the crawl.</param>
    /// <param name="Oldest">The oldest published record time, or null when none had one.</param>
    protected sealed record PagedCrawlOutcome(int Count, bool Success, DateTime? Oldest = null)
    {
        /// <summary>This outcome followed by <paramref name="next"/>, which ran only because this one succeeded.</summary>
        public PagedCrawlOutcome Plus(PagedCrawlOutcome next) =>
            new(Count + next.Count, next.Success, TimeBounds.Earlier(Oldest, next.Oldest));
    }

    /// <inheritdoc />
    public TimeSpan BackfillBudget { get; set; } =
        ConnectorRunLimits.BackfillBudgetFor(ConnectorRunLimits.PerTenantSyncTimeout);

    /// <summary>When a background run's backfill crawls stop taking pages; null outside one.</summary>
    private DateTimeOffset? _backfillDeadline;

    /// <summary>Whether this is a background run, which is stopped after <see cref="ConnectorRunLimits.PerTenantSyncTimeout"/>.</summary>
    protected bool BackfillBudgetArmed => _backfillDeadline is not null;

    /// <summary>Whether a background run has spent <see cref="BackfillBudget"/>; never so on a range.</summary>
    protected bool BackfillBudgetSpent => _backfillDeadline is { } deadline && Clock.GetUtcNow() >= deadline;

    /// <summary>
    ///     What is left of the backfill budget, or <see cref="Timeout.InfiniteTimeSpan"/> on a run without one, for
    ///     history a run reads in one piece rather than in a crawl's pages.
    /// </summary>
    protected TimeSpan BackfillBudgetLeft => _backfillDeadline is { } deadline
        ? TimeBounds.Longer(deadline - Clock.GetUtcNow(), TimeSpan.Zero)
        : Timeout.InfiniteTimeSpan;

    /// <summary>
    ///     Starts the backfill budget when <paramref name="armed"/>, for a run that crawls like the
    ///     scheduled poll; disposing the result ends it. Both entry points that run the scheduled
    ///     path take it here, so they cannot budget differently.
    /// </summary>
    private BackfillBudgetScope ArmBackfillBudget(bool armed = true)
    {
        if (armed)
            _backfillDeadline = Clock.GetUtcNow() + BackfillBudget;
        return new BackfillBudgetScope(this);
    }

    private readonly struct BackfillBudgetScope(BaseConnectorService<TConfig> owner) : IDisposable
    {
        public void Dispose() => owner._backfillDeadline = null;
    }

    /// <summary>
    ///     The run's <see cref="ResumePointAsync"/> of each collection it asked for, null for one that
    ///     resumes from the start of the source.
    /// </summary>
    private readonly Dictionary<string, DateTime?> _resumedFrom = [];

    /// <summary>
    ///     A family's resume point: the later of <paramref name="stored"/>, read from what the family
    ///     has stored, and the newest record its crawls have published (minus the catch-up overlap).
    /// </summary>
    /// <remarks>
    ///     A record can publish without leaving anything its family's stored watermark reads — a
    ///     device status carrying none of the APS, pump or uploader fields writes no snapshot — and
    ///     a family resuming from the stored watermark alone would then crawl its whole history on
    ///     every run. Everything below the point is stored or owed, so a catch-up that starts at or
    ///     below it may record how far it reached (<see cref="CatchUpAsync{T}"/>).
    ///     An <paramref name="estimated"/> stored point can be after what the source gave
    ///     (<see cref="ResumePoints.IsEstimate"/>), so it counts only when the crawls recorded no reach.
    /// </remarks>
    protected async Task<DateTime?> ResumePointAsync(
        string collection, DateTime? stored, CancellationToken cancellationToken, bool estimated = false)
    {
        var reached = TryCalculateCatchUpSince(
            ReachedThrough(await ResumeStateAsync(cancellationToken), collection),
            collection);
        var point = estimated && reached is not null ? reached : TimeBounds.Later(stored, reached);
        _resumedFrom[collection] = point;
        return point;
    }

    /// <summary>
    ///     Whether the crawls of <paramref name="collection"/> have recorded how far they reached, which
    ///     <see cref="ResumePointAsync"/> reads. A family has none until a crawl of it publishes a page.
    /// </summary>
    protected async Task<bool> HasReachMarkAsync(string collection, CancellationToken cancellationToken) =>
        ReachedThrough(await ResumeStateAsync(cancellationToken), collection) is not null;

    /// <summary>
    ///     The glucose family's lower bound: <see cref="ResumePointAsync"/> over its resume point on a
    ///     scheduled run, else the caller's <see cref="SyncRequest.From"/> as given. The point is read
    ///     either way, for <see cref="SkippedBelow"/>.
    /// </summary>
    protected async Task<DateTime?> GlucoseFromAsync(
        SyncRequest request, string collection, CancellationToken cancellationToken)
    {
        var point = await ResumePointAsync(collection, request.Resume.Point(ResumeFamily.Glucose), cancellationToken);
        return request.Resume.Scheduled ? point : request.From;
    }

    /// <summary>
    ///     What a crawl of <paramref name="collection"/> from <paramref name="floor"/> leaves out above the
    ///     collection's resume point, or null when it starts at or below that point. What the crawl stores
    ///     moves the point past the stretch, so no later catch-up would ask for it.
    /// </summary>
    /// <remarks>
    ///     Known only for a collection whose <see cref="ResumePointAsync"/> the run read. A connector reads it
    ///     on every run of a collection that resumes from stored records, and one that resumes from the crawls'
    ///     own reach mark leaves it unread on a range, which moves no such mark.
    /// </remarks>
    private HistoryStretch? SkippedBelow(string collection, DateTime floor) =>
        _resumedFrom.TryGetValue(collection, out var point) && (point is null || point < floor)
            ? new(point, floor)
            : null;

    /// <summary>Tells the person who asked for the run that the scheduled syncs read <paramref name="stretch"/> later.</summary>
    protected void ReportHistoryToCome(HistoryStretch stretch) => _historyToCome = stretch.Hull(_historyToCome);

    private HistoryStretch? _historyToCome;

    /// <summary>
    ///     Crawls a collection newest-first, publishing each page as it lands, then, unless a caller bounded the
    ///     run, crawls what earlier crawls of the collection left owed. Pages descend from the newest record, so whatever a
    ///     crawl never reached sits below the newest stored record, where an ordinary catch-up never
    ///     returns. Three entries of the source's crawl state carry the collection across runs, each
    ///     written in one update with whatever else changes alongside it:
    ///     <list type="bullet">
    ///         <item>
    ///             The low-water mark, keyed by the collection: everything below it may be missing. A
    ///             full crawl (open lower bound) leaves it. Its resume is deliberately unbounded below,
    ///             so a raised or stale mark costs only redundant re-fetching, never a skipped region.
    ///         </item>
    ///         <item>
    ///             The gap (<see cref="Gap"/>): a bounded range a catch-up did not finish, or that a
    ///             person's sync started above (<see cref="SkippedBelow"/>). It is kept
    ///             apart from the mark so a short failed catch-up neither costs a crawl of the whole
    ///             history nor replaces a deeper mark.
    ///         </item>
    ///         <item>
    ///             How far the crawls reached, read by <see cref="ResumePointAsync"/>. An open-ended
    ///             full crawl sets it from its first page with a time; an open-ended catch-up sets it, or moves it
    ///             on, only when it starts at or below what the crawls already covered.
    ///         </item>
    ///     </list>
    /// </summary>
    /// <remarks>
    ///     On a background run every crawl but the catch-up stops taking pages once
    ///     <see cref="BackfillBudget"/> has passed, after at least one page, and reports success: the
    ///     owed range stays recorded for the next run, and a run that timed out would fail the types
    ///     after this one and back the connector off.
    /// </remarks>
    /// <param name="collection">The collection's key in the source's crawl state.</param>
    /// <param name="from">The floor of a catch-up, or null for a full crawl.</param>
    /// <param name="to">Where the crawl starts, or null to start at the newest record.</param>
    /// <param name="pages">The collection's pages between two optional bounds, newest first.</param>
    /// <param name="timeOf">A record's time, or null for a record without a usable one.</param>
    /// <param name="publishAsync">Publishes a page, and says whether the store took it.</param>
    /// <param name="pageSize">The records a full page holds; a page this long may not be the last.</param>
    /// <param name="cancellationToken">
    ///     For the crawl state read before the first page. The crawl's writes take none
    ///     (<see cref="WriteResumeStateAsync"/>).
    /// </param>
    protected async Task<PagedCrawlOutcome> CrawlAndPublishAsync<T>(
        string collection,
        DateTime? from,
        DateTime? to,
        Func<DateTime?, DateTime?, IAsyncEnumerable<T[]>> pages,
        Func<T, DateTime?> timeOf,
        Func<T[], Task<bool>> publishAsync,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var crawl = new PageCrawl<T>(pages, timeOf, publishAsync, pageSize);
        await ForgetCrawlForResetAsync(collection, cancellationToken);
        var marks = await ResumeStateAsync(cancellationToken);
        DateTime? mark = marks.TryGetValue(collection, out var held) ? held : null;
        var gap = GapOf(marks, collection);

        if (from is not { } floor)
            return await CrawlFullAsync(collection, to, mark, gap, crawl, reachesNow: to is null);

        // Recorded before the crawl stores anything: another collection of the run can move the same resume point.
        var skipped = SkippedBelow(collection, floor);
        if (skipped is not null)
            (mark, gap) = await OweAsync(collection, skipped, mark, gap, cancellationToken);

        var outcome = await CatchUpAsync(
            collection, floor, to, gap, ReachedThrough(marks, collection), crawl);

        if (skipped is not null && outcome.Count > 0)
            ReportHistoryToCome(skipped);

        if (outcome.Success && gap?.From >= floor && (to is null || gap.To <= to))
        {
            await WriteResumeStateAsync(AddGap([], collection, null), CancellationToken.None);
            gap = null;
        }

        // A range reads what it was asked for; the runs no caller bounded work off what is owed, within their budget.
        if (_boundedByCaller)
            return outcome;

        // A store that is failing right now shouldn't be hammered with the deep history too.
        if (outcome.Success && gap is not null)
            outcome = outcome.Plus(await ResumeGapAsync(collection, gap, crawl));
        if (outcome.Success && mark is not null)
            outcome = outcome.Plus(await CrawlFullAsync(collection, mark, mark, null, crawl, reachesNow: false));

        return outcome;
    }

    /// <summary>Adds <paramref name="stretch"/> to what the crawls of <paramref name="collection"/> owe.</summary>
    /// <returns>The collection's mark and gap with the stretch in them.</returns>
    private async Task<(DateTime? Mark, Gap? Gap)> OweAsync(
        string collection, HistoryStretch stretch, DateTime? mark, Gap? gap, CancellationToken cancellationToken)
    {
        if (stretch.From is { } from)
        {
            gap = new Gap(from, stretch.To).Hull(gap);
            await WriteResumeStateAsync(AddGap([], collection, gap), cancellationToken);
        }
        else
        {
            mark = TimeBounds.Later(stretch.To, mark);
            await WriteResumeStateAsync(new() { [collection] = mark }, cancellationToken);
        }

        return (mark, gap);
    }

    /// <summary>
    ///     Records that the run leaves out all of <paramref name="collection"/> from <paramref name="resumePoint"/>
    ///     to the run's end, for a run that does not crawl the collection but stores records of another one that move
    ///     its resume point. Call it before the run stores anything.
    /// </summary>
    protected async Task OweUnreadAsync(
        SyncRequest request, string collection, DateTime? resumePoint, CancellationToken cancellationToken)
    {
        var to = request.To ?? Clock.GetUtcNow().UtcDateTime;
        var point = await ResumePointAsync(collection, resumePoint, cancellationToken);
        if (point >= to)
            return;

        var marks = await ResumeStateAsync(cancellationToken);
        await OweAsync(
            collection, new HistoryStretch(point, to),
            marks.TryGetValue(collection, out var mark) ? mark : null, GapOf(marks, collection), cancellationToken);
    }

    /// <summary>The key of what the crawls of <paramref name="collection"/> owe of <paramref name="type"/> alone.</summary>
    private static string PartKey(string collection, SyncDataType type) => $"{collection}.{type}";

    /// <summary>
    ///     Records that the run crawls <paramref name="collection"/> without storing what its documents hold of
    ///     <paramref name="types"/>, which <see cref="CrawlOwedPartsAsync{T}"/> reads again once the types are on. The
    ///     collection's own resume point and marks move on for the types the run does store. Call it after the
    ///     collection's <see cref="ResumePointAsync"/> and before the run stores anything.
    /// </summary>
    /// <param name="collection">The collection.</param>
    /// <param name="types">The types the run leaves out.</param>
    /// <param name="to">The upper bound of the run, or null for now.</param>
    /// <param name="before">
    ///     How far below the resume point the run still follows what the source changes, so the types miss that too.
    /// </param>
    /// <param name="cancellationToken">Cancels the read and the write.</param>
    protected async Task OwePartsAsync(
        string collection, IReadOnlyCollection<SyncDataType> types, DateTime? to, TimeSpan before, CancellationToken cancellationToken)
    {
        if (types.Count == 0)
            return;

        var through = to ?? Clock.GetUtcNow().UtcDateTime;
        var point = _resumedFrom[collection];
        var marks = await ResumeStateAsync(cancellationToken);
        DateTime? MarkOf(string key) => marks.TryGetValue(key, out var mark) ? mark : null;

        var changes = new Dictionary<string, DateTime?>();
        foreach (var type in types)
        {
            var key = PartKey(collection, type);
            var mark = TimeBounds.Later(MarkOf(key), MarkOf(collection));
            var gap = GapOf(marks, collection)?.Hull(GapOf(marks, key)) ?? GapOf(marks, key);
            if (point is not { } from)
                mark = TimeBounds.Later(mark, through);
            else if (from < through)
                gap = new Gap(from - before, through).Hull(gap);

            changes[key] = mark;
            if (gap is not null)
                AddGap(changes, key, gap);
        }

        await WriteResumeStateAsync(changes, cancellationToken);
    }

    /// <summary>
    ///     Where the gap <see cref="CrawlOwedPartsAsync{T}"/> is to crawl for <paramref name="type"/> starts, or null
    ///     with none or in a run that crawls none.
    /// </summary>
    protected async Task<DateTime?> OwedPartsFromAsync(string collection, SyncDataType type, CancellationToken cancellationToken) =>
        _boundedByCaller ? null : GapOf(await ResumeStateAsync(cancellationToken), PartKey(collection, type))?.From;

    /// <summary>
    ///     Crawls what earlier runs left out of <paramref name="collection"/> for <paramref name="type"/>
    ///     (<see cref="OwePartsAsync"/>), within the run's backfill budget. A run a caller bounded crawls none.
    /// </summary>
    protected async Task<PagedCrawlOutcome> CrawlOwedPartsAsync<T>(
        string collection, SyncDataType type,
        Func<DateTime?, DateTime?, IAsyncEnumerable<T[]>> pages,
        Func<T, DateTime?> timeOf,
        Func<T[], Task<bool>> publishAsync,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var outcome = new PagedCrawlOutcome(0, true);
        if (_boundedByCaller)
            return outcome;

        var key = PartKey(collection, type);
        var crawl = new PageCrawl<T>(pages, timeOf, publishAsync, pageSize);
        var marks = await ResumeStateAsync(cancellationToken);
        if (GapOf(marks, key) is { } gap)
            outcome = outcome.Plus(await ResumeGapAsync(key, gap, crawl));
        if (outcome.Success && marks.TryGetValue(key, out var mark))
            outcome = outcome.Plus(await CrawlFullAsync(key, mark, mark, null, crawl, reachesNow: false));
        return outcome;
    }

    private static Gap? GapOf(IReadOnlyDictionary<string, DateTime> marks, string collection) =>
        marks.TryGetValue(GapToKey(collection), out var to) && marks.TryGetValue(GapFromKey(collection), out var from)
            ? new Gap(from, to)
            : null;

    /// <summary>
    ///     A crawl with an open lower bound. It moves the mark down after every page, so a run that
    ///     ends anywhere leaves it on what it published, and on reaching the source's beginning clears
    ///     the mark and <paramref name="gap"/>, both covered. One that starts below the mark or the top of
    ///     the gap skips records that one owes, and leaves it as it is. With <paramref name="reachesNow"/> the crawl
    ///     starts at the newest record, and so sets how far the crawls reached.
    /// </summary>
    private async Task<PagedCrawlOutcome> CrawlFullAsync<T>(
        string collection, DateTime? to, DateTime? mark, Gap? gap, PageCrawl<T> crawl, bool reachesNow)
    {
        var progress = new CrawlProgress();
        var reached = false;
        var coversMark = to is null || mark is null || to >= mark;
        var coversGap = to is null || gap is null || to >= gap.To;
        try
        {
            await PublishPagesAsync(crawl, null, to, progress, budgeted: true,
                afterPage: () =>
                {
                    if (!coversMark)
                        return Task.CompletedTask;

                    var changes = new Dictionary<string, DateTime?> { [collection] = progress.Lowest };
                    if (reachesNow && !reached && progress.Newest is { } newest)
                    {
                        changes[ThroughKey(collection)] = newest;
                        reached = true;
                    }
                    return progress.Lowest is null ? Task.CompletedTask : WriteResumeStateAsync(changes, CancellationToken.None);
                });
        }
        finally
        {
            if (progress.FirstUnpublished is { } top && (mark is null || top > mark))
                await WriteResumeStateAsync(new() { [collection] = top }, CancellationToken.None);
        }

        if (progress.Exhausted)
        {
            var changes = new Dictionary<string, DateTime?>();
            if (coversMark && (mark is not null || progress.Lowest is not null))
                changes[collection] = null;
            if (gap is not null && coversGap)
                AddGap(changes, collection, null);
            await WriteResumeStateAsync(changes, CancellationToken.None);
        }

        return progress.Outcome;
    }

    /// <summary>
    ///     The bounded catch-up. A crawl that stops short owes the range between its floor and what
    ///     it published, merged into <paramref name="owed"/>. The same is written ahead once a full
    ///     page has published, or a second page has arrived, so a process killed mid-crawl has
    ///     recorded it too, and restored on finishing; a catch-up of one page that is not full writes
    ///     nothing until it finishes.
    /// </summary>
    /// <remarks>
    ///     An open-ended catch-up whose floor is at or below what the crawls already covered
    ///     (<paramref name="through"/>, or the run's <see cref="ResumePointAsync"/>) records the newest
    ///     record it has published as how far they reached, in the same update as every write of
    ///     what it owes and on finishing. At each such write <c>[lowest, newest]</c> is published,
    ///     <c>[from, lowest]</c> is owed, and everything below <c>from</c> was stored or owed before
    ///     the catch-up started, so everything below the reach mark is stored or owed whichever
    ///     write is the last. A catch-up that ends anywhere, finished, refused or cancelled, leaves
    ///     the next run resuming from what it published and working the rest through the budgeted
    ///     <see cref="ResumeGapAsync{T}"/>, rather than starting again from a stored watermark that
    ///     lags behind it, and so a reach mark a cursor reset cleared is set again.
    /// </remarks>
    private async Task<PagedCrawlOutcome> CatchUpAsync<T>(
        string collection, DateTime from, DateTime? to, Gap? owed, DateTime? through, PageCrawl<T> crawl)
    {
        var progress = new CrawlProgress();
        var wroteAhead = false;
        var reaches = to is null
            && from <= TimeBounds.Later(through, _resumedFrom.GetValueOrDefault(collection));

        async Task WriteAsync(Dictionary<string, DateTime?> changes)
        {
            if (reaches && progress.Newest is { } newest && (through is null || newest > through))
                changes[ThroughKey(collection)] = newest;
            await WriteResumeStateAsync(changes, CancellationToken.None);
            if (changes.TryGetValue(ThroughKey(collection), out var reached))
                through = reached;
        }

        // A record that lasts can be listed for the range and have started before it.
        Task OweAsync() =>
            (progress.Lowest ?? progress.FirstUnpublished) is { } top
                ? WriteAsync(AddGap([], collection, new Gap(from, TimeBounds.Later(top, from)).Hull(owed)))
                : Task.CompletedTask;

        async Task WriteAheadAsync()
        {
            if (wroteAhead)
                return;
            await OweAsync();
            wroteAhead = progress.Lowest is not null;
        }

        try
        {
            await PublishPagesAsync(crawl, from, to, progress, budgeted: false,
                beforePage: WriteAheadAsync,
                afterPage: () => progress.LastPageLength < crawl.PageSize ? Task.CompletedTask : WriteAheadAsync());
        }
        catch
        {
            await OweAsync();
            throw;
        }

        if (progress.Refused)
        {
            await OweAsync();
            return progress.Outcome;
        }

        await WriteAsync(wroteAhead ? AddGap([], collection, owed) : []);

        return progress.Outcome;
    }

    /// <summary>
    ///     Crawls an owed range, narrowing it to what is still unpublished when the crawl stops short
    ///     and clearing it on reaching its floor.
    /// </summary>
    private async Task<PagedCrawlOutcome> ResumeGapAsync<T>(string collection, Gap gap, PageCrawl<T> crawl)
    {
        var progress = new CrawlProgress();

        Task NarrowAsync() =>
            progress.Lowest is not { } lowest || lowest >= gap.To
                ? Task.CompletedTask
                : WriteResumeStateAsync(
                    AddGap([], collection, lowest <= gap.From ? null : gap with { To = lowest }), CancellationToken.None);

        try
        {
            await PublishPagesAsync(crawl, gap.From, gap.To, progress, budgeted: true);
        }
        catch
        {
            await NarrowAsync();
            throw;
        }

        if (progress.Exhausted)
            await WriteResumeStateAsync(AddGap([], collection, null), CancellationToken.None);
        else
            await NarrowAsync();

        return progress.Outcome;
    }

    /// <summary>
    ///     Publishes pages until they run out, a publish is refused, or a budgeted crawl passes the
    ///     run's backfill deadline.
    /// </summary>
    private async Task PublishPagesAsync<T>(
        PageCrawl<T> crawl,
        DateTime? from,
        DateTime? to,
        CrawlProgress progress,
        bool budgeted,
        Func<Task>? beforePage = null,
        Func<Task>? afterPage = null)
    {
        await foreach (var page in crawl.Pages(from, to))
        {
            if (progress.Pages > 0 && beforePage is not null)
                await beforePage();

            if (progress.Lowest is null)
                progress.FirstUnpublished = page.Select(crawl.TimeOf).Max();
            if (!await crawl.PublishAsync(page))
            {
                progress.Refused = true;
                return;
            }

            progress.FirstUnpublished = null;

            progress.Count += page.Length;
            progress.Pages++;
            progress.LastPageLength = page.Length;
            var latestCredible = WatermarkCeiling();
            foreach (var at in page.Select(crawl.TimeOf).OfType<DateTime>())
            {
                progress.Lowest = TimeBounds.Earlier(progress.Lowest, at);
                if (at <= latestCredible)
                    progress.Newest = TimeBounds.Later(progress.Newest, at);
            }

            if (afterPage is not null)
                await afterPage();

            if (budgeted && BackfillBudgetSpent)
            {
                progress.Stopped = true;
                return;
            }
        }
    }

    private sealed record PageCrawl<T>(
        Func<DateTime?, DateTime?, IAsyncEnumerable<T[]>> Pages,
        Func<T, DateTime?> TimeOf,
        Func<T[], Task<bool>> PublishAsync,
        int PageSize);

    private sealed class CrawlProgress
    {
        public int Pages { get; set; }
        public int Count { get; set; }
        public int LastPageLength { get; set; }
        public DateTime? Lowest { get; set; }
        public DateTime? Newest { get; set; }
        public bool Refused { get; set; }

        /// <summary>
        ///     The newest time on a page being published, refused or stopped by an exception, that no published one
        ///     came before, so the whole crawl from there down is owed. Its publish may have stored a part of the page,
        ///     and the next catch-up resumes from the newest record stored.
        /// </summary>
        public DateTime? FirstUnpublished { get; set; }

        public bool Stopped { get; set; }
        public bool Exhausted => !Refused && !Stopped;
        public PagedCrawlOutcome Outcome => new(Count, !Refused, Lowest);
    }

    /// <summary>A range a bounded crawl owes, kept in the crawl state beside the collection's mark.</summary>
    private sealed record Gap(DateTime From, DateTime To)
    {
        /// <summary>The smallest range covering this and <paramref name="other"/>.</summary>
        public Gap Hull(Gap? other) => other is null
            ? this
            : new(TimeBounds.Earlier(From, other.From), TimeBounds.Later(To, other.To));
    }

    /// <summary>
    ///     On a reset run's first crawl of <paramref name="collection"/>, clears what
    ///     <see cref="ResetClears"/> names of the collection's crawl state.
    /// </summary>
    private Task ForgetCrawlForResetAsync(string collection, CancellationToken cancellationToken)
    {
        if (_resetCrawled?.Add(collection) != true)
            return Task.CompletedTask;

        (string Key, ResumeKeyKind Kind)[] keys =
        [
            (collection, ResumeKeyKind.OwedMark),
            (GapFromKey(collection), ResumeKeyKind.OwedMark),
            (GapToKey(collection), ResumeKeyKind.OwedMark),
            (ThroughKey(collection), ResumeKeyKind.ReachMark),
        ];
        return WriteResumeStateAsync(keys
            .Where(key => ResetClears(key.Kind, repulled: true))
            .ToDictionary(key => key.Key, _ => (DateTime?)null),
            cancellationToken);
    }

    private static string GapFromKey(string collection) => $"{collection}.GapFrom";
    private static string GapToKey(string collection) => $"{collection}.GapTo";
    private static string ThroughKey(string collection) => $"{collection}.Through";

    /// <summary>
    ///     How far the crawls of <paramref name="collection"/> reached, or null when that is after
    ///     <see cref="WatermarkCeiling"/>: a mark a crawl wrote from a record dated ahead is read as
    ///     absent, as the stored watermark is (<see cref="DeviceClockSkew.LatestCredible"/>).
    /// </summary>
    private DateTime? ReachedThrough(IReadOnlyDictionary<string, DateTime> marks, string collection) =>
        marks.TryGetValue(ThroughKey(collection), out var through) && through <= WatermarkCeiling() ? through : null;

    private static Dictionary<string, DateTime?> AddGap(Dictionary<string, DateTime?> changes, string collection, Gap? gap)
    {
        changes[GapFromKey(collection)] = gap?.From;
        changes[GapToKey(collection)] = gap?.To;
        return changes;
    }
}
