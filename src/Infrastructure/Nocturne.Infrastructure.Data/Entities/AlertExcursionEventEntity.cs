using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;
using Nocturne.Core.Models.Alerts;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// One thing done to an alarm (snoozed, acknowledged, muted, superseded) and who did it, appended in the same
/// save as the change it records and never changed afterwards, but for <see cref="EndedAt"/>.
/// </summary>
/// <remarks>
/// Not <see cref="IAuditable"/>: the row is itself the record. The actor comes from the credential
/// of the scope that made the change (<see cref="Services.AlertExcursionEventLog"/>), never from a
/// request body.
/// </remarks>
[Table("alert_excursion_events")]
public class AlertExcursionEventEntity : ITenantScoped, IIdentified
{
    [Key]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("alert_excursion_id")]
    public Guid AlertExcursionId { get; set; }

    /// <summary>The instance a snooze applies to; null for an event of the whole excursion.</summary>
    [Column("alert_instance_id")]
    public Guid? AlertInstanceId { get; set; }

    [Column("kind")]
    [MaxLength(32)]
    public AlertExcursionEventKind Kind { get; set; }

    [Column("occurred_at")]
    public DateTime OccurredAt { get; set; }

    [Column("actor_kind")]
    [MaxLength(32)]
    public AlertActorKind ActorKind { get; set; }

    /// <summary>The actor, as <see cref="AlertActor.Id"/> names it by <see cref="ActorKind"/>.</summary>
    [Column("actor_id")]
    public Guid? ActorId { get; set; }

    /// <summary>The actor's label as it was then (<see cref="AlertActor.Label"/>).</summary>
    [Column("actor_label")]
    [MaxLength(255)]
    public string? ActorLabel { get; set; }

    /// <summary>For a member, the grant they acted through; null for a session.</summary>
    [Column("grant_id")]
    public Guid? GrantId { get; set; }

    /// <summary>When a snooze or its extension ends; null for any other event.</summary>
    [Column("snoozed_until")]
    public DateTime? SnoozedUntil { get; set; }

    /// <summary>
    /// When a long gap in the data ended the acknowledgement or mute this records
    /// (docs/alerts/engine-semantics.md §6.5.8); null while it stands, and for any other event.
    /// </summary>
    [Column("ended_at")]
    public DateTime? EndedAt { get; set; }

    /// <summary>
    /// For <see cref="AlertExcursionEventKind.Superseded"/> and <see cref="AlertExcursionEventKind.SupersederUnheard"/>,
    /// the name the superseding rule had then; null for any other event.
    /// </summary>
    [Column("superseded_by")]
    [MaxLength(ColumnLengths.AlertRule.Name)]
    public string? SupersededBy { get; set; }

    public AlertExcursionEntity? AlertExcursion { get; set; }

    public AlertInstanceEntity? AlertInstance { get; set; }
}
