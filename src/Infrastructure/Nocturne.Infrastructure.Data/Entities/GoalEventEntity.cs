using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>One entry of a goal's record (<see cref="Nocturne.Core.Models.Goals.GoalEvent"/>). Written once, never changed.</summary>
[Table("goal_events")]
public class GoalEventEntity : ITenantScoped, IIdentified
{
    public const string Set = "set";
    public const string Proposed = "proposed";
    public const string Agreed = "agreed";
    public const string Declined = "declined";
    public const string Reached = "reached";
    public const string Retired = "retired";
    public const string Replaced = "replaced";

    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("goal_id")]
    public Guid GoalId { get; set; }

    [Required]
    [MaxLength(16)]
    [Column("kind")]
    public string Kind { get; set; } = Set;

    /// <summary>Who made the change; null for the system.</summary>
    [Column("subject_id")]
    public Guid? SubjectId { get; set; }

    [Column("occurred_at")]
    public DateTime OccurredAt { get; set; }
}
