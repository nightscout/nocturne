using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A goal on a person's site (<see cref="Nocturne.Core.Models.Goals.Goal"/>). A setting that names a fact and a value,
/// not a time series, so it is hidden from shares and read in full by a history-clamped member, whose progress the API
/// withholds instead.
/// </summary>
[Table("goals")]
public class GoalEntity : ITenantScoped, IIdentified, ISoftDeletable, IEntityTimestamped, IWriterStamped, IAuditable
{
    public const string AtLeast = "at_least";
    public const string AtMost = "at_most";

    public const string Proposed = "proposed";
    public const string Active = "active";
    public const string Reached = "reached";
    public const string Retired = "retired";
    public const string Declined = "declined";

    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Required]
    [MaxLength(ColumnLengths.Goal.Dataset)]
    [Column("dataset")]
    public string Dataset { get; set; } = string.Empty;

    [Required]
    [MaxLength(ColumnLengths.Goal.Field)]
    [Column("field")]
    public string Field { get; set; } = string.Empty;

    [Column("days")]
    public int Days { get; set; }

    /// <summary><see cref="AtLeast"/> or <see cref="AtMost"/>.</summary>
    [Required]
    [MaxLength(16)]
    [Column("comparison")]
    public string Comparison { get; set; } = AtLeast;

    /// <summary>In the fact's own unit; a glucose value is in mg/dL.</summary>
    [Column("value")]
    public double Value { get; set; }

    [Column("due_on")]
    public DateOnly? DueOn { get; set; }

    [Required]
    [MaxLength(16)]
    [Column("state")]
    public string State { get; set; } = Proposed;

    [Column("previous_goal_id")]
    public Guid? PreviousGoalId { get; set; }

    [Column("proposed_by")]
    public Guid? ProposedBy { get; set; }

    [Column("agreed_by")]
    public Guid? AgreedBy { get; set; }

    [Column("agreed_at")]
    public DateTime? AgreedAt { get; set; }

    [Column("ended_at")]
    public DateTime? EndedAt { get; set; }

    [Column("writer_grant_id")]
    public Guid? WriterGrantId { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }

    [Column("deleted_at")]
    public DateTime? DeletedAt { get; set; }

    public List<GoalEventEntity> Events { get; set; } = [];
}
