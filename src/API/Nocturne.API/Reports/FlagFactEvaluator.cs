using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Nocturne.API.Extensions;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using Nocturne.Core.Models.Identity;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Reports;

/// <summary>What a condition found for one person.</summary>
internal enum FlagOutcome
{
    Matched,

    NotMatched,

    /// <summary>The fact has no value in the range. Never a match: missing data is the fixed set's to flag.</summary>
    NoData,

    /// <summary>
    /// The data covers less than <see cref="DataSufficiencyAssessment.MinimumCompleteness"/> of the range. Judged on
    /// the data there is: <see cref="FlagJudgement.Matches"/> says whether it matched, and the coverage is stated.
    /// </summary>
    TooLittleData,

    /// <summary>The caller may not read the fact for the person (<see cref="FlagUncheckable"/>); nothing was read.</summary>
    CannotBeChecked,
}

/// <summary>Why a condition cannot be checked for a person.</summary>
internal enum FlagUncheckable
{
    /// <summary>The caller reads only the last 24 hours of the person.</summary>
    HistoryLimited,

    /// <summary>The caller lacks a scope the fact needs (<see cref="FlagJudgement.MissingScope"/>).</summary>
    MissingScope,
}

/// <summary>
/// The person's own target range a figure was measured against, in mg/dL. With <paramref name="VariesOverDay"/> the range
/// changes over the day, so <paramref name="Low"/> and <paramref name="High"/> are its widest edges.
/// </summary>
internal sealed record FlagBound(double Low, double High, bool VariesOverDay);

/// <summary>One condition judged for one person.</summary>
/// <param name="Outcome">What the condition found: a match or none, no or too little data, or that it cannot be checked.</param>
/// <param name="Matches">Whether the figure met the comparison; true only for a match, or too little data that matched.</param>
/// <param name="Value">The figure, in the fact's unit (mg/dL for glucose); null when there is none.</param>
/// <param name="Window">The range a period fact was read over; null for a live fact and where nothing was read.</param>
/// <param name="Bound">For an own-range fact, the range it was measured against.</param>
/// <param name="Coverage">For a fact with a coverage field, the percent of the range the data covers.</param>
/// <param name="Uncheckable">Why the caller cannot check the fact; null when they can.</param>
/// <param name="MissingScope">The scope the caller lacks, when <paramref name="Uncheckable"/> is a missing scope.</param>
internal sealed record FlagJudgement(
    FlagOutcome Outcome,
    bool Matches,
    double? Value,
    ReportWindow? Window,
    FlagBound? Bound,
    double? Coverage,
    FlagUncheckable? Uncheckable,
    string? MissingScope)
{
    /// <summary>For a consensus-range fact, the range of the person's target group it was measured against.</summary>
    public FlagBound? ConsensusRange { get; init; }

    /// <summary>
    /// The edges, in mg/dL, of the consensus band <paramref name="band"/> a judgement counted: the band's own, or for a
    /// band of the target range, whose edges follow the person's target group, those of <paramref name="consensusRange"/>,
    /// the range the judgement read. Null when the band has no edges of its own and no range was read.
    /// </summary>
    public static CustomReportFlagFactBand? EdgesOf(CustomReportFlagFactBand band, FlagBound? consensusRange) =>
        band.FromMgdl is not null || band.ToMgdl is not null ? band
        : consensusRange is not { } range ? null
        : band.Kind switch
        {
            FlagFactBandKind.Below => band with { ToMgdl = range.Low },
            FlagFactBandKind.Above => band with { FromMgdl = range.High },
            _ => band with { FromMgdl = range.Low, ToMgdl = range.High },
        };

    public static readonly FlagJudgement HistoryLimited =
        new(FlagOutcome.CannotBeChecked, false, null, null, null, null, FlagUncheckable.HistoryLimited, null);

    public static FlagJudgement WithoutScope(string scope) =>
        new(FlagOutcome.CannotBeChecked, false, null, null, null, null, FlagUncheckable.MissingScope, scope);
}

/// <summary>
/// The reads the People overview already made for a person, which the current status facts and the pump's device
/// status facts are judged on.
/// </summary>
/// <param name="Latest">The newest glucose reading; null where there is none.</param>
/// <param name="ActiveTrackers">The running trackers; null where the caller may not read them.</param>
/// <param name="Pump">The newest pump snapshot; null where there is none or the caller may not read it.</param>
/// <param name="OnBoard">Insulin and carbs on board now; null where the caller may not read treatments.</param>
/// <param name="GlucoseRate">The rate of change of <paramref name="Latest"/> in mg/dL per minute (<see cref="Nocturne.API.Services.Alerts.ReadingTrend"/>); null when it has none.</param>
internal sealed record FlagLiveReads(
    SensorGlucose? Latest, IReadOnlyList<TrackerInstance>? ActiveTrackers, PumpSnapshot? Pump, OnBoardFigures? OnBoard,
    decimal? GlucoseRate);

/// <summary>What one overview read's judging found for a person.</summary>
internal enum FlagPersonState
{
    /// <summary>Every condition judged (<see cref="FlagPersonJudging.Judgements"/>).</summary>
    Judged,

    /// <summary>A read is not kept, or is past its life. It is read in the background.</summary>
    Pending,

    /// <summary>The kept read failed. The person carries the fixed set until the keep runs out.</summary>
    Failed,
}

/// <summary>
/// A person's judging: every condition that applies to them, in the order <see cref="FlagFactEvaluator.FlagJudging.JudgeAsync"/>
/// was given them, then the person's own conditions, each over its days to now, then each over the same days before.
/// The conditions held for everyone and the person's own are judged apart, and neither state decides the other.
/// <see cref="Judgements"/> has a judgement in every place only when both states are judged: a read that was not served
/// leaves its places empty. <see cref="OfAll"/> is empty unless <see cref="State"/> is judged, and <see cref="Own"/> and
/// <see cref="OwnPrevious"/> unless <see cref="OwnState"/> is.
/// </summary>
internal sealed record FlagPersonJudging(FlagPersonState State, IReadOnlyList<FlagJudgement> Judgements)
{
    /// <summary>How many of <see cref="Judgements"/> are the person's own conditions over their days to now.</summary>
    public int OwnCount { get; init; }

    /// <summary>What the judging found for the person's own conditions.</summary>
    public FlagPersonState OwnState { get; init; } = FlagPersonState.Judged;

    private int Shared => Judgements.Count - 2 * OwnCount;

    /// <summary>The conditions the judging holds for everyone, as they apply to the person.</summary>
    public IEnumerable<FlagJudgement> OfAll => State == FlagPersonState.Judged ? Judgements.Take(Shared) : [];

    /// <summary>The person's own conditions, each over its days to now.</summary>
    public IEnumerable<FlagJudgement> Own => OwnState == FlagPersonState.Judged ? Judgements.Skip(Shared).Take(OwnCount) : [];

    /// <summary>The person's own conditions, each over the same number of days before <see cref="Own"/>'s.</summary>
    public IEnumerable<FlagJudgement> OwnPrevious => OwnState == FlagPersonState.Judged ? Judgements.Skip(Shared + OwnCount) : [];

    public static readonly FlagPersonJudging Pending = new(FlagPersonState.Pending, []);

    public static readonly FlagPersonJudging Failed = new(FlagPersonState.Failed, []);
}

/// <summary>
/// One read of a dataset for one person: its stat tiles row over the window (the last N days, or a live fact's default
/// range, to the read), when it was read, and what it took from the tenant.
/// </summary>
internal sealed record FlagFigures(IReadOnlyDictionary<string, object?> Row, ReportWindow Window, DateTimeOffset ReadAt, ReportReadLog ReadLog);

/// <summary>
/// A read as the person's cache keeps it. <see cref="Figures"/> is null when the read failed, so the failure is kept,
/// and logged, once per keep.
/// </summary>
internal sealed record FlagFactKeep(FlagFigures? Figures, DateTimeOffset ReadAt)
{
    /// <summary>
    /// On a keep of the days before a condition's days to now: the figures of the days to now it was read back from.
    /// The two are one pair, which serves while the keep of the days to now is read again.
    /// </summary>
    public FlagFigures? ToNow { get; init; }
}

/// <summary>
/// Judges flag conditions for the people a caller follows, by the reports engine: each fact is read by its dataset,
/// for the person's tenant, under the caller's scopes there, exactly as a custom report's figures panel reads it, so
/// the two give one figure for one person and range.
/// </summary>
/// <remarks>
/// <para>
/// Conditions that name one dataset query over one range share one read (<see cref="FlagFactCondition.ReadKey"/>), so
/// the glucose of a range is read once however many facts and values are taken from it. A read's figures are kept in
/// the person's local <see cref="ITenantCache"/> tier and compared with each condition on every call, so a changed
/// value costs no read. The local tier, unlike the distributed one, is not cleared by each glucose write, which would
/// leave a person whose data arrives every few minutes never judged. Its key holds the read key, the fields asked for
/// as the dataset reads by them (<see cref="IReportDataset.ReadVariant"/>) and the scopes it was read under, which
/// decide the fields the row holds. A keep serves for <see cref="KeepLife"/> after its own read by
/// <see cref="TimeProvider"/>.
/// </para>
/// <para>
/// A person's own conditions (their goals) are judged beside the conditions held for everyone and never decide them: a
/// goal's read that is pending or failed leaves the rules and filters as they are. Each side takes the keep its own
/// conditions name, so a goal and a flag rule share a read exactly when their keys are equal (one read key, one read
/// variant, one set of scopes). Each own condition is judged over the same days before too, on a keep read back from
/// the instant the keep of its days to now was read: the two periods meet, as they do where a goal is judged by two
/// reads at one instant (<see cref="Goals.GoalJudge"/>). The keep of the days before holds the figures it was read back
/// from, so once the days to now are read again the earlier pair serves until the days before are read back from them:
/// a keep's refresh never leaves a goal pending.
/// </para>
/// <para>
/// A caller never reads a dataset and never waits on a read. The facts an <see cref="ILiveFactDataset"/> takes, when
/// the overview's own reads decide them (<see cref="ILiveFactDataset.LiveRowOf"/>), are judged on those reads on
/// every call. Every other fact is served from its keep. A person whose keep is missing or
/// past its life is pending: the read runs in the background (<see cref="FlagFactReads"/>), and the person is judged
/// on a later call. A keep of figures past <see cref="RefreshAfter"/> of its life is served and read again in the
/// background, so a page that polls does not see it run out. A failed keep is read again only once its life is over.
/// </para>
/// <para>
/// A caller limited to 24 hours for a person, or lacking a fact's scopes (<see cref="FlagFacts.Scopes"/>), is not read
/// at all. A caller gets one read-audit row per person for each period keep they are judged on (one more where a
/// person's own conditions are judged on a keep the caller was audited on before), and for live facts,
/// read by the overview or kept, one per <see cref="PeriodKeep"/>. A pending or failed person gets none. A read counts
/// as audited for a caller only once its row is enqueued.
/// </para>
/// </remarks>
internal sealed class FlagFactEvaluator(
    IReportDatasetRegistry registry,
    ReportSpecValidator validator,
    FlagFactReads reads,
    IServiceProvider scope,
    IAuditContext audit,
    IHttpContextAccessor httpContextAccessor,
    TimeProvider time)
{
    /// <summary>The audit actor of a person's scope, and the read-audit row's endpoint.</summary>
    internal const string AuditEndpoint = "service:flag-facts";

    private TimeProvider Time => time;

    private FlagFactReads Reads => reads;

    /// <summary>
    /// The longest a period read's figures are kept, and so the longest an insulin figure made from the old basal stays
    /// after a profile save. A save clears no keep: it would leave the person pending, and the local tier is each
    /// instance's own, so it would clear only the instance that took the save.
    /// </summary>
    internal static readonly TimeSpan PeriodKeep = TimeSpan.FromMinutes(15);

    /// <summary>The longest the figures of a live fact the overview does not read itself are kept.</summary>
    internal static readonly TimeSpan LiveKeep = TimeSpan.FromMinutes(5);

    /// <summary>The most <see cref="KeepLife"/> takes off the longest keep of a kind, as a share of it.</summary>
    internal const double KeepSpread = 1.0 / 3.0;

    /// <summary>
    /// The share of a keep's life after which a call that serves its figures reads it again in the background. The
    /// shortest live life less this share of it (200 s less 133 s) is longer than the minute between a page's polls, so
    /// a polled keep never runs out.
    /// </summary>
    internal const double RefreshAfter = 2.0 / 3.0;

    /// <summary>
    /// How long the figures of <paramref name="readKey"/> for <paramref name="tenantId"/> are kept: <see cref="PeriodKeep"/>
    /// or <see cref="LiveKeep"/> by <paramref name="kind"/>, less an offset under <see cref="KeepSpread"/> of it from a
    /// stable hash of the two.
    /// </summary>
    /// <remarks>
    /// One call reads every person it judges at one instant. Kept for one fixed time, their figures would all run out
    /// together, and the call after would read every person again at once. The offset spreads those reads.
    /// </remarks>
    internal static TimeSpan KeepLife(Guid tenantId, string readKey, ReportFlagFactKind kind)
    {
        var longest = kind == ReportFlagFactKind.Live ? LiveKeep : PeriodKeep;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{tenantId:N}|{readKey}"));
        var offset = BinaryPrimitives.ReadUInt64LittleEndian(hash) % (ulong)(longest.Ticks * KeepSpread);
        return longest - TimeSpan.FromTicks((long)offset);
    }

    /// <inheritdoc cref="FlagFactCondition.Check"/>
    public (FlagFactCondition? Condition, IReadOnlyList<ReportSpecError> Errors) Check(FlagCondition condition) =>
        FlagFactCondition.Check(condition, validator, registry);

    /// <summary>
    /// A flag rule checked as <see cref="Check"/> checks a condition. A rule holds only the dataset's name, and its value
    /// is in the fact's own unit (mg/dL for glucose), so the unit is the fact's.
    /// </summary>
    public (FlagFactCondition? Condition, IReadOnlyList<ReportSpecError> Errors) CheckRule(
        string dataset, string field, int? days, FlagRuleComparison comparison, double value) =>
        CheckRule(dataset, field, days, comparison == FlagRuleComparison.Below ? FlagComparison.Below : FlagComparison.Above, value);

    /// <summary>A fact compared with a value by any of the engine's comparisons, checked as <see cref="CheckRule(string, string, int?, FlagRuleComparison, double)"/> checks a flag rule.</summary>
    public (FlagFactCondition? Condition, IReadOnlyList<ReportSpecError> Errors) CheckRule(
        string dataset, string field, int? days, FlagComparison comparison, double value) =>
        CheckRule(registry, validator, dataset, field, days, comparison, value);

    /// <inheritdoc cref="CheckRule(string, string, int?, FlagComparison, double)"/>
    internal static (FlagFactCondition? Condition, IReadOnlyList<ReportSpecError> Errors) CheckRule(
        IReportDatasetRegistry registry, ReportSpecValidator validator,
        string dataset, string field, int? days, FlagComparison comparison, double value)
    {
        var unit = registry.Find(dataset) is { } named
            ? FlagFacts.Of(named).FirstOrDefault(f => f.Name == field)?.ResolveUnit(useMmol: false).Unit
            : null;
        var condition = new FlagCondition(
            JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["name"] = dataset }),
            field,
            days,
            comparison,
            value,
            unit);
        return FlagFactCondition.Check(condition, validator, registry);
    }

    /// <summary>
    /// Why <paramref name="condition"/> cannot be checked for <paramref name="person"/>, or null when it can: the person
    /// is limited to 24 hours as the overview decides it (<see cref="MemberScopeResolver.IsHistoryClamped(bool, bool, IEnumerable{string})"/>), or the
    /// caller lacks a scope the fact needs there.
    /// </summary>
    public static FlagJudgement? Uncheckable(GlucoseReadTenant person, FlagFactCondition condition, bool credentialLimitTo24Hours) =>
        Uncheckable(
            person.AllowedScopes,
            MemberScopeResolver.IsHistoryClamped(credentialLimitTo24Hours, person.MembershipLimitTo24Hours, person.EffectivePermissions),
            condition);

    /// <summary>
    /// Why <paramref name="condition"/> cannot be checked by a reader holding <paramref name="granted"/>, or null when it
    /// can: the reader is limited to 24 hours, or lacks a scope the fact needs.
    /// </summary>
    public static FlagJudgement? Uncheckable(IEnumerable<string> granted, bool historyLimited, FlagFactCondition condition)
    {
        if (historyLimited)
            return FlagJudgement.HistoryLimited;
        return FlagFacts.Scopes(condition.Dataset, condition.Field).FirstOrDefault(s => !Scope.Satisfies(granted, s)) is { } missing
            ? FlagJudgement.WithoutScope(missing)
            : null;
    }

    /// <summary>The judging of <paramref name="conditions"/> for the people of one overview read.</summary>
    public FlagJudging Begin(IReadOnlyList<FlagFactCondition> conditions, bool credentialLimitTo24Hours)
    {
        var http = httpContextAccessor.HttpContext;
        var viewer = $"{audit.SubjectId:N}|{audit.TokenId:N}|{http?.GetAuthContext()?.CredentialFingerprint}";
        return new FlagJudging(this, conditions, credentialLimitTo24Hours, viewer, http);
    }

    /// <summary>
    /// One overview read's judging. Its people are judged one at a time, on the request's own flow, each by the
    /// conditions that apply to them, so conditions that apply to different people still share reads and keeps.
    /// </summary>
    internal sealed class FlagJudging
    {
        private readonly FlagFactEvaluator _evaluator;
        private readonly IReadOnlyList<FlagFactCondition> _conditions;
        private readonly bool _credentialLimitTo24Hours;
        private readonly string _viewer;
        private readonly HttpContext? _http;
        private readonly List<FlagFactReads.Warm> _warms = [];

        internal FlagJudging(
            FlagFactEvaluator evaluator,
            IReadOnlyList<FlagFactCondition> conditions,
            bool credentialLimitTo24Hours,
            string viewer,
            HttpContext? http)
        {
            _evaluator = evaluator;
            _conditions = conditions;
            _credentialLimitTo24Hours = credentialLimitTo24Hours;
            _viewer = viewer;
            _http = http;
        }

        /// <summary>How many people the conditions held for everyone were pending for. A person's own conditions are not counted.</summary>
        public int Pending { get; private set; }

        /// <summary>Whether a condition is judged on the overview's own reads (<see cref="JudgedOnOwnReads"/>).</summary>
        public bool NeedsLiveReads => _conditions.Any(JudgedOnOwnReads);

        /// <summary>
        /// The conditions <paramref name="applicable"/> indexes for <paramref name="person"/>, read in
        /// <paramref name="personScope"/> (the overview's scope for the person) and on <paramref name="live"/>. A condition
        /// not in <paramref name="applicable"/> is neither judged nor read for the person. <paramref name="own"/> are
        /// period conditions of the person alone, judged over their days to now and over the same days before, with a
        /// state of their own (<see cref="FlagPersonJudging.OwnState"/>). Each side is pending while a read of its own is
        /// not kept. The person's read-audit row, for the figures the judging returns, is enqueued before it returns.
        /// </summary>
        public async Task<FlagPersonJudging> JudgeAsync(
            GlucoseReadTenant person,
            IServiceProvider personScope,
            FlagLiveReads live,
            IReadOnlyList<int> applicable,
            CancellationToken cancellationToken,
            IReadOnlyList<FlagFactCondition>? own = null)
        {
            own ??= [];
            var now = _evaluator.Time.GetUtcNow();
            var shared = applicable.Count;
            IReadOnlyList<FlagFactCondition> slots = [.. applicable.Select(i => _conditions[i]), .. own, .. own];
            var judgements = new FlagJudgement[slots.Count];
            var open = new List<int>();
            for (var i = 0; i < slots.Count; i++)
            {
                if (Uncheckable(person, slots[i], _credentialLimitTo24Hours) is { } uncheckable)
                    judgements[i] = uncheckable;
                else
                    open.Add(i);
            }
            if (open.Count == 0)
                return new FlagPersonJudging(FlagPersonState.Judged, judgements) { OwnCount = own.Count };

            var cache = personScope.GetRequiredService<ITenantCache>();
            Task<DiabetesPopulation>? populationRead = null;
            Task<DiabetesPopulation> Population() =>
                populationRead ??= personScope.GetRequiredService<IPatientRecordRepository>().GetTargetPopulationAsync(cancellationToken);
            var served = new List<(ServedRead Read, bool Own)>();
            var state = FlagPersonState.Judged;
            var ownState = FlagPersonState.Judged;
            void Serve(IReadOnlyList<int> judged, ServedRead read, bool ofOwn)
            {
                foreach (var i in judged)
                    judgements[i] = JudgeOf(slots[i], read.Figures);
                if (!cache.TryGetLocal<bool>(read.Mark, out _))
                    served.Add((read, ofOwn));
            }

            foreach (var group in open.Where(i => i < shared).GroupBy(i => slots[i].ReadKey))
            {
                var rest = group.ToList();
                if (OnOwnReads(slots, rest, live, now) is { } onOwn)
                {
                    Serve(onOwn.Judged, onOwn.Read, ofOwn: false);
                    rest = [.. rest.Except(onOwn.Judged)];
                    if (rest.Count == 0)
                        continue;
                }

                var kept = Kept(person, [.. rest.Select(i => slots[i])], personScope, cache, await Population(), now);
                state = Worse(state, kept.State);
                if (kept.Read is not null)
                    Serve(rest, kept.Read, ofOwn: false);
            }

            foreach (var group in open.Where(i => i >= shared && i < shared + own.Count).GroupBy(i => slots[i].ReadKey))
            {
                var current = group.ToList();
                IReadOnlyList<FlagFactCondition> conditions = [.. current.Select(i => slots[i])];
                var population = await Population();
                var pair = KeptPair(person, conditions, Kept(person, conditions, personScope, cache, population, now), personScope, cache, population, now);
                ownState = Worse(ownState, pair.State);
                if (pair.ToNow is { } toNow && pair.Before is { } before)
                {
                    Serve(current, toNow, ofOwn: true);
                    Serve([.. current.Select(i => i + own.Count)], before, ofOwn: true);
                }
            }

            if (state == FlagPersonState.Pending)
                Pending++;

            // Each side marks a keep apart (OwnMark), so a keep a rule was audited on is audited again for the goal judged
            // on it later, and the facts of both are named. Judged in one call, the two are in one row.
            var returned = served
                .Where(one => (one.Own ? ownState : state) == FlagPersonState.Judged)
                .Select(one => one.Read)
                .ToList();
            if (returned.Count > 0)
                await _evaluator.AuditAsync(person.Tenant, returned, cache, _http, cancellationToken);

            if (own.Count == 0)
            {
                return state switch
                {
                    FlagPersonState.Pending => FlagPersonJudging.Pending,
                    FlagPersonState.Failed => FlagPersonJudging.Failed,
                    _ => new FlagPersonJudging(FlagPersonState.Judged, judgements),
                };
            }
            return new FlagPersonJudging(state, judgements) { OwnCount = own.Count, OwnState = ownState };
        }

        /// <summary>Starts the background reads this judging found missing or ageing. It does not wait for them.</summary>
        public void Finish()
        {
            _evaluator.Reads.Start([.. _warms]);
            _warms.Clear();
        }

        private static FlagPersonState Worse(FlagPersonState a, FlagPersonState b) =>
            a == FlagPersonState.Pending || b == FlagPersonState.Pending ? FlagPersonState.Pending
            : a == FlagPersonState.Failed || b == FlagPersonState.Failed ? FlagPersonState.Failed
            : FlagPersonState.Judged;

        /// <summary>
        /// The slots of <paramref name="group"/>, one read's, that are judged on <paramref name="live"/>
        /// (<see cref="JudgedOnOwnReads"/>), with the figures they are judged on; null when none are.
        /// </summary>
        private (IReadOnlyList<int> Judged, ServedRead Read)? OnOwnReads(
            IReadOnlyList<FlagFactCondition> slots, IReadOnlyList<int> group, FlagLiveReads live, DateTimeOffset now)
        {
            FlagFactCondition Of(int i) => slots[i];
            var first = Of(group[0]);
            if (first.Dataset is not ILiveFactDataset dataset)
                return null;
            IReadOnlyList<int> judged = [.. group.Where(i => dataset.JudgedOnLiveReads(Of(i).Field))];
            if (judged.Count == 0)
                return null;

            var from = now - dataset.DefaultRange;
            var readLog = new ReportReadLog();
            if (dataset.LiveRowOf(live, [.. judged.Select(i => Of(i).Field)], from, now, readLog) is not { } row)
                return null;

            var figures = new FlagFigures(row, new ReportWindow(from.ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds()), now, readLog);
            return (judged, new ServedRead(figures, [.. judged.Select(Of)], LiveMark(first.ReadKey, readLog, now)));
        }

        /// <summary>
        /// The read-audit mark of live figures judged under <paramref name="key"/>: one row per viewer, person, key and
        /// set of categories <paramref name="readLog"/> says were read, per <see cref="PeriodKeep"/>. Figures that read a
        /// category an earlier judging of the key did not are audited again.
        /// </summary>
        private string LiveMark(string key, ReportReadLog readLog, DateTimeOffset now) =>
            $"flag-fact-audited:{_viewer}:live:{key}:{string.Join(',', readLog.Datasets.Order(StringComparer.Ordinal))}:{now.UtcTicks / PeriodKeep.Ticks}";

        /// <summary>A kept read as one judging found it: when it was read, and whether a call that serves it reads it again.</summary>
        private readonly record struct KeptRead(ServedRead? Read, FlagPersonState State, DateTimeOffset? ReadAt, bool Ageing);

        /// <summary>The background read that keeps the figures <paramref name="shared"/> are judged on.</summary>
        private static FlagFactReads.Warm WarmOf(
            GlucoseReadTenant person, IReadOnlyList<FlagFactCondition> shared, IServiceProvider personScope, DiabetesPopulation population)
        {
            var first = shared[0];
            var (shape, granted) = ShapeOf(shared);
            return new FlagFactReads.Warm(
                person.Tenant.Id, TenantReader.Of(personScope), first, shape, granted, KeepKey(first, shape, granted, population),
                KeepLife(person.Tenant.Id, first.ReadKey, first.Fact.Kind));
        }

        /// <summary>The kept read <paramref name="shared"/> are judged on.</summary>
        private KeptRead Kept(
            GlucoseReadTenant person,
            IReadOnlyList<FlagFactCondition> shared,
            IServiceProvider personScope,
            ITenantCache cache,
            DiabetesPopulation population,
            DateTimeOffset now)
        {
            var warm = WarmOf(person, shared, personScope, population);
            if (!cache.TryGetLocal<FlagFactKeep>(warm.Key, out var keep) || keep is null || now - keep.ReadAt >= warm.Life)
            {
                _warms.Add(warm);
                return new KeptRead(null, FlagPersonState.Pending, null, false);
            }

            if (keep.Figures is not { } figures)
                return new KeptRead(null, FlagPersonState.Failed, keep.ReadAt, false);

            var ageing = now - keep.ReadAt >= warm.Life * RefreshAfter;
            if (ageing)
                _warms.Add(warm);
            var mark = shared[0].Fact.Kind == ReportFlagFactKind.Live
                ? LiveMark(warm.Key, figures.ReadLog, now)
                : $"flag-fact-audited:{_viewer}:{warm.Key}:{keep.ReadAt.UtcTicks}";
            return new KeptRead(new ServedRead(figures, shared, mark), FlagPersonState.Judged, keep.ReadAt, ageing);
        }

        /// <summary>
        /// The kept reads <paramref name="shared"/> are judged on over their days to now and over the same days before:
        /// <paramref name="current"/> with the keep read back from the instant it was read, so the two periods meet.
        /// Once the days to now are read again, the keep of the days before still holds the pair it was read as
        /// (<see cref="FlagFactKeep.ToNow"/>), which serves, within its life, until the days before are read back from
        /// the new instant. Pending only when no pair is kept; the background read first keeps the days to now.
        /// </summary>
        private (ServedRead? ToNow, ServedRead? Before, FlagPersonState State) KeptPair(
            GlucoseReadTenant person,
            IReadOnlyList<FlagFactCondition> shared,
            KeptRead current,
            IServiceProvider personScope,
            ITenantCache cache,
            DiabetesPopulation population,
            DateTimeOffset now)
        {
            if (current.State == FlagPersonState.Failed)
                return (null, null, FlagPersonState.Failed);

            var toNow = WarmOf(person, shared, personScope, population);
            var warm = toNow with { Key = toNow.Key + PreviousKeep, Current = toNow };
            ServedRead Before(FlagFigures of, DateTimeOffset readAt) =>
                new(of, shared, $"flag-fact-audited:{_viewer}:{warm.Key}:{readAt.UtcTicks}");

            var held = cache.TryGetLocal<FlagFactKeep>(warm.Key, out var keep) && keep is not null;
            if (held && current.Read is { } read && keep!.ReadAt == current.ReadAt)
            {
                if (current.Ageing)
                    _warms.Add(warm);
                return keep.Figures is { } figures
                    ? (read with { Mark = read.Mark + OwnMark }, Before(figures, keep.ReadAt), FlagPersonState.Judged)
                    : (null, null, FlagPersonState.Failed);
            }

            _warms.Add(warm);
            return held && keep is { Figures: { } before, ToNow: { } earlier } && now - keep.ReadAt < warm.Life
                ? (new ServedRead(earlier, shared, $"flag-fact-audited:{_viewer}:{toNow.Key}:{keep.ReadAt.UtcTicks}{OwnMark}"),
                    Before(before, keep.ReadAt), FlagPersonState.Judged)
                : (null, null, FlagPersonState.Pending);
        }
    }

    /// <summary>
    /// Whether <paramref name="condition"/> is judged on the overview's own reads of a person (<see cref="FlagLiveReads"/>)
    /// rather than on a kept read, which its dataset decides (<see cref="ILiveFactDataset.JudgedOnLiveReads"/>).
    /// </summary>
    internal static bool JudgedOnOwnReads(FlagFactCondition condition) =>
        condition.Dataset is ILiveFactDataset dataset && dataset.JudgedOnLiveReads(condition.Field);

    /// <summary>The fields <paramref name="shared"/> ask of one read, and the scopes it is read under.</summary>
    private static (ReportReadShape Shape, IReadOnlySet<string> Granted) ShapeOf(IReadOnlyList<FlagFactCondition> shared) =>
        (new ReportReadShape([.. shared.Select(c => c.Field.Name).Distinct(StringComparer.Ordinal)]),
            shared.SelectMany(c => FlagFacts.Scopes(c.Dataset, c.Field)).ToHashSet(StringComparer.Ordinal));

    /// <summary>What follows <see cref="KeepKey"/> in the key of the keep of the same days before.</summary>
    private const string PreviousKeep = "|previous";

    /// <summary>The local key a period read's <see cref="FlagFactKeep"/> is held under in the person's cache.</summary>
    private static string KeepKey(
        FlagFactCondition first, ReportReadShape shape, IReadOnlySet<string> granted, DiabetesPopulation population) =>
        $"flag-fact:{first.ReadKey}|{first.Dataset.ReadVariant(shape)}|{string.Join(',', granted.Order(StringComparer.Ordinal))}|{population}";

    /// <summary>
    /// Figures a caller was judged on, the conditions they were judged for, and the local mark that says the caller's
    /// read-audit row for them is enqueued. A mark is held on this instance only, so another instance audits again.
    /// </summary>
    private sealed record ServedRead(FlagFigures Figures, IReadOnlyList<FlagFactCondition> Conditions, string Mark);

    /// <summary>What follows the mark of a keep's read where a person's own conditions were judged on it.</summary>
    private const string OwnMark = "|own";

    /// <summary>One read of <paramref name="condition"/>'s dataset in <paramref name="services"/>, a scope for the person.</summary>
    internal static async Task<FlagFigures> ReadAsync(
        FlagFactCondition condition,
        ReportReadShape shape,
        IReadOnlySet<string> granted,
        IServiceProvider services,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var from = condition.Days is { } days ? now.AddDays(-days) : now - condition.Dataset.DefaultRange;
        var readLog = new ReportReadLog();
        var output = await condition.Dataset.RunAsync(
            new ReportDatasetRequest(
                condition.Parameters, ReportPanelKind.StatTiles, from, now, UseMmol: false, granted, services, readLog,
                HistoryClamped: false, Now: now, Fields: shape.Fields),
            cancellationToken);
        var window = output.Window ?? new ReportWindow(from.ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds());
        return new FlagFigures(output.Rows.Count > 0 ? output.Rows[0] : new Dictionary<string, object?>(), window, now, readLog);
    }

    /// <summary><paramref name="condition"/> judged on <paramref name="figures"/>, a read of its dataset (<see cref="ReadAsync"/>).</summary>
    internal static FlagJudgement JudgeOf(FlagFactCondition condition, FlagFigures figures)
    {
        var row = figures.Row;
        var window = condition.Fact.Kind == ReportFlagFactKind.Period ? figures.Window : null;
        var bound = condition.Fact.BoundFields is { } edges
            && SourceNumber.Of(row.GetValueOrDefault(edges.Low)) is { } low
            && SourceNumber.Of(row.GetValueOrDefault(edges.High)) is { } high
                ? new FlagBound(low, high, row.GetValueOrDefault(edges.Varies) is "yes")
                : null;
        var consensus = condition.Fact.RangeFields is { } range
            && SourceNumber.Of(row.GetValueOrDefault(range.Low)) is { } rangeLow
            && SourceNumber.Of(row.GetValueOrDefault(range.High)) is { } rangeHigh
                ? new FlagBound(rangeLow, rangeHigh, false)
                : null;
        if (SourceNumber.Of(row.GetValueOrDefault(condition.Field.Name)) is not { } value)
            return new FlagJudgement(FlagOutcome.NoData, false, null, window, bound, null, null, null) { ConsensusRange = consensus };

        var coverage = condition.Fact.CoverageField is { } field ? SourceNumber.Of(row.GetValueOrDefault(field)) : null;
        var matches = condition.Matches(value);
        var outcome = coverage < DataSufficiencyAssessment.MinimumCompleteness
            ? FlagOutcome.TooLittleData
            : matches ? FlagOutcome.Matched : FlagOutcome.NotMatched;
        return new FlagJudgement(outcome, matches, value, window, bound, coverage, null, null) { ConsensusRange = consensus };
    }

    /// <summary>
    /// The person's read-audit row: what the figures the caller was judged on, and has no row for, took from the tenant,
    /// and the facts they were for. None when they took nothing. Once the row is enqueued, the reads in it are marked in
    /// <paramref name="cache"/>, the person's.
    /// </summary>
    private async Task AuditAsync(
        TenantRecord tenant, IReadOnlyList<ServedRead> served, ITenantCache cache, HttpContext? http, CancellationToken cancellationToken)
    {
        var readLog = ReportReadLog.Of(served.Select(s => s.Figures.ReadLog));
        if (readLog.Datasets.Count == 0)
            return;

        var facts = served.SelectMany(s => s.Conditions)
            .Select(c => $"{c.Dataset.Name}.{c.Field.Name}" + (c.Days is { } days ? $" over {days} days" : " now"))
            .Distinct().ToList();
        var json = JsonSerializer.Serialize(new Dictionary<string, object> { ["facts"] = facts });
        var arguments = json.Length <= ReportReadAudit.MaxArgumentsLength
            ? json
            : JsonSerializer.Serialize(new Dictionary<string, object> { ["facts"] = ReportReadAudit.Filtered });
        var enqueued = await ReportReadAudit.WriteAsync(scope, tenant.Id, AuditEndpoint, id => ReportReadAudit.BuildEntry(
            id, AuditEndpoint, arguments, StatusCodes.Status200OK, readLog, audit, http, time.GetUtcNow().UtcDateTime), cancellationToken);
        if (!enqueued)
            return;

        foreach (var read in served)
            cache.SetLocal(read.Mark, true, PeriodKeep);
    }
}
