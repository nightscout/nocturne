using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A tenant's <see cref="Nocturne.Core.Models.V4.SiteRotationSettings"/>. One row per tenant, written the first time
/// it saves them.
/// </summary>
[Table("site_rotation_settings")]
public class SiteRotationSettingsEntity : ITenantScoped, ISystemTimestamped, IAuditable
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("infusion_site_enabled")]
    public bool InfusionSiteEnabled { get; set; }

    [Column("infusion_site_rest_days")]
    public int InfusionSiteRestDays { get; set; }

    [Column("sensor_enabled")]
    public bool SensorEnabled { get; set; }

    [Column("sensor_rest_days")]
    public int SensorRestDays { get; set; }

    [Column("injection_enabled")]
    public bool InjectionEnabled { get; set; }

    [Column("injection_rest_days")]
    public int InjectionRestDays { get; set; }

    [AuditIgnored]
    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }

    [AuditIgnored]
    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; }
}
