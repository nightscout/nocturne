using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// How a tenant's MyFitnessPal imports are matched against its treatments. One row per tenant; a
/// tenant without one uses the defaults.
/// </summary>
[Table("myfitnesspal_matching_settings")]
public class MyFitnessPalMatchingSettingsEntity : ITenantScoped, ISystemTimestamped, IAuditable
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("match_time_window_minutes")]
    public int MatchTimeWindowMinutes { get; set; }

    [Column("match_carb_tolerance_percent")]
    public int MatchCarbTolerancePercent { get; set; }

    [Column("match_carb_tolerance_grams")]
    public int MatchCarbToleranceGrams { get; set; }

    [Column("enable_match_notifications")]
    public bool EnableMatchNotifications { get; set; }

    [AuditIgnored]
    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }

    [AuditIgnored]
    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; }
}
