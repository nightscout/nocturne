using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A live instance of an alert within an excursion. Now flat — schedule/escalation-step
/// linkage was removed when the alerts redesign collapsed multi-step delivery into a
/// per-rule channel list.
/// </summary>
[Table("alert_instances")]
public class AlertInstanceEntity : ITenantScoped
{
    /// <summary>
    /// Unique identifier for the alert instance
    /// </summary>
    [Key]
    public Guid Id { get; set; }

    /// <summary>
    /// The unique identifier of the tenant this alert instance belongs to
    /// </summary>
    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>
    /// Identifier of the alert excursion this instance belongs to
    /// </summary>
    [Column("alert_excursion_id")]
    public Guid AlertExcursionId { get; set; }

    /// <summary>
    /// Instance lifecycle status: "triggered" | "acknowledged" | "resolved".
    /// (The legacy <c>"escalating"</c> status is gone — escalation is now expressed
    /// as separate alert rules referencing each other via the <c>alert_state</c> condition.)
    /// </summary>
    [Column("status")]
    [MaxLength(16)]
    public string Status { get; set; } = "triggered";

    /// <summary>
    /// When the alert was first triggered for this instance
    /// </summary>
    [Column("triggered_at")]
    public DateTime TriggeredAt { get; set; }

    /// <summary>
    /// When the alert instance was resolved
    /// </summary>
    [Column("resolved_at")]
    public DateTime? ResolvedAt { get; set; }

    /// <summary>
    /// Why the instance was resolved. Mirrors
    /// <see cref="Nocturne.Core.Models.Alerts.ExcursionCloseReason"/>.
    /// Null on rows resolved before the column existed.
    /// </summary>
    [Column("resolution_reason")]
    [MaxLength(32)]
    public string? ResolutionReason { get; set; }

    /// <summary>
    /// Time until which the alert is snoozed
    /// </summary>
    [Column("snoozed_until")]
    public DateTime? SnoozedUntil { get; set; }

    /// <summary>
    /// Number of times the alert has been snoozed
    /// </summary>
    [Column("snooze_count")]
    public int SnoozeCount { get; set; }

    /// <summary>
    /// When the instance's latest re-notification started, written with the end of the snooze that
    /// lapsed. Null until the first. Owed delivery is judged by the rows written since
    /// (<c>IAlertDeliveryService.DispatchAsync</c>).
    /// </summary>
    [Column("renotified_at")]
    public DateTime? RenotifiedAt { get; set; }

    /// <summary>
    /// The excursion's interval repeats so far (docs/alerts/engine-semantics.md §6.5.7), written with
    /// the repeat that advances it.
    /// </summary>
    [Column("renotify_count")]
    public int RenotifyCount { get; set; }

    /// <summary>
    /// The escalation level of the re-notification at <see cref="RenotifiedAt"/>, which an owed rerun
    /// delivers at even if the rule's steps were edited since. 0 until the first.
    /// </summary>
    [Column("renotify_level")]
    public int RenotifyLevel { get; set; }

    /// <summary>
    /// Why the re-notification at <see cref="RenotifiedAt"/> was sent, one of
    /// <see cref="AlertRenotifyCauses"/>, which an owed rerun's payload carries. Null until the first. While
    /// <see cref="SuppressionReason"/> holds one back, the level and the cause are already that one's.
    /// </summary>
    [Column("renotify_cause")]
    [MaxLength(16)]
    public string? RenotifyCause { get; set; }

    /// <summary>
    /// The Do Not Disturb scope (<c>dnd:lows</c>, <c>dnd:highs</c> or <c>dnd:all</c>) that holds back a
    /// send of the instance: its opening, or the one due when a snooze, a silence or an acknowledgement
    /// ended. Null once a send is recorded, and while none is held back.
    /// </summary>
    [Column("suppression_reason")]
    [MaxLength(32)]
    public string? SuppressionReason { get; set; }

    /// <summary>
    /// What the conditions met on the evaluation that opened the alert, as <see cref="AlertMetPoints"/>
    /// writes it. Null when none says, on a test instance, and on one raised by a late dispatch, whose
    /// evaluation died before it raised the instance.
    /// </summary>
    [Column("met_by", TypeName = "jsonb")]
    public string? MetBy { get; set; }

    /// <summary>
    /// True when the instance was created by a test-fire endpoint rather than a real
    /// excursion transition. Test instances are excluded from active-alerts queries and
    /// the FE renders them distinctly in History so users can verify their channels work
    /// without polluting their real alert log.
    /// </summary>
    [Column("is_test")]
    public bool IsTest { get; set; }

    /// <summary>
    /// When the owner confirmed a test instance's alert reached them. Null until then, and
    /// always null on a real instance.
    /// </summary>
    [Column("receipt_confirmed_at")]
    public DateTime? ReceiptConfirmedAt { get; set; }

    // Navigation

    /// <summary>
    /// Navigation property to the associated alert excursion
    /// </summary>
    public AlertExcursionEntity? AlertExcursion { get; set; }
}
