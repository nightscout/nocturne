using System.Security.Cryptography;
using System.Text;
using Nocturne.API.Services.Alerts.Conditions;
using Nocturne.API.Services.Alerts.Engines;
using Nocturne.Core.Alerts.Native;
using Nocturne.Core.Contracts.Alerts;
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
/// (<see cref="VersionOf(AlertRuleSnapshot)"/>). An auto-resolve tree, snooze conditions or a
/// repeat policy that cannot be evaluated leave the rule firing, so with a body that can be they
/// are sent as <see cref="AlertPayloadKind.PartlyUnevaluable"/>, or as
/// <see cref="AlertPayloadKind.RepeatUnevaluable"/> when the repeat policy is the only part that
/// cannot, for the version of the parts that cannot (<see cref="PartsVersionOf"/>); with a body
/// that cannot, the body's notice stands for all of them. Since
/// such a rule still fires, its notice must wake no one: it is sent at
/// <see cref="AlertRuleSeverity.Info"/> and never through Do Not Disturb, whatever the rule's own
/// severity and <see cref="AlertRuleSnapshot.AllowThroughDnd"/> (<see cref="PartlyNoticeRule"/>). A rule
/// whose stored condition type, severity or scope class no engine member has (<see cref="UnreadableAlertRule"/>)
/// is skipped too, and is sent the same notice through its channels with no condition type, at
/// critical severity when the severity is the unreadable part.
/// </para>
/// <para>
/// A rule none of whose level-0 channels sends, while a channel at a higher level does
/// (<see cref="AlertChannelStates"/>), is sent <see cref="AlertPayloadKind.NoLevelZeroChannel"/> on
/// the same row, at info and never through Do Not Disturb as a partly notice is: the rule still
/// fires, and its first alert goes to the lowest level that sends
/// (<see cref="AlertDeliveryService.LevelSentAt"/>). A channel can stop after the save that checked
/// the rule has one at level 0, and this is how its owner learns it.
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
/// send it again. A channel whose provider fails is recorded failed and not retried, as for an
/// excursion. Two runs for one tenant are kept apart by the job ledger's lease; a run that loses
/// its lease while it dispatches can send a notice twice, the safe way to fail.
/// </para>
/// <para>
/// A standing notice is resolved through <see cref="IExcursionResolutionHandler"/>, as a closed
/// excursion is, when the rule's condition can be evaluated again, when the condition changes to
/// another that cannot, and when the rule is disabled or deleted (<see cref="ResolveAsync"/>).
/// Each run is also the backstop for those: it resolves every standing notice whose rule is not
/// enabled or no longer has that broken version, whatever path missed it (a disable that raced the
/// run, a retirement that failed), so a rule enabled again while still broken is told again.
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
    /// the others; a defect reaches the caller.
    /// </summary>
    Task CheckAsync(EnabledAlertRules enabled, CancellationToken ct);

    /// <summary>
    /// Resolves the rule's standing notices, this one and <see cref="IHeldRuleNotice"/>'s, for a
    /// rule being disabled or deleted.
    /// </summary>
    Task ResolveAsync(Guid ruleId, ExcursionCloseReason reason, CancellationToken ct);
}

internal sealed class UnevaluableRuleNotice(
    IAlertRepository repository,
    IAlertRuleRepository ruleRepository,
    ITenantMembershipRepository members,
    INocturneDbContextFactory contexts,
    ITenantAccessor tenantAccessor,
    IAlertDeliveryService deliveryService,
    ISensorContextEnricher contextEnricher,
    IExcursionResolutionHandler resolutionHandler,
    ConditionVersionLog conditionLog,
    IAlertRuleConditionValidator conditionValidator,
    TimeProvider timeProvider,
    ILogger<UnevaluableRuleNotice> logger)
    : IUnevaluableRuleNotice
{
    private const string BodyScope = "condition";
    private const string AutoResolveScope = "auto_resolve";
    private const string SnoozeScope = "snooze";
    private const string RenotifyScope = "renotify";

    /// <summary>
    /// The version a <see cref="AlertPayloadKind.NoLevelZeroChannel"/> notice is sent for: the rule's
    /// level-0 channels that send, of which there are none for every such notice. So it is resolved
    /// once one sends again, and the next loss records a new notice. It is never another version,
    /// which is hex digits or begins <c>held:</c>.
    /// </summary>
    internal const string NoLevelZeroChannelVersion = "level0:";

    /// <summary>
    /// Whether none of <paramref name="channels"/> at level 0 sends while one at a higher level
    /// does. A rule whose channels all stop has no level to send its first alert to instead, and the
    /// owner's notice per channel (<see cref="IAlertChannelNotice"/>) is all that reaches anyone.
    /// </summary>
    internal static bool HasNoLevelZeroChannel(IEnumerable<AlertRuleChannelSnapshot> channels, AlertChannelStates states)
    {
        var sending = channels.Where(c => states.Of(c).IsActive).ToList();
        return sending.Count > 0 && sending.All(c => c.FromLevel > 0);
    }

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
        var autoResolve = issues.Any(i => i.Scope == AutoResolveScope)
            ? Hash($"auto_resolve\n{rule.AutoResolveParams}")
            : null;
        var snooze = issues.Any(i => i.Scope == SnoozeScope)
            ? Hash($"snooze\n{SnoozeConditionsOf(rule.ClientConfiguration)}")
            : null;
        if (!issues.Any(i => i.Scope == RenotifyScope))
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

    public async Task CheckAsync(EnabledAlertRules enabled, CancellationToken ct)
    {
        var tenantId = tenantAccessor.TenantId;
        if (tenantId == Guid.Empty) return;

        var all = await repository.GetStandingUnevaluableNoticesAsync(null, ct);
        var levelZero = all.Where(n => n.ConditionVersion == NoLevelZeroChannelVersion).ToList();
        var standing = all.Except(levelZero).ToList();
        var enabledIds = enabled.Rules.Select(r => r.Id).Concat(enabled.Unreadable.Select(r => r.Id)).ToHashSet();

        foreach (var rule in enabled.Rules)
        {
            if (Issues(rule, tenantId) is not { } issues)
                continue;

            var parts = issues.Count > 0 ? PartsVersion(rule, issues, standing) : null;
            var (version, kind, noticeRule) = issues.Any(i => i.Scope == BodyScope)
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

        await CheckLevelZeroAsync(enabled.Rules, levelZero, tenantId, ct);

        foreach (var orphan in all.Where(n => !enabledIds.Contains(n.AlertRuleId)))
            await TryResolveAsync(orphan, ExcursionCloseReason.RuleDisabled, ct);
    }

    /// <summary>
    /// Sends <see cref="AlertPayloadKind.NoLevelZeroChannel"/> for each rule in <paramref name="rules"/>
    /// that <see cref="HasNoLevelZeroChannel"/>, and resolves the <paramref name="standing"/> notice of
    /// each that no longer has. A failed read of the channels or the members leaves every notice as it
    /// is until the next run, since it shows neither a loss nor a return.
    /// </summary>
    private async Task CheckLevelZeroAsync(
        IReadOnlyList<AlertRuleSnapshot> rules,
        IReadOnlyList<StandingUnevaluableNotice> standing,
        Guid tenantId,
        CancellationToken ct)
    {
        if (rules.Count == 0) return;

        IReadOnlyDictionary<Guid, IReadOnlyList<AlertRuleChannelSnapshot>> channels;
        AlertChannelStates states;
        try
        {
            channels = await ruleRepository.GetChannelsAsync([.. rules.Select(r => r.Id)], ct);
            states = await AlertChannelStates.LoadAsync(
                channels.Values.SelectMany(c => c), tenantId, timeProvider.GetUtcNow().UtcDateTime, members, contexts, ct);
        }
        catch (Exception ex) when (StoreFailure.Is(ex))
        {
            logger.LogError(ex,
                "Reading the alert channels of tenant {TenantId} failed; their level 0 channels are checked again next run",
                tenantId);
            return;
        }

        foreach (var rule in rules)
        {
            var version = HasNoLevelZeroChannel(channels.GetValueOrDefault(rule.Id) ?? [], states)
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
        CancellationToken ct)
    {
        foreach (var stale in standing.Where(n => n.AlertRuleId == rule.Id && n.ConditionVersion != version))
            await TryResolveAsync(stale, ExcursionCloseReason.Manual, ct);

        if (version is null
            || standing.Any(n => n.AlertRuleId == rule.Id && n.ConditionVersion == version && n.Dispatched))
            return;

        try
        {
            await NotifyAsync(rule, kind, record, tenantId, ct);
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
        CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (await record(now) is not { Dispatched: false } notice)
            return;

        await RuleNoticeDispatch.DispatchAsync(
            rule,
            notice,
            (tenant, activeExcursionCount) => AlertPayloads.Unevaluable(
                rule.Name, rule.ConditionType, rule.Severity, tenantId, notice.ExcursionId, notice.InstanceId,
                tenant, activeExcursionCount, now, kind),
            tenantId, repository, ruleRepository, deliveryService, contextEnricher, resolutionHandler, logger, ct);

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
        _ => "the condition cannot be evaluated until it is edited",
    };

    private Task ResolveNoticeAsync(Guid excursionId, ExcursionCloseReason reason, CancellationToken ct) =>
        RuleNoticeDispatch.ResolveAsync(
            excursionId, reason, tenantAccessor.TenantId, repository, resolutionHandler, timeProvider, ct);
}
