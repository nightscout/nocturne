using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// The temporary targets and overrides a tenant marked as exercise for Loop Analysis, and the
/// overrides it opted out of the exercise keyword rule. One row per
/// tenant, written the first time it saves a choice: a tenant without one has never chosen, and
/// counts the Exercise spans and the overrides named like exercise.
/// </summary>
[Table("exercise_adjustment_settings")]
public class ExerciseAdjustmentSettingsEntity : ITenantScoped, ISystemTimestamped, IAuditable
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>
    /// The marked <see cref="Nocturne.Core.Models.LoopAnalysis.AdjustmentIdentity"/> list. Redacted from the
    /// mutation audit: preset names are treatment data a reader of the audit log may not otherwise read.
    /// </summary>
    [AuditRedacted]
    [Column("marked", TypeName = "jsonb")]
    public string Marked { get; set; } = "[]";

    /// <summary>
    /// The <see cref="Nocturne.Core.Models.LoopAnalysis.AdjustmentIdentity"/> list of overrides the tenant
    /// opted out of exercise. Redacted from the mutation audit for the reason <see cref="Marked"/> is.
    /// </summary>
    [AuditRedacted]
    [Column("not_exercise", TypeName = "jsonb")]
    public string NotExercise { get; set; } = "[]";

    [AuditIgnored]
    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }

    [AuditIgnored]
    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; }
}
