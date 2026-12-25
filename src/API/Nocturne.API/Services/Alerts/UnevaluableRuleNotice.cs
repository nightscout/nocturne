using System.Security.Cryptography;
using System.Text;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.API.Services.Glucose;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
using Nocturne.Core.Contracts.Glucose;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Alerts;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;
using NoticeRule = Nocturne.API.Services.Alerts.RuleNoticeDispatch.NoticeRule;

namespace Nocturne.API.Services.Alerts;

/// <summary>
/// Tells a rule's recipients, once per version of its condition, that the rule cannot fire until
/// it is edited, or that its auto-resolve, smart snooze or repeat does nothing until it is edited
/// (docs/alerts/engine-semantics.md §1.4, §6.5.7), and takes the notice back once it can.
/// </summary>
/// <remarks>
/// <para>
/// Every problem that keeps one of a rule's trees from being evaluated is logged once per version
/// of its condition, by whichever of <see cref="Report"/> and <see cref="CheckAsync"/> sees the
/// version first. A body that cannot be evaluated skips the rule, and is sent as
/// <see cref="AlertPayloadKind.Unevaluable"/> for the version of the body
/// (<see cref="UnevaluableRuleNotice.VersionOf(AlertRuleSnapshot)"/>). An auto-resolve tree, snooze conditions or a
/// repeat policy that cannot be evaluated leave the rule firing, so with a body that can be they
/// are sent as <see cref="AlertPayloadKind.PartlyUnevaluable"/>, or as
/// <see cref="AlertPayloadKind.RepeatUnevaluable"/> when the repeat policy is the only part that
/// cannot, for the version of the parts that cannot (<see cref="UnevaluableRuleNotice.PartsVersionOf"/>); with a body
/// that cannot, the body's notice stands for all of them. Since
/// such a rule still fires, its notice must wake no one: it is sent at
/// <see cref="AlertRuleSeverity.Info"/> and never through Do Not Disturb, whatever the rule's own
/// severity and <see cref="AlertRuleSnapshot.AllowThroughDnd"/> (<see cref="UnevaluableRuleNotice.PartlyNoticeRule"/>). A rule
/// whose stored condition type, severity or scope class no engine member has (<see cref="UnreadableAlertRule"/>)
/// is skipped too, and is sent the same notice through its channels with no condition type, at
/// critical severity when the severity is the unreadable part. So is a rule whose body reads, through
/// <c>alert_state</c>, a rule that is gone (<see cref="RuleReferenceResolver.MissingTargets"/>), for
/// the version of its body: only an edit makes it evaluable, as for a body the engine refuses.
/// An auto-resolve or smart-snooze tree that reads a deleted rule is not used either (<see cref="RuleReferenceResolver.MissingAuxiliaryTargets"/>), so
/// it is a part that cannot be evaluated here.
/// </para>
/// <para>
/// A rule whose first alert goes to a level above 0, as none of its level-0 channels sends
/// (<see cref="AlertSendLevel.OpeningFallsBack"/>), is sent <see cref="AlertPayloadKind.NoLevelZeroChannel"/>
/// on the same row, at info and never through Do Not Disturb as a partly notice is: the rule still
/// fires. A channel can stop after the save that checked the rule has one at level 0, and this is
/// how its owner learns it.
/// </para>
/// <para>
/// A rule that reads the glucose forecast while a therapy setting the forecast needs is not set
/// (<see cref="IPredictionService.MissingSettingAsync"/>) is sent <see cref="AlertPayloadKind.ForecastOff"/>,
/// naming the setting, on its own row per rule and setting (<see cref="UnevaluableRuleNotice.ForecastOffVersion"/>), and the
/// notice is taken back once the setting is set or the rule no longer reads the forecast. A rule whose
/// body cannot be true without the forecast (<see cref="AlertForecastUse.Required"/>) cannot fire, so it
/// is sent as <see cref="AlertPayloadKind.Unevaluable"/> is; one that can still fire on its other conditions
/// is sent as a partly notice is (<see cref="UnevaluableRuleNotice.PartlyNoticeRule"/>). Too few readings,
/// or any refusal that is not a setting, sends nothing.
/// </para>
/// <para>
/// A rule that reads a state with no recorded end that is past its longest run
/// (<see cref="StateSpanLongestRun"/>) is sent <see cref="AlertPayloadKind.OpenState"/>, on its own row per
/// rule, category and effect (<see cref="UnevaluableRuleNotice.OpenStateVersion"/>). It does not wait for a hold to
/// reach its bound: a rule that joins the state with a condition that is often false is known to be false in
/// between, which ends each hold. It is sent at the rule's severity when the rule cannot alert
/// (<see cref="RuleOpenStates.Silence"/>), else as a partly notice is, but one that Do Not Disturb silences is
/// sent when the scope ends, since the rule itself stays silent. It is taken back once the state is known
/// or the rule no longer reads it.
/// </para>
/// <para>
/// Only <see cref="AlertSweepJob"/> sends, as the system, so that no upload waits on a webhook
/// before its rules are evaluated. The notice goes through the rule's own channels at the rule's
/// severity, behind the same Do Not Disturb gate as its excursions (<see cref="DndGatedDispatch"/>).
/// Its row (<see cref="IAlertRepository.RecordUnevaluableNoticeAsync"/>), not
/// <see cref="ConditionVersionLog"/>, decides whether it is sent: the row is recorded owing its
/// dispatch, which is settled once the dispatch returns, and each run reads the tenant's standing
/// notices and dispatches one still owed. So a run that fails, is cancelled or dies anywhere between
/// the row and the last send is made good by the next, which sends only the channels still owed
/// (<see cref="IAlertDeliveryService.DispatchAsync"/>), and a restart or a second instance does not
/// send it again. A channel whose provider fails is recorded failed, and only a chat channel is
/// tried again, as for an excursion. Two runs for one tenant are kept apart by the job ledger's lease; a run that loses
/// its lease while it dispatches can send a notice twice, the safe way to fail.
/// </para>
/// <para>
/// A standing notice is resolved through <see cref="IExcursionResolutionHandler"/>, as a closed
/// excursion is, when the rule's condition can be evaluated again, when the condition changes to
/// another that cannot, and when the rule is disabled or deleted (<see cref="ResolveAsync"/>).
/// Each run is also the backstop for those: it resolves every standing notice whose rule is not
/// enabled or no longer has that broken version, whatever path missed it (a disable that raced the
/// run, a retirement that failed), so a rule enabled again while still broken is told again. A rule
/// that cannot be read has only the notice that says so, and the run resolves any other it had.
/// </para>
/// </remarks>
public interface IUnevaluableRuleNotice
{
    /// <summary>
    /// Logs the problems with each rule's conditions the first time this process sees the version,
    /// and does nothing else: no read, no write, no send. For evaluation, which must not wait.
    /// </summary>
    void Report(IReadOnlyList<AlertRuleSnapshot> rules);

    /// <summary>
    /// Sends the notice for each rule in <paramref name="enabled"/> (every enabled rule of the
    /// tenant) with a tree that cannot be evaluated or that cannot be read at all, unless it was
    /// dispatched for this version, and resolves every other standing notice of the tenant. A data
    /// or provider failure (<see cref="ProviderFailure"/>) for one notice is logged and never stops
    /// the others; a defect reaches the caller. <paramref name="channels"/> are the channels of the
    /// readable rules of <paramref name="enabled"/> and whether they send; null when they could not
    /// be read, which leaves every level 0 notice as it is until the next run, since it shows neither
    /// a loss nor a return.
    /// </summary>
    Task CheckAsync(EnabledAlertRules enabled, RuleChannelStates? channels, CancellationToken ct);

    /// <summary>
    /// Resolves the rule's standing notices, this one and <see cref="IHeldRuleNotice"/>'s, for a
    /// rule being disabled or deleted.
    /// </summary>
    Task ResolveAsync(Guid ruleId, ExcursionCloseReason reason, CancellationToken ct);
}

internal sealed class UnevaluableRuleNotice(
    IAlertRepository repository,
    IAlertRuleRepository ruleRepository,
    ITenantAccessor tenantAccessor,
    IAlertDeliveryService deliveryService,
    ISensorContextEnricher contextEnricher,
    IExcursionResolutionHandler resolutionHandler,
    ConditionVersionLog conditionLog,
    IAlertRuleConditionValidator conditionValidator,
    IStateSpanService stateSpans,
    TimeProvider timeProvider,
    ILogger<UnevaluableRuleNotice> logger,
    IPredictionService? predictions = null)
    : IUnevaluableRuleNotice
{
    /// <summary>
    /// The version a <see cref="AlertPayloadKind.NoLevelZeroChannel"/> notice is sent for: the rule's
    /// level-0 channels that send, of which there are none for every such notice. So it is resolved
    /// once one sends again, and the next loss records a new notice. It is never a
    /// <see cref="VersionOf(AlertRuleSnapshot)"/>, <see cref="PartsVersionOf"/> or <c>held:</c> version.
    /// </summary>
    internal const string NoLevelZeroChannelVersion = "level0:";

    private const string ForecastOffPrefix = "forecast:";

    /// <summary>Whether <paramref name="conditionVersion"/> is a <see cref="ForecastOffVersion"/>.</summary>
    internal static bool IsForecastOffVersion(string conditionVersion) =>
        conditionVersion.StartsWith(ForecastOffPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The version a <see cref="AlertPayloadKind.ForecastOff"/> notice is sent for: the setting the
    /// forecast lacks. So setting it resolves the notice, and a different missing setting sends a new one.
    /// </summary>
    internal static string ForecastOffVersion(MissingTherapySetting missing) =>
        ForecastOffPrefix + EnumWireNames<MissingTherapySetting>.Of(missing);

    private const string OpenStatePrefix = "open_state:";

    /// <summary>Whether <paramref name="conditionVersion"/> is an <see cref="OpenStateVersion"/>.</summary>
    internal static bool IsOpenStateVersion(string conditionVersion) =>
        conditionVersion.StartsWith(OpenStatePrefix, StringComparison.Ordinal);

    /// <summary>
    /// The version an <see cref="AlertPayloadKind.OpenState"/> notice is sent for: the category of the state, and
    /// whether the rule cannot alert, so that a rule that becomes silent is told so at its own severity.
    /// A new state of it is known for its whole longest run, which resolves the notice, so the next one that
    /// passes the run sends a new one.
    /// </summary>
    internal static string OpenStateVersion(AlertOpenState state) =>
        $"{OpenStatePrefix}{state.Category}{(state.RuleCannotAlert ? ":silent" : "")}";

    /// <summary>The version of a rule's condition a notice is sent for.</summary>
    internal static string VersionOf(AlertRuleSnapshot rule) =>
        Hash($"{AlertConditionTypeNames.ToWireString(rule.ConditionType)}\n{rule.ConditionParams}");

    /// <summary>
    /// The version a <see cref="AlertPayloadKind.PartlyUnevaluable"/> or
    /// <see cref="AlertPayloadKind.RepeatUnevaluable"/> notice is sent for: <c>r</c> and hex digits of
    /// the auto-resolve tree, then <c>s</c> and hex digits of the smart-snooze conditions, then, only
    /// when the repeat policy cannot be evaluated, <c>n</c> and hex digits of the stored policy. Each
    /// part is hashed only when <paramref name="issues"/> has an issue in its scope, and is a run of
    /// <c>-</c> otherwise. Without the repeat part the halves are 31 digits, the form a notice stored
    /// before repeats has; with it the parts are 20, 20 and 21. So only an edit to a part that cannot
    /// be evaluated changes it: not one to the body, to a part that can be, or to the rest of the
    /// client configuration. Snooze conditions that cannot be read count as the whole client
    /// configuration. No letter is a hex digit, so it never equals a
    /// <see cref="VersionOf(AlertRuleSnapshot)"/>, and it is as long as one, which the column holds.
    /// </summary>
    internal static string PartsVersionOf(AlertRuleSnapshot rule, IReadOnlyList<RustValidationIssue> issues)
    {
        var autoResolve = issues.Any(i => i.Scope == AlertRuleConditionValidator.AutoResolveScope)
            ? Hash($"auto_resolve\n{rule.AutoResolveParams}")
            : null;
        var snooze = issues.Any(i => i.Scope == AlertRuleConditionValidator.SnoozeScope)
            ? Hash($"snooze\n{SnoozeConditionsOf(rule.ClientConfiguration)}")
            : null;
        if (!issues.Any(i => i.Scope == AlertRuleConditionValidator.RenotifyScope))
            return $"r{Part(autoResolve, 31)}s{Part(snooze, 31)}";
        var repeat = Hash($"renotify\n{AlertRenotify.ToStored(rule.Renotify)}");
        return $"r{Part(autoResolve, 20)}s{Part(snooze, 20)}n{Part(repeat, 21)}";

        static string Part(string? hash, int length) => hash?[..length] ?? new string('-', length);
    }

    /// <summary>
    /// Whether a notice for <paramref name="parts"/> names only the repeat policy, so is sent as
    /// <see cref="AlertPayloadKind.RepeatUnevaluable"/>.
    /// </summary>
    private static bool NamesOnlyTheRepeat(VersionParts parts) =>
        parts.AutoResolve is null && parts.Snooze is null && parts.Repeat is not null;

    /// <summary>The hashed parts of a parts version, null for a part that can be evaluated.</summary>
    private sealed record VersionParts(string? AutoResolve, string? Snooze, string? Repeat);

    private static VersionParts? PartsOf(string version)
    {
        if (version.Length != 64 || version[0] != 'r')
            return null;
        if (version[32] == 's')
            return new VersionParts(Hashed(version[1..32]), Hashed(version[33..]), null);
        if (version[21] == 's' && version[42] == 'n')
            return new VersionParts(Hashed(version[1..21]), Hashed(version[22..42]), Hashed(version[43..]));
        return null;

        static string? Hashed(string part) => part.All(c => c == '-') ? null : part;
    }

    private static string SnoozeConditionsOf(string clientConfiguration)
    {
        return RustAlertEngine.SnoozePolicy(clientConfiguration).Conditions switch
        {
            RustSnoozeConditions.Unreadable => clientConfiguration,
            RustSnoozeConditions.Configured => SmartSnoozeConditions.StoredConditions(clientConfiguration)?.GetRawText() ?? "",
            _ => "",
        };
    }

    /// <summary>
    /// Whether the notice standing for parts version <paramref name="standing"/> still holds for
    /// <paramref name="current"/>: every part that cannot be evaluated now is one it was sent for,
    /// unchanged, and it names the same parts in its text (<see cref="NamesOnlyTheRepeat"/>). So
    /// fixing one of two broken trees leaves the notice for the other standing rather than resolving
    /// and sending it again; a part that newly cannot be evaluated sends it again, and so does a fix
    /// that leaves only the repeat policy, which the standing notice does not name. A part hashed to
    /// 31 digits and to 20 is the same part when one is the start of the other.
    /// </summary>
    internal static bool PartsVersionCovers(string standing, string current)
    {
        if (PartsOf(standing) is not { } was || PartsOf(current) is not { } now
            || NamesOnlyTheRepeat(was) != NamesOnlyTheRepeat(now))
            return false;
        return Holds(was.AutoResolve, now.AutoResolve) && Holds(was.Snooze, now.Snooze) && Holds(was.Repeat, now.Repeat);

        static bool Holds(string? standingPart, string? currentPart) =>
            currentPart is null
            || (standingPart is not null && (standingPart.StartsWith(currentPart, StringComparison.Ordinal)
                                             || currentPart.StartsWith(standingPart, StringComparison.Ordinal)));
    }

    /// <summary>The kind of the notice for parts version <paramref name="version"/>.</summary>
    internal static AlertPayloadKind PartsKindOf(string version) =>
        PartsOf(version) is { } parts && NamesOnlyTheRepeat(parts)
            ? AlertPayloadKind.RepeatUnevaluable
            : AlertPayloadKind.PartlyUnevaluable;

    /// <summary>
    /// The rule as its <see cref="AlertPayloadKind.PartlyUnevaluable"/> notice is sent: at the
    /// lowest severity and never through Do Not Disturb, under the rule's own scope class, so a Do
    /// Not Disturb window that would silence the rule's warnings silences it too.
    /// </summary>
    internal static NoticeRule PartlyNoticeRule(AlertRuleSnapshot rule) =>
        NoticeRule.Of(rule) with { Severity = AlertRuleSeverity.Info, AllowThroughDnd = false };

    /// <summary>The version of an unreadable rule a notice is sent for: whichever of its stored columns changes.</summary>
    internal static string VersionOf(UnreadableAlertRule rule) =>
        Hash($"unreadable\n{rule.StoredConditionType}\n{rule.ConditionParams}\n{rule.StoredSeverity}\n{rule.StoredScopeClass}");

    private static string Hash(string version) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(version)));

    public void Report(IReadOnlyList<AlertRuleSnapshot> rules)
    {
        var tenantId = tenantAccessor.TenantId;
        foreach (var rule in rules)
            Issues(rule, tenantId);
    }

    public async Task CheckAsync(EnabledAlertRules enabled, RuleChannelStates? channels, CancellationToken ct)
    {
        var tenantId = tenantAccessor.TenantId;
        if (tenantId == Guid.Empty) return;

        var all = await repository.GetStandingUnevaluableNoticesAsync(null, ct);
        var levelZero = all.Where(n => n.ConditionVersion == NoLevelZeroChannelVersion).ToList();
        var forecastOff = all.Where(n => IsForecastOffVersion(n.ConditionVersion)).ToList();
        var openState = all.Where(n => IsOpenStateVersion(n.ConditionVersion)).ToList();
        var standing = all.Except(levelZero).Except(forecastOff).Except(openState).ToList();
        var enabledIds = enabled.Rules.Select(r => r.Id).Concat(enabled.Unreadable.Select(r => r.Id)).ToHashSet();

        var missingTarget = await RulesMissingTargetsAsync(enabled, tenantId, ct);
        var deleted = await DeletedAuxiliaryTargetsAsync(enabled, enabledIds, tenantId, ct);

        foreach (var rule in enabled.Rules)
        {
            if (Issues(rule, tenantId) is not { } found)
                continue;
            IReadOnlyList<RustValidationIssue> issues =
                [.. found, .. MissingAuxiliaryTargets(rule, deleted, tenantId)];

            var parts = issues.Count > 0 ? PartsVersion(rule, issues, standing) : null;
            var (version, kind, noticeRule) = !AlertRuleConditionValidator.IsEvaluable(issues) || missingTarget.Contains(rule.Id)
                ? (VersionOf(rule), AlertPayloadKind.Unevaluable, NoticeRule.Of(rule))
                : parts is not null
                    ? (parts, PartsKindOf(parts), PartlyNoticeRule(rule))
                    : ((string?)null, AlertPayloadKind.Unevaluable, NoticeRule.Of(rule));
            await SendOnceAsync(
                noticeRule,
                version,
                kind,
                at => repository.RecordUnevaluableNoticeAsync(rule, version!, at, ct),
                standing, tenantId, ct);
        }

        foreach (var rule in enabled.Unreadable)
        {
            var version = VersionOf(rule);
            await SendOnceAsync(
                new NoticeRule(rule.Id, rule.Name, null, rule.Severity, rule.AllowThroughDnd, rule.ScopeClass),
                version,
                AlertPayloadKind.Unevaluable,
                at => repository.RecordUnreadableRuleNoticeAsync(rule, version, at, ct),
                standing, tenantId, ct);
        }

        if (channels is not null)
            await CheckLevelZeroAsync(enabled.Rules, levelZero, channels, tenantId, ct);

        await CheckForecastAsync(enabled.Rules, forecastOff, tenantId, ct);
        await CheckOpenStatesAsync(enabled.Rules, openState, tenantId, ct);

        var unreadableIds = enabled.Unreadable.Select(r => r.Id).ToHashSet();
        foreach (var unread in all.Except(standing).Where(n => unreadableIds.Contains(n.AlertRuleId)))
            await TryResolveAsync(unread, ExcursionCloseReason.Manual, ct);

        foreach (var orphan in all.Where(n => !enabledIds.Contains(n.AlertRuleId)))
            await TryResolveAsync(orphan, ExcursionCloseReason.RuleDisabled, ct);
    }

    /// <summary>
    /// The ids of the rules in <paramref name="enabled"/> with an <c>alert_state</c> that names a rule
    /// that is gone. The tenant's other rules are read only when a rule names one that is not enabled.
    /// </summary>
    private async Task<IReadOnlySet<Guid>> RulesMissingTargetsAsync(
        EnabledAlertRules enabled, Guid tenantId, CancellationToken ct)
    {
        var known = enabled.Rules.Select(r => r.Id).Concat(enabled.Unreadable.Select(r => r.Id)).ToHashSet();
        var suspects = enabled.Rules.Where(MissesTarget).ToList();
        if (suspects.Count == 0)
            return new HashSet<Guid>();

        known = (await repository.GetRuleSnapshotsAsync(tenantId, ct)).Select(r => r.Id).ToHashSet();
        return suspects.Where(MissesTarget).Select(r => r.Id).ToHashSet();

        bool MissesTarget(AlertRuleSnapshot rule)
        {
            try
            {
                return RuleReferenceResolver.MissingTargets(rule.Id, rule.ConditionType, rule.ConditionParams, known).Count > 0;
            }
            catch (RustAlertEngineException ex)
            {
                logger.LogError(ex, "Reading the alert_state references of alert rule {AlertRuleId} for tenant {TenantId} failed",
                    rule.Id, tenantId);
                return false;
            }
        }
    }

    /// <summary>
    /// The deleted rules that the auto-resolve and smart-snooze trees of <paramref name="enabled"/> name. The
    /// store is asked only for one that is not enabled.
    /// </summary>
    private async Task<IReadOnlySet<Guid>> DeletedAuxiliaryTargetsAsync(
        EnabledAlertRules enabled, IReadOnlySet<Guid> enabledIds, Guid tenantId, CancellationToken ct)
    {
        var named = enabled.Rules
            .SelectMany(rule => ReadTrees(rule, tenantId, () => RuleReferenceResolver.AuxiliaryTargets(
                rule.AutoResolveEnabled ? rule.AutoResolveParams : null, rule.ClientConfiguration).ToList()) ?? [])
            .Where(id => !enabledIds.Contains(id))
            .ToHashSet();
        return named.Count == 0 ? named : await repository.GetDeletedRuleIdsAsync(named, ct);
    }

    private IReadOnlyList<RustValidationIssue> MissingAuxiliaryTargets(
        AlertRuleSnapshot rule, IReadOnlySet<Guid> deleted, Guid tenantId) =>
        deleted.Count == 0
            ? []
            : ReadTrees(rule, tenantId, () => RuleReferenceResolver.MissingAuxiliaryTargets(
                rule.AutoResolveEnabled ? rule.AutoResolveParams : null, rule.ClientConfiguration, deleted.Contains)) ?? [];

    /// <summary>
    /// Sends <see cref="AlertPayloadKind.NoLevelZeroChannel"/> for each rule in <paramref name="rules"/>
    /// whose opening <see cref="AlertSendLevel.OpeningFallsBack"/>, and resolves the
    /// <paramref name="standing"/> notice of each whose opening no longer does.
    /// </summary>
    private async Task CheckLevelZeroAsync(
        IReadOnlyList<AlertRuleSnapshot> rules,
        IReadOnlyList<StandingUnevaluableNotice> standing,
        RuleChannelStates read,
        Guid tenantId,
        CancellationToken ct)
    {
        var (channels, states) = read;
        foreach (var rule in rules)
        {
            var version = AlertSendLevel.OpeningFallsBack(channels.GetValueOrDefault(rule.Id) ?? [], states)
                ? NoLevelZeroChannelVersion
                : null;
            await SendOnceAsync(
                PartlyNoticeRule(rule),
                version,
                AlertPayloadKind.NoLevelZeroChannel,
                at => repository.RecordUnevaluableNoticeAsync(rule, NoLevelZeroChannelVersion, at, ct),
                standing, tenantId, ct);
        }
    }

    /// <summary>
    /// Sends <see cref="AlertPayloadKind.ForecastOff"/> for each rule in <paramref name="rules"/> that
    /// reads the forecast while a setting it needs is not set, and resolves the
    /// <paramref name="standing"/> notice of each that no longer does. When the settings cannot be read,
    /// or a rule's trees cannot, its notices are left as they are until the next run.
    /// </summary>
    private async Task CheckForecastAsync(
        IReadOnlyList<AlertRuleSnapshot> rules,
        IReadOnlyList<StandingUnevaluableNotice> standing,
        Guid tenantId,
        CancellationToken ct)
    {
        var uses = rules.Select(rule => (Rule: rule, Use: ForecastUseOf(rule, tenantId))).ToList();
        MissingTherapySetting? missing = null;
        if (predictions is not null && uses.Any(u => u.Use is AlertForecastUse.Partly or AlertForecastUse.Required))
        {
            try
            {
                missing = await predictions.MissingSettingAsync(ct);
            }
            catch (Exception ex) when (StoreFailure.Is(ex))
            {
                logger.LogError(ex,
                    "Reading the settings the forecast needs for tenant {TenantId} failed; its forecast notices are checked again next run",
                    tenantId);
                return;
            }
        }

        foreach (var (rule, use) in uses)
        {
            if (use is null)
                continue;
            var version = use is AlertForecastUse.None || missing is not { } setting ? null : ForecastOffVersion(setting);
            await SendOnceAsync(
                use is AlertForecastUse.Required ? NoticeRule.Of(rule) : PartlyNoticeRule(rule),
                version,
                AlertPayloadKind.ForecastOff,
                at => repository.RecordUnevaluableNoticeAsync(rule, version!, at, ct),
                standing, tenantId, ct, missing);
        }
    }

    /// <summary>
    /// Sends <see cref="AlertPayloadKind.OpenState"/> for each rule in <paramref name="rules"/> and category it
    /// reads a state of that is past its longest run, and resolves the <paramref name="standing"/> notice of each
    /// that no longer does. A rule whose trees, or any state it reads, cannot be read keeps its notices until the
    /// next run: whether it can alert depends on all of them.
    /// </summary>
    private async Task CheckOpenStatesAsync(
        IReadOnlyList<AlertRuleSnapshot> rules,
        IReadOnlyList<StandingUnevaluableNotice> standing,
        Guid tenantId,
        CancellationToken ct)
    {
        var reads = rules
            .Select(rule => (Rule: rule, Keys: ReadTrees(rule, tenantId, () => RuleOpenStates.ReadBy(rule))))
            .ToList();
        var overrun = new HashSet<(StateSpanCategory Category, string? State)>();
        var unread = new HashSet<StateSpanCategory>();
        var now = timeProvider.GetUtcNow().UtcDateTime;
        foreach (var key in reads.SelectMany(r => r.Keys ?? new HashSet<(StateSpanCategory, string?)>()).Distinct())
        {
            try
            {
                if (await stateSpans.IsOverrunAtAsync(key.Category, key.State, now, ct)
                    && await stateSpans.GetActiveAtAsync(key.Category, key.State, now, ct) is null)
                    overrun.Add(key);
            }
            catch (Exception ex) when (StoreFailure.Is(ex))
            {
                logger.LogError(ex,
                    "Reading the open {Category} states of tenant {TenantId} failed; its notices are checked again next run",
                    key.Category, tenantId);
                unread.Add(key.Category);
            }
        }

        foreach (var (rule, keys) in reads)
        {
            if (keys is null || keys.Any(key => unread.Contains(key.Category)))
                continue;
            foreach (var category in Enum.GetValues<StateSpanCategory>().Where(c => StateSpanLongestRun.Of(c) is not null))
            {
                var unknown = overrun.Where(key => key.Category == category && keys.Contains(key)).ToHashSet();
                var state = new AlertOpenState(category, unknown.Count > 0 && RuleOpenStates.Silence(rule, overrun));
                var version = OpenStateVersion(state);
                await SendOnceAsync(
                    state.RuleCannotAlert ? NoticeRule.Of(rule) : PartlyNoticeRule(rule),
                    unknown.Count > 0 ? version : null,
                    AlertPayloadKind.OpenState,
                    at => repository.RecordUnevaluableNoticeAsync(rule, version, at, ct),
                    [.. standing.Where(n => n.ConditionVersion == version
                        || n.ConditionVersion == OpenStateVersion(state with { RuleCannotAlert = !state.RuleCannotAlert }))],
                    tenantId, ct, openState: state);
            }
        }
    }

    /// <summary><see cref="RuleForecastUse.Of"/>, or null when the engine cannot read the rule's trees.</summary>
    private AlertForecastUse? ForecastUseOf(AlertRuleSnapshot rule, Guid tenantId) =>
        ReadTrees<AlertForecastUse?>(rule, tenantId, () => RuleForecastUse.Of(rule));

    /// <summary>What <paramref name="read"/> finds in the rule's trees, or null when the engine cannot read them.</summary>
    private T? ReadTrees<T>(AlertRuleSnapshot rule, Guid tenantId, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (RustAlertEngineException ex)
        {
            logger.LogError(ex, "Reading the conditions of alert rule {AlertRuleId} for tenant {TenantId} failed",
                rule.Id, tenantId);
            return default;
        }
    }

    /// <summary>
    /// The version of the rule's standing parts notice when it still holds
    /// (<see cref="PartsVersionCovers"/>), else the rule's current <see cref="PartsVersionOf"/>.
    /// </summary>
    private static string PartsVersion(
        AlertRuleSnapshot rule, IReadOnlyList<RustValidationIssue> issues, IReadOnlyList<StandingUnevaluableNotice> standing)
    {
        var current = PartsVersionOf(rule, issues);
        return standing.FirstOrDefault(n => n.AlertRuleId == rule.Id && PartsVersionCovers(n.ConditionVersion, current))
            ?.ConditionVersion ?? current;
    }

    /// <summary>
    /// Resolves the rule's standing notices for any other version, then sends the notice for
    /// <paramref name="version"/> unless it was dispatched; a null version is a rule that can be
    /// evaluated, which has no notice.
    /// </summary>
    private async Task SendOnceAsync(
        NoticeRule rule,
        string? version,
        AlertPayloadKind kind,
        Func<DateTime, Task<NoticeRecorded?>> record,
        IReadOnlyList<StandingUnevaluableNotice> standing,
        Guid tenantId,
        CancellationToken ct,
        MissingTherapySetting? missingSetting = null,
        AlertOpenState? openState = null)
    {
        foreach (var stale in standing.Where(n => n.AlertRuleId == rule.Id && n.ConditionVersion != version))
            await TryResolveAsync(stale, ExcursionCloseReason.Manual, ct);

        if (version is null
            || standing.Any(n => n.AlertRuleId == rule.Id && n.ConditionVersion == version && n.Dispatched))
            return;

        try
        {
            await NotifyAsync(rule, kind, record, tenantId, missingSetting, openState, ct);
        }
        catch (Exception ex) when (ProviderFailure.Is(ex))
        {
            logger.LogError(ex,
                "Sending the notice that {Problem} for alert rule {AlertRuleId} for tenant {TenantId} failed",
                ProblemOf(kind), rule.Id, tenantId);
        }
    }

    public async Task ResolveAsync(Guid ruleId, ExcursionCloseReason reason, CancellationToken ct)
    {
        foreach (var notice in await repository.GetStandingUnevaluableNoticesAsync(ruleId, ct))
            await ResolveNoticeAsync(notice.ExcursionId, reason, ct);
        foreach (var notice in await repository.GetStandingHeldNoticesAsync(ruleId, ct))
            await ResolveNoticeAsync(notice.ExcursionId, reason, ct);
    }

    /// <summary>Resolves one notice, logging a failure so it never stops the rest of the run.</summary>
    private async Task TryResolveAsync(StandingUnevaluableNotice notice, ExcursionCloseReason reason, CancellationToken ct)
    {
        try
        {
            await ResolveNoticeAsync(notice.ExcursionId, reason, ct);
        }
        catch (Exception ex) when (ProviderFailure.Is(ex))
        {
            logger.LogError(ex,
                "Resolving notice {ExcursionId} that alert rule {AlertRuleId} cannot be evaluated failed",
                notice.ExcursionId, notice.AlertRuleId);
        }
    }

    /// <summary>
    /// The problems with the rule's trees at this version of its condition, logged the first time
    /// this process sees the version; null when the check failed.
    /// </summary>
    private IReadOnlyList<RustValidationIssue>? Issues(AlertRuleSnapshot rule, Guid tenantId)
    {
        IReadOnlyList<RustValidationIssue>? issues;
        bool validated;
        try
        {
            issues = conditionLog.IssuesFor(rule,
                () => conditionValidator.Validate(
                    rule.ConditionType, rule.ConditionParams, rule.AutoResolveEnabled,
                    rule.AutoResolveParams, rule.ClientConfiguration, rule.Renotify),
                out validated);
        }
        catch (RustAlertEngineException ex)
        {
            logger.LogError(ex, "Checking the conditions of alert rule {AlertRuleId} for tenant {TenantId} failed",
                rule.Id, tenantId);
            return null;
        }

        if (validated && issues is { Count: > 0 })
        {
            logger.LogWarning(
                "Alert rule {AlertRuleId} for tenant {TenantId} has conditions that cannot be evaluated until it is edited: {Issues}",
                rule.Id,
                tenantId,
                string.Join("; ", issues.Select(i => $"{i.Scope} {i.Path}: {i.Reason}{(i.Field is null ? "" : $" ({i.Field})")}")));
        }
        return issues;
    }

    private async Task NotifyAsync(
        NoticeRule rule,
        AlertPayloadKind kind,
        Func<DateTime, Task<NoticeRecorded?>> record,
        Guid tenantId,
        MissingTherapySetting? missingSetting,
        AlertOpenState? openState,
        CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (await record(now) is not { Dispatched: false } notice)
            return;

        var sent = await RuleNoticeDispatch.DispatchAsync(
            rule,
            notice,
            (tenant, activeExcursionCount) => AlertPayloads.Unevaluable(
                rule.Name, rule.ConditionType, rule.Severity, tenantId, notice.ExcursionId, notice.InstanceId,
                tenant, activeExcursionCount, now, kind, missingSetting) with
            { OpenState = openState },
            tenantId, repository, ruleRepository, deliveryService, contextEnricher, resolutionHandler, logger, ct,
            owedWhileSilenced: openState is not null);

        if (sent)
            logger.LogInformation(
                "Notice {InstanceId} sent that {Problem} for alert rule {AlertRuleId}",
                notice.InstanceId, ProblemOf(kind), rule.Id);
    }

    /// <summary>What a notice of <paramref name="kind"/> says of the rule, for the log.</summary>
    private static string ProblemOf(AlertPayloadKind kind) => kind switch
    {
        AlertPayloadKind.PartlyUnevaluable => "the auto-resolve or smart-snooze conditions cannot be evaluated until it is edited",
        AlertPayloadKind.RepeatUnevaluable => "the repeat settings cannot be evaluated until it is edited",
        AlertPayloadKind.NoLevelZeroChannel => "no level 0 channel sends",
        AlertPayloadKind.OpenState => "it reads a state with no recorded end that is past its longest run",
        AlertPayloadKind.ForecastOff => "it reads the forecast and a setting the forecast needs is not set",
        _ => "the condition cannot be evaluated, or reads a rule that is gone, until it is edited",
    };

    private Task ResolveNoticeAsync(Guid excursionId, ExcursionCloseReason reason, CancellationToken ct) =>
        RuleNoticeDispatch.ResolveAsync(
            excursionId, reason, tenantAccessor.TenantId, repository, resolutionHandler, timeProvider, ct);
}
