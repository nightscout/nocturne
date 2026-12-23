using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A composable alert rule with a condition tree and optional auto-resolve behaviour.
/// Each rule owns schedules, which own escalation chains.
/// </summary>
[Table("alert_rules")]
public class AlertRuleEntity : ITenantScoped, IAuditable
{
    /// <summary>
    /// Unique identifier for the alert rule
    /// </summary>
    [Key]
    public Guid Id { get; set; }

    /// <summary>
    /// Identifier of the tenant this alert rule belongs to
    /// </summary>
    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>
    /// Display name of the alert rule
    /// </summary>
    [Column("name")]
    [MaxLength(ColumnLengths.AlertRule.Name)]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Detailed description of the alert rule
    /// </summary>
    [Column("description")]
    [MaxLength(ColumnLengths.AlertRule.Description)]
    public string? Description { get; set; }

    /// <summary>
    /// Condition type discriminator.
    /// </summary>
    [Column("condition_type")]
    [MaxLength(32)]
    public AlertConditionType ConditionType { get; set; } = AlertConditionType.Threshold;

    /// <summary>
    /// JSONB condition parameters (thresholds, rates, durations, composite children, etc.)
    /// </summary>
    [Column("condition_params", TypeName = "jsonb")]
    public string ConditionParams { get; set; } = "{}";

    /// <summary>
    /// When true, the rule clears itself once its condition no longer holds (subject to <see cref="AutoResolveParams"/>).
    /// </summary>
    [Column("auto_resolve_enabled")]
    public bool AutoResolveEnabled { get; set; }

    /// <summary>
    /// JSONB auto-resolve parameters (e.g. delay, mode). Null when unused.
    /// </summary>
    [Column("auto_resolve_params", TypeName = "jsonb")]
    public string? AutoResolveParams { get; set; }

    /// <summary>
    /// What an unknown root means to the tracker, one of <see cref="AlertRuleOnUnknown"/>.
    /// </summary>
    [Column("on_unknown")]
    [MaxLength(16)]
    public string OnUnknown { get; set; } = AlertRuleOnUnknown.Hold;

    /// <summary>
    /// Minutes a reading stays fresh for the rule's reading-driven leaves; null is the engine's
    /// default.
    /// </summary>
    [Column("glucose_freshness_minutes")]
    public int? GlucoseFreshnessMinutes { get; set; }

    /// <summary>
    /// Alert severity. Critical alerts bypass quiet hours.
    /// </summary>
    [Column("severity")]
    [MaxLength(16)]
    public AlertRuleSeverity Severity { get; set; } = AlertRuleSeverity.Warning;

    /// <summary>
    /// Client-side presentation config (audio, visual, snooze). Stored as JSONB.
    /// The server stores this but does not make decisions based on it.
    /// </summary>
    [Column("client_configuration", TypeName = "jsonb")]
    public string ClientConfiguration { get; set; } = "{}";

    /// <summary>
    /// Whether the alert rule is currently active
    /// </summary>
    [Column("is_enabled")]
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// When the rule was last enabled (docs/alerts/engine-semantics.md §3). Read only while the
    /// rule is enabled; null is not recorded.
    /// </summary>
    [Column("enabled_at")]
    public DateTime? EnabledAt { get; set; }

    /// <summary>
    /// When true, this rule still fires while the tenant is in Do Not Disturb mode (manual
    /// or scheduled). Critical-severity rules implicitly bypass DND regardless of this flag —
    /// the flag is only meaningful for non-critical rules the user wants to keep active.
    /// </summary>
    [Column("allow_through_dnd")]
    public bool AllowThroughDnd { get; set; }

    /// <summary>
    /// Low/high classification for scoped Do Not Disturb (ADR 0004), derived by the
    /// shared engine's <c>classify</c> from the directional leaves of
    /// <see cref="ConditionParams"/>. Computed on create/update (and backfilled once
    /// for pre-existing rules); a scoped <c>lows</c>/<c>highs</c> window silences a
    /// rule only when its class matches. Defaults to <see cref="RuleScopeClass.Undirected"/>
    /// (all-only) until classified.
    /// </summary>
    [Column("scope_class")]
    public RuleScopeClass ScopeClass { get; set; } = RuleScopeClass.Undirected;

    /// <summary>
    /// Owner tag for rules synthesised from another feature's configuration, e.g.
    /// <c>tracker:{definitionId}</c> for tracker notification thresholds. Null for
    /// user-authored rules. The owning feature overwrites the condition/name/severity
    /// on every sync and deletes the rule with its source config; deletion through the
    /// alert-rules API is rejected so the source config stays authoritative. Channels
    /// and client configuration are user-editable and survive syncs.
    /// </summary>
    [Column("managed_by")]
    [MaxLength(64)]
    public string? ManagedBy { get; set; }

    /// <summary>
    /// Which of the setup hub's starter rules this is, or null for any other rule. Unlike
    /// <see cref="ManagedBy"/> it leaves the rule wholly the user's.
    /// </summary>
    [Column("starter_kind")]
    [MaxLength(16)]
    public StarterAlertKind? StarterKind { get; set; }

    /// <summary>
    /// The <see cref="AlertPreset.Id"/> the rule was created from, or null for a rule made without
    /// one. Only creation reads it, to link the preset's <see cref="AlertPreset.Supersedes"/>.
    /// </summary>
    [Column("preset")]
    [MaxLength(ColumnLengths.AlertRule.Preset)]
    public string? Preset { get; set; }

    /// <summary>
    /// The rules this rule silences while its alert is open (docs/alerts/engine-semantics.md
    /// §6.5.6); null on a rule that has never had any. Each is another rule of the tenant, and the
    /// relation has no cycle; a rule deleted since stays listed and names nothing.
    /// </summary>
    [Column("supersedes")]
    public List<Guid>? Supersedes { get; set; }

    /// <summary>
    /// How often the rule's open alert is sent again and the level each repeat reaches
    /// (docs/alerts/engine-semantics.md §6.5.7), as <c>AlertRenotify</c> stores it; null repeats
    /// nothing. Every save is validated by the engine.
    /// </summary>
    [Column("renotify", TypeName = "jsonb")]
    public string? Renotify { get; set; }

    /// <summary>
    /// Why the rule needs its owner to look at it, as <see cref="AlertRuleReviewReasons.Stored"/> writes it:
    /// a data repair changed or disabled it. Null otherwise; an edit clears it.
    /// </summary>
    [Column("review_reason")]
    [MaxLength(AlertRuleReviewReasons.MaxStoredLength)]
    public string? ReviewReason { get; set; }

    /// <summary>
    /// The rule's condition, auto-resolve, severity and enablement as they were before a data
    /// repair changed them (JSON object), so a wrong conversion can be undone by hand. Null for a
    /// rule no repair touched. Kept after an edit.
    /// </summary>
    [Column("pre_repair", TypeName = "jsonb")]
    public string? PreRepair { get; set; }

    /// <summary>
    /// Order in which the rule should be processed or displayed
    /// </summary>
    [Column("sort_order")]
    public int SortOrder { get; set; }

    /// <summary>
    /// When the alert rule was created
    /// </summary>
    [AuditIgnored]
    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// When the alert rule was last updated
    /// </summary>
    [AuditIgnored]
    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }

    // Navigation

    /// <summary>
    /// Flat list of delivery channels for this rule. When the rule fires, every channel in
    /// this collection receives a delivery in parallel.
    /// </summary>
    public ICollection<AlertRuleChannelEntity> Channels { get; set; } = [];

    /// <summary>
    /// Current state tracker for this alert rule
    /// </summary>
    public AlertTrackerStateEntity? TrackerState { get; set; }
}
