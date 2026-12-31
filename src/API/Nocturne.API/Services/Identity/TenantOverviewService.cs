using Microsoft.EntityFrameworkCore;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Goals;
using Nocturne.API.Services.Alerts;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Devices;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Identity;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.Reports;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Goals;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;
using Nocturne.Core.Models.Widget;
using Nocturne.Infrastructure.Data.Abstractions;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Mappers;

namespace Nocturne.API.Services.Identity;

/// <summary>
/// Cross-tenant caregiver overview. Enumerates the subject's active memberships through the
/// subject-pinned <see cref="ITenantMembershipRepository.ListMembershipsOfSubjectAsync"/>,
/// then fans out per tenant: every read of a tenant runs in a fresh DI scope opened for it with
/// <see cref="TenantJobScope.OpenFor(IServiceProvider, TenantReader, string)"/>. Never reads as the
/// request's tenant, so the endpoint works from the apex (tenantless) in multi-tenant deployments.
/// </summary>
/// <seealso cref="ITenantOverviewService"/>
public partial class TenantOverviewService : ITenantOverviewService
{
    private const string AuditEndpoint = "service:tenant-overview";

    private static readonly TimeSpan TraceWindow = TimeSpan.FromHours(3);
    private static readonly TimeSpan TraceBucket = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PersonWindow = TimeSpan.FromHours(24);
    private const int PersonEntryLimit = 10;

    /// <summary>
    /// The most people one overview or review read reads at once. Each holds one pool connection for their read
    /// (<see cref="ReadPersonAsync"/> for the overview, <see cref="ReviewFiguresReader"/> for the review), so one read
    /// holds at most this many of the pool's connections (100 by default): a dozen viewers reading at once still leave
    /// room for every other request.
    /// </summary>
    private const int PeopleReadAtOnce = 8;

    private readonly ITenantMembershipRepository _members;
    private readonly ITeamRepository _teams;
    private readonly IServiceProvider _scope;
    private readonly IGlucoseStatusClassifier _classifier;
    private readonly IViewerFlagRules _flagRules;
    private readonly TimeProvider _time;
    private readonly ILogger<TenantOverviewService> _logger;

    public TenantOverviewService(
        ITenantMembershipRepository members,
        ITeamRepository teams,
        IServiceProvider scope,
        IGlucoseStatusClassifier classifier,
        IViewerFlagRules flagRules,
        TimeProvider timeProvider,
        ILogger<TenantOverviewService> logger)
    {
        _members = members;
        _teams = teams;
        _scope = scope;
        _classifier = classifier;
        _flagRules = flagRules;
        _time = timeProvider;
        _logger = logger;
    }

    public async Task<TenantOverviewResponse> GetOverviewAsync(
        Guid subjectId,
        OverviewRuleSet rules,
        PeopleQuery query,
        bool credentialLimitTo24Hours = false,
        CancellationToken ct = default,
        bool goals = false)
    {
        var overview = await BuildOverviewAsync(
            subjectId, await GetGlucoseReadTenantsAsync(subjectId, ct), null, rules, query,
            credentialLimitTo24Hours, goals, ct);
        var firstGroups = await _teams.GetFirstGroupOfPeopleAsync(subjectId, _time.GetUtcNow().UtcDateTime, ct);
        var (items, _, _, _) = overview;
        var headed = items
            .Select(item => firstGroups.TryGetValue(item.TenantId, out var group) ? item with { FirstGroupId = group } : item)
            .ToList();
        return overview with { Tenants = headed };
    }

    public Task<IReadOnlyList<StaffGroup>> GetGroupsAsync(Guid subjectId, CancellationToken ct) =>
        _teams.GetGroupsOfStaffAsync(subjectId, _time.GetUtcNow().UtcDateTime, ct);

    public async Task<TenantOverviewResponse?> GetGroupOverviewAsync(
        Guid subjectId, Guid groupId,
        OverviewRuleSet rules, PeopleQuery query, bool credentialLimitTo24Hours, CancellationToken ct, bool goals = false)
    {
        if (await ReadableInGroupAsync(subjectId, groupId, ct) is not { } group)
            return null;

        return await BuildOverviewAsync(
            subjectId, group.Readable, group.HiddenCount, rules, query, credentialLimitTo24Hours, goals, ct);
    }

    public async Task<TenantReviewResponse?> GetGroupReviewAsync(
        Guid subjectId, Guid groupId, int days,
        OverviewRuleSet rules, PeopleQuery query, bool credentialLimitTo24Hours, CancellationToken ct) =>
        await ReadableInGroupAsync(subjectId, groupId, ct) is { } group
            ? await BuildReviewAsync(subjectId, group.Readable, days, rules, query, credentialLimitTo24Hours, ct)
            : null;

    /// <summary>
    /// The tenants of the group that <see cref="GetGlucoseReadTenantsAsync"/> returns, and how many others the
    /// group holds; null when the subject is not in the group as current staff.
    /// </summary>
    private async Task<(IReadOnlyList<GlucoseReadTenant> Readable, int HiddenCount)?> ReadableInGroupAsync(
        Guid subjectId, Guid groupId, CancellationToken ct)
    {
        var people = await _teams.GetPeopleOfStaffGroupAsync(groupId, subjectId, _time.GetUtcNow().UtcDateTime, ct);
        if (people is null)
            return null;

        var readable = (await GetGlucoseReadTenantsAsync(subjectId, ct))
            .Where(t => people.Contains(t.Tenant.Id))
            .ToList();
        return (readable, people.Count - readable.Count);
    }

    /// <summary>
    /// The items of <paramref name="glucoseReadTenants"/> <paramref name="query"/> keeps, in its order, with the flag rules
    /// <paramref name="rules"/> names and its fact filters judged for each (<see cref="KeptItemsAsync"/>).
    /// </summary>
    private async Task<TenantOverviewResponse> BuildOverviewAsync(
        Guid subjectId,
        IReadOnlyList<GlucoseReadTenant> glucoseReadTenants,
        int? hiddenCount,
        OverviewRuleSet rules,
        PeopleQuery query,
        bool credentialLimitTo24Hours,
        bool goals,
        CancellationToken ct)
    {
        var kept = await KeptItemsAsync(subjectId, glucoseReadTenants, rules, query, credentialLimitTo24Hours, goals, ct);
        return new(kept.Items, hiddenCount, kept.Pending, [.. kept.RuleTeams])
        {
            PeopleLeftOutPending = kept.LeftOutPending,
            ServerMills = _time.GetUtcNow().ToUnixTimeMilliseconds(),
        };
    }

    /// <summary>
    /// The judging of the flag rules <paramref name="rules"/> names and the fact filters of <paramref name="query"/> for
    /// <paramref name="people"/>, and with <paramref name="goals"/> of each person's goals; null when there is none of them.
    /// </summary>
    private async Task<IViewerFlagRuleRun?> BeginRulesAsync(
        Guid subjectId,
        OverviewRuleSet rules,
        PeopleQuery query,
        IReadOnlyList<GlucoseReadTenant> people,
        bool credentialLimitTo24Hours,
        bool goals,
        CancellationToken ct)
    {
        var facts = query.AllFilters.Where(f => f.Kind == PeopleFilterKind.Fact).ToList();
        return (rules != OverviewRuleSet.Fixed || facts.Count > 0 || goals) && people.Count > 0
            ? await _flagRules.BeginAsync(subjectId, rules, facts, people, credentialLimitTo24Hours, ct, goals)
            : null;
    }

    /// <summary>
    /// Each person's item, in order. The people are read
    /// <see cref="PeopleReadAtOnce"/> at a time, each in a scope of their own; once every read is done they are judged on
    /// the request's own flow, one at a time and in order, as <see cref="Nocturne.API.Reports.FlagFactEvaluator.FlagJudging"/> is written for.
    /// </summary>
    private async Task<List<BuiltItem>> BuildItemsAsync(
        IReadOnlyList<GlucoseReadTenant> glucoseReadTenants,
        IViewerFlagRuleRun? rules,
        bool hasFactFilters,
        bool credentialLimitTo24Hours,
        bool goals,
        CancellationToken ct)
    {
        var people = new PersonRead?[glucoseReadTenants.Count];
        try
        {
            await ReadPeopleAsync(
                people.Length,
                async (i, caller, scopes, token) =>
                {
                    var readable = glucoseReadTenants[i];
                    var access = ItemAccess.Of(readable, credentialLimitTo24Hours, goals);
                    people[i] = await TryBuildAsync<PersonRead?>(
                        readable.Tenant,
                        () => ReadPersonInScopeAsync(scopes, caller, readable.Tenant, access, token),
                        () => null);
                },
                ct);

            var items = new List<BuiltItem>(people.Length);
            for (var i = 0; i < people.Length; i++)
            {
                var readable = glucoseReadTenants[i];
                var access = ItemAccess.Of(readable, credentialLimitTo24Hours, goals);
                if (people[i] is not { } person)
                {
                    items.Add(FallbackItem(readable.Tenant, access, hasFactFilters));
                    continue;
                }

                items.Add(await TryBuildAsync(
                    readable.Tenant,
                    () => ItemOfAsync(person.Scope.ServiceProvider, readable, access, person.Reads, rules, ct),
                    () => FallbackItem(readable.Tenant, access, hasFactFilters)));
                people[i] = null;
                await person.Scope.DisposeAsync();
            }

            return items;
        }
        finally
        {
            foreach (var person in people)
            {
                if (person is not null)
                    await person.Scope.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="read"/> for each of <paramref name="count"/> people <see cref="PeopleReadAtOnce"/> at a time.
    /// The caller's reader and the scope factory are captured once, so no body reads the request's scope: each opens
    /// its person's scope from them (<see cref="TenantJobScope.OpenFor(IServiceProvider, TenantReader, string)"/>) and
    /// writes its result at its own index.
    /// </summary>
    private async Task ReadPeopleAsync(
        int count,
        Func<int, TenantReader, IServiceScopeFactory, CancellationToken, ValueTask> read,
        CancellationToken ct)
    {
        var caller = TenantReader.Of(_scope);
        var scopes = _scope.GetRequiredService<IServiceScopeFactory>();
        await Parallel.ForEachAsync(
            Enumerable.Range(0, count),
            new ParallelOptions { MaxDegreeOfParallelism = PeopleReadAtOnce, CancellationToken = ct },
            (i, token) => read(i, caller, scopes, token));
    }

    /// <summary>
    /// A person's reads, and the scope they were read in, which stays open until the person is judged and is disposed
    /// straight after.
    /// </summary>
    private sealed record PersonRead(AsyncServiceScope Scope, PersonReads Reads);

    /// <summary>
    /// The reads of <paramref name="tenant"/> in a scope opened for it from <paramref name="scopes"/>, which reads as
    /// <paramref name="caller"/>; the scope is disposed here when a read fails.
    /// </summary>
    private async Task<PersonRead?> ReadPersonInScopeAsync(
        IServiceScopeFactory scopes, TenantReader caller, TenantRecord tenant, ItemAccess access, CancellationToken ct)
    {
        var scope = TenantJobScope.OpenFor(scopes, PersonReader(caller, tenant, access.HistoryClamped), AuditEndpoint);
        var handedOver = false;
        try
        {
            var read = new PersonRead(scope, await ReadPersonAsync(scope.ServiceProvider, access, ct));
            handedOver = true;
            return read;
        }
        finally
        {
            if (!handedOver)
                await scope.DisposeAsync();
        }
    }

    /// <summary>The item of a person whose reads failed: what the tenant row alone says.</summary>
    private BuiltItem FallbackItem(TenantRecord tenant, ItemAccess access, bool hasFactFilters)
    {
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        var fallbackLastReadingAt = access.HistoryClamped ? null : tenant.LastReadingAt;
        var fallbackStatus = _classifier.Classify(
            null, null, fallbackLastReadingAt, _classifier.Defaults, nowUtc);
        return new BuiltItem(new TenantOverviewItem(
            tenant.Id, tenant.Slug, tenant.DisplayName,
            fallbackLastReadingAt, Latest: null, fallbackStatus,
            _classifier.Defaults.Thresholds, ActiveAlertCount: null, HighestActiveSeverity: null,
            RecentReadings: [], Therapy: null, Devices: null, Trackers: null,
            Attention: BuildAttention(
                fallbackStatus, fallbackLastReadingAt,
                activeAlertCount: null, highestSeverity: null, trackers: null,
                nowUtc),
            FirstGroupId: null)
        {
            Goals = access.Goals ? new TenantOverviewGoals(TenantOverviewGoalsState.Failed, [], 0, 0, 0) : null,
        }, !hasFactFilters);
    }

    public async Task<TenantReviewResponse> GetReviewAsync(
        Guid? subjectId, int days,
        OverviewRuleSet rules,
        PeopleQuery query,
        bool credentialLimitTo24Hours = false,
        CancellationToken ct = default) =>
        subjectId is { } subject
            ? await BuildReviewAsync(
                subject, await GetGlucoseReadTenantsAsync(subject, ct), days, rules, query,
                credentialLimitTo24Hours, ct)
            : await ReadReviewAsync([], days, credentialLimitTo24Hours, ct);

    /// <summary>
    /// The review of the people of <paramref name="glucoseReadTenants"/> <paramref name="query"/> keeps. Ordered by the
    /// query's sort when it is by name or a review column (<see cref="PeopleOrder.CompareReview"/>); otherwise in the
    /// overview's order when a part of the query needs the overview's items to judge (<see cref="PeopleOrder.NeedsItems"/>),
    /// and in no meaningful order when none does.
    /// </summary>
    private async Task<TenantReviewResponse> BuildReviewAsync(
        Guid subjectId,
        IReadOnlyList<GlucoseReadTenant> glucoseReadTenants,
        int days,
        OverviewRuleSet rules,
        PeopleQuery query,
        bool credentialLimitTo24Hours,
        CancellationToken ct)
    {
        IReadOnlyList<GlucoseReadTenant> people;
        var pending = 0;
        var leftOut = 0;
        if (PeopleOrder.NeedsItems(query))
        {
            var kept = await KeptItemsAsync(subjectId, glucoseReadTenants, rules, query, credentialLimitTo24Hours, goals: false, ct);
            var byTenant = glucoseReadTenants.ToDictionary(t => t.Tenant.Id);
            people = [.. kept.Items.Select(item => byTenant[item.TenantId])];
            pending = kept.Pending;
            leftOut = kept.LeftOutPending;
        }
        else
        {
            people = await NarrowAsync(subjectId, glucoseReadTenants, query, credentialLimitTo24Hours, ct);
        }

        var review = await ReadReviewAsync(people, days, credentialLimitTo24Hours, ct);
        if (query.Sort is { } sort && PeopleOrder.OrdersReview(sort))
            review.People.Sort((a, b) => PeopleOrder.CompareReview(a, b, sort));
        return review with { PeopleWithRulesPending = pending, PeopleLeftOutPending = leftOut };
    }

    private async Task<TenantReviewResponse> ReadReviewAsync(
        IReadOnlyList<GlucoseReadTenant> glucoseReadTenants, int days, bool credentialLimitTo24Hours, CancellationToken ct)
    {
        var to = _time.GetUtcNow().UtcDateTime;
        var from = to.AddDays(-days);
        var previousFrom = from.AddDays(-days);

        var people = new TenantReviewPerson[glucoseReadTenants.Count];
        await ReadPeopleAsync(
            people.Length,
            async (i, caller, scopes, token) =>
            {
                var (tenant, allowed, membershipLimitTo24Hours, effectivePermissions) = glucoseReadTenants[i];

                TenantReviewPerson Person(TenantReviewUnavailable? unavailable, TenantReviewStatistics? statistics) =>
                    new(tenant.Id, tenant.Slug, tenant.DisplayName, unavailable, statistics);

                if (!Scope.Satisfies(allowed, Scope.ReportsRead))
                {
                    people[i] = Person(TenantReviewUnavailable.NoReportAccess, null);
                }
                else if (MemberScopeResolver.IsHistoryClamped(
                             credentialLimitTo24Hours, membershipLimitTo24Hours, effectivePermissions))
                {
                    people[i] = Person(TenantReviewUnavailable.HistoryLimited, null);
                }
                else
                {
                    people[i] = await TryBuildAsync(
                        tenant,
                        async () => Person(null, await BuildReviewStatisticsAsync(scopes, caller, tenant, days, from, to, previousFrom, token)),
                        () => Person(TenantReviewUnavailable.Failed, null));
                }
            },
            ct);

        return new TenantReviewResponse(
            from, to, previousFrom, from, [.. people], 0, SharedThresholds(people), TenantReviewThresholds.ConsensusSufficientWear);
    }

    /// <summary>
    /// The edges every person with figures in <paramref name="people"/> was measured against; null when two differ, and
    /// the default group's when no one has figures.
    /// </summary>
    internal static TenantReviewThresholds? SharedThresholds(IEnumerable<TenantReviewPerson> people)
    {
        var edges = people.Select(p => p.Statistics?.Thresholds).OfType<TenantReviewThresholds>().Distinct().Take(2).ToList();
        return edges switch
        {
            [] => ThresholdsOf(TargetGroups.Default),
            [var shared] => shared,
            _ => null,
        };
    }

    /// <summary>The band edges of <paramref name="population"/>, which a person's review is measured against.</summary>
    internal static TenantReviewThresholds ThresholdsOf(DiabetesPopulation population)
    {
        var targets = ClinicalTargets.ForPopulation(population);
        return new(
            GlucoseConstants.VeryLowMgdl, targets.TargetLow, targets.TargetHigh, GlucoseConstants.VeryHighMgdl,
            TenantReviewThresholds.ConsensusSufficientWear);
    }

    private async Task<T> TryBuildAsync<T>(TenantRecord tenant, Func<Task<T>> build, Func<T> fallback)
    {
        try
        {
            return await build();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to build the read of tenant {TenantId}", tenant.Id);
            return fallback();
        }
    }

    private async Task<TenantReviewStatistics> BuildReviewStatisticsAsync(
        IServiceScopeFactory scopes, TenantReader caller, TenantRecord tenant, int days, DateTime from, DateTime to,
        DateTime previousFrom, CancellationToken ct)
    {
        await using var scope = TenantJobScope.OpenFor(scopes, PersonReader(caller, tenant, historyClamped: false), AuditEndpoint);
        var services = scope.ServiceProvider;

        return await services.GetRequiredService<ITenantCache>().GetOrSetAsync(
            $"{TenantCacheFamily.Statistics}:review:{days}",
            () => ReadReviewStatisticsAsync(services, from, to, previousFrom, ct),
            TimeSpan.FromMinutes(5),
            ct);
    }

    private static async Task<TenantReviewStatistics> ReadReviewStatisticsAsync(
        IServiceProvider services, DateTime from, DateTime to, DateTime previousFrom, CancellationToken ct)
    {
        var figures = await services.GetRequiredService<ReviewFiguresReader>().ReadAsync(from, to, previousFrom, ct);
        var thresholds = ThresholdsOf(figures.Population);
        var bands = figures.TimeInRange;

        return new TenantReviewStatistics(
            bands,
            figures.Gmi,
            figures.CoefficientOfVariation,
            figures.CgmActivePercent,
            figures.Reliability,
            figures.TimeInRangeChange,
            figures.Population == TargetGroups.Default ? null : figures.Population,
            thresholds,
            bands is null ? null : BandFigure(bands.BelowRange),
            bands is null ? null : BandFigure(bands.VeryLow),
            bands is null ? null : BandFigure(bands.AboveRange),
            bands is null ? null : BandFigure(bands.VeryHigh),
            figures.Gri,
            bands is null ? null : HourlyProfileOf([.. figures.HourlyStats], thresholds.Low),
            figures.CgmActivePercent < TenantReviewThresholds.ConsensusSufficientWear);
    }

    /// <summary>
    /// A band's percentage to one place, rounded as <see cref="PeriodComparisonCalculator"/> rounds, so a band never
    /// reads lower than a band inside it (below range and very low).
    /// </summary>
    internal static double BandFigure(double percent) =>
        ScaledRounding.Round(percent, 1, MidpointRounding.AwayFromZero);

    /// <summary>
    /// The percentiles of each hour of <paramref name="hours"/>, with null for an hour that has too few readings for
    /// <see cref="IStatisticsService.CalculateHourlyPatterns"/> to rank it
    /// (<see cref="StatisticsService.HourlyPatternsMinimumDays"/>, <see cref="StatisticsService.HourlyPatternsMinimumReadings"/>).
    /// </summary>
    internal static TenantReviewHourlyProfile HourlyProfileOf(IReadOnlyList<AveragedStats> hours, double low)
    {
        var shown = Enumerable.Range(0, 24)
            .Select(hour => hours.FirstOrDefault(h => h.Hour == hour) is { } stats
                && stats.DayCount >= StatisticsService.HourlyPatternsMinimumDays
                && stats.Count >= StatisticsService.HourlyPatternsMinimumReadings
                    ? stats.Percentiles
                    : null)
            .ToList();

        List<int?> Of(Func<GlucosePercentiles, double> pick) =>
            [.. shown.Select(p => p is null ? (int?)null : (int)Math.Round(pick(p), MidpointRounding.AwayFromZero))];

        List<int> HoursBelow(IReadOnlyList<int?> values) =>
            [.. Enumerable.Range(0, values.Count).Where(hour => values[hour] < low)];

        var lows = Of(p => p.P5);
        var medians = Of(p => p.P50);
        var highs = Of(p => p.P95);
        return new TenantReviewHourlyProfile(
            lows, Of(p => p.P25), medians, Of(p => p.P75), highs,
            HourOf(medians, lowest: true), HourOf(highs, lowest: false),
            HoursBelow(lows), HoursBelow(medians));
    }

    /// <summary>The first hour of <paramref name="values"/> that holds its lowest or highest value; null when none holds one.</summary>
    private static int? HourOf(IReadOnlyList<int?> values, bool lowest)
    {
        int? hour = null;
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is not { } value)
                continue;
            if (hour is not { } best || (lowest ? value < values[best] : value > values[best]))
                hour = i;
        }

        return hour;
    }

    private AsyncServiceScope OpenTenantScope(TenantRecord tenant, bool historyClamped) =>
        OpenTenantScope(_scope, tenant, historyClamped, AuditEndpoint);

    /// <summary>
    /// A scope that reads <paramref name="tenant"/> as the caller of <paramref name="scope"/>. The caller's request
    /// never passed through MemberScopeMiddleware for this tenant, so its clamp here is the one the membership
    /// decides, and every read goes through the scope.
    /// </summary>
    internal static AsyncServiceScope OpenTenantScope(IServiceProvider scope, TenantRecord tenant, bool historyClamped, string actor) =>
        TenantJobScope.OpenFor(scope, PersonReader(TenantReader.Of(scope), tenant, historyClamped), actor);

    private static TenantReader PersonReader(TenantReader caller, TenantRecord tenant, bool historyClamped) =>
        caller
            .ForTenant(new TenantContext(tenant.Id, tenant.Slug, tenant.DisplayName, true, tenant.IsDemo))
            .ClampedToDay(historyClamped);

    /// <summary>
    /// Display order: people with a reason for attention first, by their most severe reason, then
    /// everyone by name.
    /// </summary>
    internal static int CompareForDisplay(TenantOverviewItem a, TenantOverviewItem b)
    {
        var aSeverity = MostSevere(a);
        var bSeverity = MostSevere(b);
        if (aSeverity.HasValue != bSeverity.HasValue)
            return aSeverity.HasValue ? -1 : 1;
        if (aSeverity.HasValue && aSeverity != bSeverity)
            return bSeverity!.Value.CompareTo(aSeverity.Value);

        var byName = StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName);
        return byName != 0 ? byName : StringComparer.OrdinalIgnoreCase.Compare(a.Slug, b.Slug);
    }

    private static NotificationUrgency? MostSevere(TenantOverviewItem item) =>
        item.Attention.Count == 0 ? null : item.Attention.Max(r => r.Level);

    public async Task<IReadOnlyList<GlucoseReadTenant>> GetGlucoseReadTenantsAsync(
        Guid subjectId, CancellationToken ct = default)
    {
        var memberships = await _members.ListMembershipsOfSubjectAsync(subjectId, _time.GetUtcNow().UtcDateTime, ct);

        var result = new List<GlucoseReadTenant>();
        foreach (var (tenant, membership) in memberships)
        {
            if (!tenant.IsActive) continue;

            var effectivePermissions = membership.EffectivePermissions().ToHashSet();
            var allowed = MemberScopeResolver.ResolveForMember(effectivePermissions);
            if (!Scope.Satisfies(allowed, Scope.GlucoseRead)) continue;

            result.Add(new GlucoseReadTenant(
                tenant, allowed, membership.LimitTo24Hours, effectivePermissions));
        }

        return result;
    }

    public async Task<TenantPersonDetail?> GetPersonAsync(
        Guid? subjectId, Guid tenantId,
        OverviewRuleSet rules,
        bool credentialLimitTo24Hours = false,
        CancellationToken ct = default,
        bool goals = false)
    {
        if (subjectId is not { } subject)
            return null;

        var readable = (await GetGlucoseReadTenantsAsync(subject, ct))
            .FirstOrDefault(t => t.Tenant.Id == tenantId);
        if (readable is null)
            return null;

        var tenant = readable.Tenant;
        var access = ItemAccess.Of(readable, credentialLimitTo24Hours, goals);
        var to = _time.GetUtcNow().UtcDateTime;
        var from = to - PersonWindow;

        var run = await BeginRulesAsync(subject, rules, PeopleQuery.Empty, [readable], credentialLimitTo24Hours, goals, ct);
        await using var scope = OpenTenantScope(tenant, access.HistoryClamped);
        var services = scope.ServiceProvider;

        var person = (await BuildItemAsync(services, readable, access, run, ct)).Item;
        run?.Finish();
        var readings = await services.GetRequiredService<ICanonicalGlucoseService>().GetWindowAsync(from, to, ct);
        var entries = access.Therapy ? await ReadEntriesAsync(services, from, to, ct) : null;

        return new TenantPersonDetail(person, ThinToBuckets(readings), entries, from, to);
    }

    public async Task<TenantReviewResponse?> GetPersonReviewAsync(
        Guid? subjectId, Guid tenantId, int days,
        bool credentialLimitTo24Hours = false,
        CancellationToken ct = default)
    {
        if (subjectId is not { } subject)
            return null;

        var readable = (await GetGlucoseReadTenantsAsync(subject, ct))
            .FirstOrDefault(t => t.Tenant.Id == tenantId);
        return readable is null ? null : await ReadReviewAsync([readable], days, credentialLimitTo24Hours, ct);
    }

    private static async Task<List<TenantPersonEntry>> ReadEntriesAsync(
        IServiceProvider services, DateTime from, DateTime to, CancellationToken ct)
    {
        var boluses = await services.GetRequiredService<IBolusRepository>().GetAsync(
            from, to, device: null, source: null, limit: PersonEntryLimit, kind: BolusKind.Manual, ct: ct);
        var intakes = await services.GetRequiredService<ICarbIntakeRepository>().GetAsync(
            from, to, device: null, source: null, limit: PersonEntryLimit, ct: ct);

        return boluses
            .Select(b => new TenantPersonEntry(TenantPersonEntryKind.Bolus, b.Timestamp, b.Insulin, null))
            .Concat(intakes.Select(c => new TenantPersonEntry(TenantPersonEntryKind.Carbs, c.Timestamp, null, c.Carbs)))
            .OrderByDescending(e => e.Timestamp)
            .Take(PersonEntryLimit)
            .ToList();
    }

    /// <summary>
    /// What the caller may see of one tenant's item, and the clamp it is read under. <paramref name="Therapy"/> is the
    /// insulin and carbs, <paramref name="Profile"/> the therapy profile. <paramref name="Goals"/> is true
    /// when the read asked for goals and the caller may read reports there, as the person's own goals read needs.
    /// </summary>
    private readonly record struct ItemAccess(
        bool Alerts, bool Therapy, bool Devices, bool Profile, bool Goals, bool HistoryClamped)
    {
        public static ItemAccess Of(GlucoseReadTenant readable, bool credentialLimitTo24Hours, bool goals = false) => new(
            Scope.Satisfies(readable.AllowedScopes, Scope.AlertsRead),
            Scope.Satisfies(readable.AllowedScopes, Scope.TreatmentsRead),
            Scope.Satisfies(readable.AllowedScopes, Scope.DevicesRead),
            Scope.Satisfies(readable.AllowedScopes, Scope.TherapyRead),
            goals && Scope.Satisfies(readable.AllowedScopes, Scope.ReportsRead),
            MemberScopeResolver.IsHistoryClamped(
                credentialLimitTo24Hours, readable.MembershipLimitTo24Hours, readable.EffectivePermissions));
    }

    /// <summary>A person's item as the run judged it.</summary>
    /// <param name="Item">The item as the overview returns it.</param>
    /// <param name="MatchesFilters">Whether every fact filter of the run matched for them (<see cref="ViewerJudgement.MatchesFilters"/>).</param>
    private readonly record struct BuiltItem(TenantOverviewItem Item, bool MatchesFilters);

    private async Task<BuiltItem> BuildItemAsync(
        IServiceProvider services, GlucoseReadTenant readable, ItemAccess access, IViewerFlagRuleRun? rules, CancellationToken ct) =>
        await ItemOfAsync(services, readable, access, await ReadPersonAsync(services, access, ct), rules, ct);

    /// <summary>What the overview reads of one person.</summary>
    private sealed record PersonReads(
        DateTime NowUtc,
        SensorGlucose? Latest,
        SensorGlucose? LastUsable,
        IReadOnlyList<SensorGlucose> Recent,
        int? ActiveAlertCount,
        AlertRuleSeverity? HighestSeverity,
        IReadOnlyList<string>? ActiveAlertNames,
        List<V4TrackerStatus>? Trackers,
        IReadOnlyList<TrackerInstance>? ActiveTrackers,
        TenantOverviewTherapy? Therapy,
        OnBoardFigures? OnBoard,
        TenantOverviewDevices? Devices,
        LastPumpLevels? Pump,
        GlucoseStatusBounds Bounds,
        IReadOnlyList<Goal>? Goals,
        DateOnly? Today,
        decimal? GlucoseRate,
        double? GlucoseChange);

    /// <summary>
    /// The longest a person's goals are kept for the overview (<see cref="KeptGoals"/>). Every goal write clears the
    /// keep (<see cref="TenantCacheFamily.Goals"/>), so the life bounds only what no write announces: the date a due
    /// goal is judged against, and a site's changed time zone.
    /// </summary>
    internal static readonly TimeSpan GoalsKeep = TimeSpan.FromMinutes(1);

    /// <summary>The key of <see cref="KeptGoals"/> in the person's cache.</summary>
    private const string GoalsKey = TenantCacheFamily.Goals + ":overview";

    /// <summary>
    /// Every goal of a person's site, and the site's time zone when a goal in force has a due date
    /// (<paramref name="Dated"/>), which only then is read.
    /// </summary>
    private sealed record KeptGoals(IReadOnlyList<Goal> All, bool Dated, TimeZoneInfo? Zone);

    /// <summary>
    /// The person's goals in <paramref name="services"/>, from the person's cache for readers who see the same rows
    /// (<see cref="ITenantCache"/>): the rows are the site's, the same for every reader of a partition, and the caller's
    /// scopes gate the read before it. A reader limited to 24 hours has no partition and reads them on every call.
    /// </summary>
    private static Task<KeptGoals> ReadGoalsAsync(IServiceProvider services, CancellationToken ct) =>
        services.GetRequiredService<ITenantCache>().GetOrSetAsync(
            GoalsKey,
            async () =>
            {
                var all = await services.GetRequiredService<IGoalRepository>().GetAllAsync(ct);
                var dated = all.Any(g => g.State == GoalState.Active && g.DueOn is not null);
                return new KeptGoals(all, dated, dated ? await GoalJudge.ZoneAsync(services, ct) : null);
            },
            GoalsKeep,
            ct);

    /// <summary>
    /// The person's reads in <paramref name="services"/>, the scope opened for them, all on one connection the scope holds
    /// until they are done (<see cref="ScopeConnection"/>), which is back in the pool before the person waits to be
    /// judged. Judges nothing.
    /// </summary>
    private async Task<PersonReads> ReadPersonAsync(IServiceProvider services, ItemAccess access, CancellationToken ct)
    {
        await using var held = await services.GetRequiredService<ScopeConnection>().HoldConnectionAsync(ct);
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        var canonical = services.GetRequiredService<ICanonicalGlucoseService>();
        // The overview's trace and latest reading cannot mark a reading invalid, so they leave invalid ones out.
        var recent = (await canonical.GetRecentAsync(nowUtc - TraceWindow, ct)).Where(r => r.IsTrusted()).ToList();
        // The recent read is newest first and bounded as GetLatestTrustedAsync is, so its first reading is the latest whenever it has one.
        var latest = await canonical.GetPrimaryAsync(nowUtc, ct)
            ?? (recent.Count > 0 ? recent[0] : await canonical.GetLatestTrustedAsync(ct));

        // As for signal loss, a reading without a value does not end the silence since the last one that has one.
        var lastUsable = latest is null || latest.HasUsableValue() ? latest
            : recent.Find(r => r.HasUsableValue())
                ?? await canonical.GetLatestUsableAsync(DateTime.UnixEpoch, latest.Timestamp, ct);

        await using var db = await services
            .GetRequiredService<INocturneDbContextFactory>()
            .CreateAsync(ct);

        int? activeAlertCount = null;
        AlertRuleSeverity? highestSeverity = null;
        IReadOnlyList<string>? activeAlertNames = null;
        List<V4TrackerStatus>? trackers = null;
        IReadOnlyList<TrackerInstance>? activeTrackers = null;
        if (access.Alerts)
        {
            var activeExcursions = await db.AlertExcursions.AsNoTracking()
                .Include(e => e.AlertRule)
                .OfCondition(includeTest: true)
                .Where(e => e.EndedAt == null)
                .ToListAsync(ct);

            activeAlertCount = activeExcursions.Count;
            // AlertRuleSeverity orders Critical=0 < Warning < Info, so the first is the most severe.
            var activeRules = activeExcursions
                .Where(e => e.AlertRule is not null)
                .Select(e => e.AlertRule!)
                .OrderBy(r => AlertRuleMapper.Readable(r.Severity))
                .ThenBy(r => r.SortOrder)
                .ThenBy(r => r.Name, StringComparer.Ordinal)
                .ToList();
            highestSeverity = activeRules.Count > 0 ? AlertRuleMapper.Readable(activeRules[0].Severity) : null;
            activeAlertNames = activeRules.Select(r => r.Name).Distinct(StringComparer.Ordinal).ToList();

            activeTrackers = await services.GetRequiredService<ITrackerRepository>().GetActiveInstancesAsync(ct);
            trackers = TrackerStatusCondenser.Condense(activeTrackers, nowUtc);
        }

        TenantOverviewTherapy? therapy = null;
        OnBoardFigures? onBoard = null;
        if (access.Therapy)
        {
            onBoard = await OnBoardFigures.ReadAsync(
                services.GetRequiredService<IIobCobReader>(), new DateTimeOffset(nowUtc), ct);
            therapy = new TenantOverviewTherapy(
                onBoard.Insulin ?? 0, onBoard.Insulin is not null, onBoard.Carbs ?? 0, onBoard.Carbs is not null);
        }

        TenantOverviewDevices? devices = null;
        LastPumpLevels? pump = null;
        if (access.Devices)
        {
            pump = await LastPumpLevels.ReadAsync(services.GetRequiredService<IPumpSnapshotRepository>(), asOf: null, ct);
            devices = new TenantOverviewDevices(
                pump?.Reservoir, pump?.ReservoirMills?.ToUtcDateTime(),
                pump?.BatteryPercent, pump?.BatteryMills?.ToUtcDateTime());
        }

        var bounds = await _classifier.ResolveThresholdsAsync(
            await services.GetRequiredService<IAlertRepository>().GetEnabledRulesAsync(ct),
            access.Profile ? services.GetRequiredService<ITargetRangeResolver>() : null,
            nowUtc,
            ct);

        // The goals table is not clamped, so a caller limited to 24 hours reads the goals and is told why each has no progress.
        var goals = access.Goals ? await ReadGoalsAsync(services, ct) : null;

        // A rate on a reading older than the gap is not the person's rate now (CurrentStatusDataset.RowOf drops it), so it is not read.
        var glucoseRate = lastUsable is null || nowUtc - lastUsable.Timestamp > ReadingTrend.MaxGap
            ? null
            : (await ReadingTrend.ForAsync(lastUsable, canonical, ct)).Rate;
        var glucoseChange = latest is null
            ? null
            : await CurrentGlucoseChange.ForAsync(latest, canonical, _logger, ct);
        return new PersonReads(
            nowUtc, latest, lastUsable, recent, activeAlertCount, highestSeverity, activeAlertNames, trackers, activeTrackers, therapy, onBoard, devices, pump,
            bounds, goals?.All,
            goals is { Dated: true } ? GoalJudge.TodayIn(goals.Zone, new DateTimeOffset(nowUtc)) : null, glucoseRate, glucoseChange);
    }

    /// <summary>
    /// The person's item from <paramref name="reads"/>, judged by <paramref name="rules"/> in <paramref name="services"/>,
    /// the scope the reads were read in.
    /// </summary>
    private async Task<BuiltItem> ItemOfAsync(
        IServiceProvider services, GlucoseReadTenant readable, ItemAccess access, PersonReads reads, IViewerFlagRuleRun? rules,
        CancellationToken ct)
    {
        var tenant = readable.Tenant;
        var latest = reads.Latest;
        var reading = latest is null || !latest.HasUsableValue()
            ? null
            : new TenantOverviewReading(
                latest.Mgdl, reads.GlucoseChange, latest.Direction, latest.TrendRate, latest.Timestamp, latest.OutsideSensorRange);

        // tenant.LastReadingAt is denormalised from glucose rows RLS never sees, so a clamped
        // caller must not read an older reading's time off it. It counts readings without a value too.
        var lastReadingAt = reads.LastUsable?.Timestamp
            ?? (access.HistoryClamped || latest is not null ? null : tenant.LastReadingAt);

        var status = _classifier.Classify(
            reading?.Mgdl, reading?.Timestamp, lastReadingAt, reads.Bounds, reads.NowUtc);

        var attention = BuildAttention(
            status, lastReadingAt, reads.ActiveAlertCount, reads.HighestSeverity, reads.Trackers, reads.NowUtc,
            reads.ActiveAlertNames);
        var matchesFilters = true;
        TenantOverviewGoals? goals = null;
        if (rules is not null)
        {
            var judged = await rules.JudgeAsync(
                readable, services, reads.LastUsable, reads.ActiveTrackers, reads.Pump, reads.OnBoard, ct, reads.Goals, reads.Today, reads.GlucoseRate);
            matchesFilters = judged.MatchesFilters;
            goals = judged.Goals;
            attention = attention
                .Concat(judged.Reasons)
                .OrderByDescending(r => r.Level)
                .ToList();
        }

        return new BuiltItem(new TenantOverviewItem(
            tenant.Id, tenant.Slug, tenant.DisplayName,
            lastReadingAt,
            reading, status, reads.Bounds.Thresholds,
            reads.ActiveAlertCount, reads.HighestSeverity,
            ThinToBuckets(reads.Recent),
            reads.Therapy, reads.Devices, reads.Trackers,
            attention,
            FirstGroupId: null)
        { Goals = goals }, matchesFilters);
    }

    /// <summary>Oldest first, the newest reading with a usable value of each 5-minute bucket.</summary>
    internal static List<TenantOverviewPoint> ThinToBuckets(IEnumerable<SensorGlucose> readings)
    {
        var sorted = readings.Where(r => r.HasUsableValue()).OrderBy(r => r.Timestamp).ToList();
        var starts = GlucoseGaps.StartsAcrossBuckets(sorted, GlucoseGaps.Mark(sorted), (long)TraceBucket.TotalMilliseconds);
        return sorted
            .Select((Reading, i) => (Reading, StartsRun: starts[i]))
            .GroupBy(r => r.Reading.Timestamp.Ticks / TraceBucket.Ticks)
            .Select(g => new TenantOverviewPoint(g.Last().Reading.Timestamp, g.Last().Reading.Mgdl, g.First().StartsRun))
            .ToList();
    }

    /// <summary>Most severe first. A plain high is not a reason: the alert rules cover it.</summary>
    internal static List<TenantOverviewAttention> BuildAttention(
        GlucoseStatus status,
        DateTime? lastReadingAt,
        int? activeAlertCount,
        AlertRuleSeverity? highestSeverity,
        List<V4TrackerStatus>? trackers,
        DateTime nowUtc,
        IReadOnlyList<string>? activeAlertNames = null)
    {
        var reasons = new List<TenantOverviewAttention>();

        switch (status)
        {
            case GlucoseStatus.UrgentLow:
                reasons.Add(new(TenantOverviewAttentionKind.GlucoseOutOfRange, NotificationUrgency.Urgent));
                break;
            case GlucoseStatus.Low:
            case GlucoseStatus.UrgentHigh:
                reasons.Add(new(TenantOverviewAttentionKind.GlucoseOutOfRange, NotificationUrgency.Hazard));
                break;
        }

        if (status == GlucoseStatus.Stale || lastReadingAt is null)
        {
            int? minutes = lastReadingAt is { } at
                ? (int)Math.Max(0, Math.Floor((nowUtc - at).TotalMinutes))
                : null;
            reasons.Add(new(TenantOverviewAttentionKind.NoRecentReading, NotificationUrgency.Warn, minutes));
        }

        if (activeAlertCount > 0)
        {
            var level = highestSeverity.ToUrgency();
            reasons.Add(new(TenantOverviewAttentionKind.ActiveAlert, level) { AlertNames = activeAlertNames });
        }

        foreach (var tracker in trackers ?? [])
        {
            if (tracker.Urgency is { } urgency && urgency >= NotificationUrgency.Warn)
            {
                reasons.Add(new(
                    TenantOverviewAttentionKind.TrackerDue, urgency,
                    TrackerName: tracker.Name, HoursUntilEvent: tracker.HoursUntilEvent));
            }
        }

        return reasons.OrderByDescending(r => r.Level).ToList();
    }
}
