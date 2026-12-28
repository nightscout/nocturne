using Nocturne.Core.Models.Alerts;

namespace Nocturne.Core.Models;

/// <summary>
/// The fields of a stored <see cref="AlertRule"/> a writer sets, every one of them. A writer that sets
/// only some, and is not the rule's owner looking, writes <see cref="AlertRuleManagedFields"/>
/// through <c>SetManagedFieldsAsync</c>, so a change another writer made to the rest is kept.
/// </summary>
/// <param name="ConditionParams">
/// The body as stored. A writer whose tree is JSON-equal to the stored one passes the stored text,
/// so an edit that leaves the tree alone is not a new condition version.
/// </param>
/// <param name="ReviewReason">
/// The reasons as <see cref="AlertRuleReviewReasons.Stored"/> writes them, or null. The rule editor's
/// save passes null, which clears them. What a whole write stores is <see cref="ReviewReasonToStore"/>.
/// </param>
/// <param name="Supersedes">
/// The rules this rule silences while its alert is open (docs/alerts/engine-semantics.md §6.5.6);
/// null keeps the stored relation, and stores none on a new rule.
/// </param>
/// <param name="Renotify">The rule's repeat interval and escalation steps, as stored; null stores none.</param>
public sealed record AlertRuleWrite(
    string Name,
    string? Description,
    AlertConditionType ConditionType,
    string ConditionParams,
    RuleScopeClass ScopeClass,
    AlertRuleSeverity Severity,
    bool IsEnabled,
    int SortOrder,
    bool AllowThroughDnd,
    bool AutoResolveEnabled,
    string? AutoResolveParams,
    string ClientConfiguration,
    string? ReviewReason = null,
    string OnUnknown = AlertRuleOnUnknown.Hold,
    int? GlucoseFreshnessMinutes = null,
    IReadOnlyList<Guid>? Supersedes = null,
    AlertRenotify? Renotify = null)
{
    /// <summary>The stored rule's values.</summary>
    public static AlertRuleWrite Of(AlertRuleRecord record) => new(
        record.Rule.Name,
        record.Description,
        record.Rule.ConditionType,
        record.Rule.ConditionParams,
        record.Rule.ScopeClass,
        record.Rule.Severity,
        record.IsEnabled,
        record.Rule.SortOrder,
        record.Rule.AllowThroughDnd,
        record.Rule.AutoResolveEnabled,
        record.Rule.AutoResolveParams,
        record.Rule.ClientConfiguration,
        record.ReviewReason,
        record.Rule.OnUnknown,
        record.Rule.GlucoseFreshnessMinutes,
        record.Rule.Supersedes,
        record.Rule.Renotify)
    {
        CopiedStandIns = record.Unreadable == AlertRuleUnreadableValues.None
            ? null
            : new StandIns(record.Unreadable, record.Rule.ConditionType, record.Rule.Severity),
    };

    /// <summary>
    /// The reasons in <see cref="ReviewReason"/>, and the reason the owner is shown for each of the
    /// <see cref="KeptStandIns"/> (<see cref="AlertRuleRecord.StandInReviewReasons"/>), so a
    /// write that keeps a stand-in does not store it silently. A reason that names a column this
    /// write replaces the stand-in of is not kept: the column now holds a member. A sync cannot be
    /// told apart from one that sets the stand-in's value on purpose (a tracker severity that maps to
    /// critical): that also stores the reason, which the owner's next save clears.
    /// </summary>
    public string? ReviewReasonToStore => AlertRuleReviewReasons.Stored(
        AlertRuleReviewReasons.Read(ReviewReason)
            .Where(reason => CopiedStandIns?.Replaces(this, reason) != true)
            .Concat(AlertRuleRecord.StandInReviewReasons(KeptStandIns)));

    /// <summary>The columns <see cref="Of"/> copied a stand-in for that this write still carries.</summary>
    public AlertRuleUnreadableValues KeptStandIns => CopiedStandIns?.KeptBy(this) ?? AlertRuleUnreadableValues.None;

    /// <summary>
    /// <see cref="ReviewReasonToStore"/> when it differs from <see cref="ReviewReason"/>, the reason
    /// <see cref="Of"/> read; null when the write leaves the stored reason as it is.
    /// </summary>
    public ManagedText? ReviewReasonChange =>
        ReviewReasonToStore == ReviewReason ? null : new ManagedText(ReviewReasonToStore);

    /// <summary>The fields a managing feature's sync owns, with the <see cref="ReviewReasonChange"/>.</summary>
    public AlertRuleManagedFields ManagedFields() =>
        new(Name, new ManagedText(Description), ConditionType, ConditionParams, ScopeClass, Severity, ReviewReasonChange);

    /// <summary>The stand-ins <see cref="Of"/> copied; null for a write built from a request.</summary>
    private StandIns? CopiedStandIns { get; init; }

    /// <summary>The columns a record showed a stand-in for, and the stand-in values it showed.</summary>
    private readonly record struct StandIns(
        AlertRuleUnreadableValues Columns, AlertConditionType ConditionType, AlertRuleSeverity Severity)
    {
        public AlertRuleUnreadableValues KeptBy(AlertRuleWrite write) =>
            (Columns.HasFlag(AlertRuleUnreadableValues.ConditionType) && write.ConditionType == ConditionType
                ? AlertRuleUnreadableValues.ConditionType
                : AlertRuleUnreadableValues.None)
            | (Columns.HasFlag(AlertRuleUnreadableValues.Severity) && write.Severity == Severity
                ? AlertRuleUnreadableValues.Severity
                : AlertRuleUnreadableValues.None);

        /// <summary>Whether <paramref name="reason"/> is the stand-in reason of a column <paramref name="write"/> replaces.</summary>
        public bool Replaces(AlertRuleWrite write, string reason) =>
            AlertRuleRecord.StandInReviewReasons(Columns & ~KeptBy(write)).Contains(reason);
    }
}

/// <summary>
/// The fields a writer that is not the rule's owner looking sets on a stored rule: a managing
/// feature's sync, the setup hub. A field left null is not written, so the stored value stays and
/// a change another writer made to it since the caller read the rule is kept. Everything else on
/// the rule belongs to its owner and is not named here.
/// </summary>
/// <param name="Name">The rule's name.</param>
/// <param name="Description">The description to store; its text may be null to clear it.</param>
/// <param name="ConditionType">The condition's type.</param>
/// <param name="ConditionParams">The condition body, as <see cref="AlertRuleWrite.ConditionParams"/>.</param>
/// <param name="ScopeClass">The rule's scope class.</param>
/// <param name="Severity">The rule's severity.</param>
/// <param name="ReviewReason">The reason to store, as <see cref="AlertRuleWrite.ReviewReasonChange"/> gives it; its text may be null to clear it.</param>
/// <param name="IsEnabled">Whether the rule is on. Turning it on stamps the enabled time.</param>
/// <param name="AllowThroughDnd">Whether the rule sounds through Do Not Disturb.</param>
/// <param name="AutoResolveParams">The resolve condition body.</param>
/// <remarks>
/// A writer that keeps a stand-in or its reason holds the tenant's relation lock
/// (<c>LockRelationsAsync</c>) from its read to its commit, as the rule editor does, so the value it
/// read is the value it writes over.
/// </remarks>
public sealed record AlertRuleManagedFields(
    string? Name = null,
    ManagedText? Description = null,
    AlertConditionType? ConditionType = null,
    string? ConditionParams = null,
    RuleScopeClass? ScopeClass = null,
    AlertRuleSeverity? Severity = null,
    ManagedText? ReviewReason = null,
    bool? IsEnabled = null,
    bool? AllowThroughDnd = null,
    string? AutoResolveParams = null)
{
    /// <summary>
    /// What a writer that keeps the rule <paramref name="read"/> in use must also store: the
    /// stand-ins of the columns the read showed one for, and the review reason that says so, so the
    /// rule stays evaluable and the owner is told. Empty for a rule read with no stand-in.
    /// </summary>
    public static AlertRuleManagedFields StandInsOf(AlertRuleRecord read)
    {
        var write = AlertRuleWrite.Of(read);
        return new AlertRuleManagedFields(
            ConditionType: write.KeptStandIns.HasFlag(AlertRuleUnreadableValues.ConditionType) ? write.ConditionType : null,
            Severity: write.KeptStandIns.HasFlag(AlertRuleUnreadableValues.Severity) ? write.Severity : null,
            ReviewReason: write.ReviewReasonChange);
    }

    /// <summary>
    /// What a writer that takes the rule <paramref name="read"/> out of use must also store: only the
    /// reason for the columns the read showed a stand-in for. The stored values stay unreadable,
    /// which is what the reason says.
    /// </summary>
    public static AlertRuleManagedFields ReasonsOf(AlertRuleRecord read) =>
        new(ReviewReason: AlertRuleWrite.Of(read).ReviewReasonChange);
}

/// <summary>A text a writer sets; its <paramref name="Text"/> may be null, which clears the stored one.</summary>
public sealed record ManagedText(string? Text);

/// <summary>
/// A rule to store, with the channels it starts with and the tags that say whose it is. The tags
/// are set once: <see cref="ManagedBy"/> hands the rule's condition to another feature's sync,
/// <see cref="StarterKind"/> lets the setup hub find it again, and <see cref="Preset"/> links it
/// with the rules of the presets it supersedes or is superseded by
/// (<see cref="Alerts.AlertPreset.Supersedes"/>).
/// </summary>
public sealed record NewAlertRule(
    AlertRuleWrite Rule,
    IReadOnlyList<AlertRuleChannelWrite> Channels,
    string? ManagedBy = null,
    StarterAlertKind? StarterKind = null,
    string? Preset = null);

/// <summary>
/// A delivery channel as a writer stores it. Channels are stored in the order given.
/// </summary>
/// <param name="Secret">
/// The webhook signing secret as ciphertext, or null for a channel that stores none.
/// </param>
/// <param name="KeepsStoredSecret">
/// True when the caller did not say: the channel keeps the secret stored against its type and
/// destination, if there is exactly one, because the editor cannot re-send what it was never shown.
/// False stores <paramref name="Secret"/>, so a null clears it.
/// </param>
/// <param name="AddedBySubjectId">
/// <see cref="AlertRuleChannelSnapshot.AddedBySubjectId"/> for a new channel. A channel the rule
/// already holds under the same type and destination keeps its stored value, and its
/// <see cref="AlertRuleChannelSnapshot.StopsAt"/>, whatever is given here.
/// </param>
/// <param name="StopsAt"><see cref="AlertRuleChannelSnapshot.StopsAt"/> for a new channel, as for <paramref name="AddedBySubjectId"/>.</param>
/// <param name="RecipientSubjectId">
/// <see cref="AlertRuleChannelSnapshot.RecipientSubjectId"/>; null keeps the one stored under the
/// same type and destination.
/// </param>
/// <param name="FromLevel"><see cref="AlertRuleChannelSnapshot.FromLevel"/>.</param>
/// <param name="SendsFollowUps">
/// <see cref="AlertRuleChannelSnapshot.SendsFollowUps"/>; null, when the caller did not say, keeps the value of the
/// stored channel of the same type and destination, and is off for a new one.
/// </param>
public sealed record AlertRuleChannelWrite(
    ChannelType ChannelType,
    string Destination,
    Guid? AddedBySubjectId,
    DateTime? StopsAt,
    Guid? RecipientSubjectId,
    string? DestinationLabel = null,
    string? Metadata = null,
    string? Secret = null,
    bool KeepsStoredSecret = false,
    int FromLevel = 0,
    bool? SendsFollowUps = null);

/// <summary>
/// A starter rule to seed, and the names an older seed gave it. <paramref name="Rule"/> carries the
/// <see cref="NewAlertRule.StarterKind"/> it is found by.
/// </summary>
public sealed record StarterRuleSeed(NewAlertRule Rule, IReadOnlyList<string> LegacyNames);

/// <summary>
/// The outcome of seeding starter rules: every one's id by its kind, whether it was already stored,
/// adopted from a legacy name or made by this call, how many were made, and the kind-less rules of a
/// legacy name that now sit beside a rule of the kind, which the caller retires.
/// </summary>
public sealed record SeededStarterRules(
    IReadOnlyDictionary<StarterAlertKind, Guid> RuleIdsByKind, int Created, IReadOnlyList<Guid> StrandedRuleIds);
