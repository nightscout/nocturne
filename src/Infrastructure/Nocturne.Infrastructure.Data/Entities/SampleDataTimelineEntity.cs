using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// The simulation a tenant's sample data came from and how far it is written. One row per seeded
/// tenant.
/// </summary>
[Table("sample_data_timelines")]
public class SampleDataTimelineEntity : ITenantScoped, ISystemTimestamped
{
    [Key]
    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    /// <summary>The local date of the seed's first step.</summary>
    [Column("first_day", TypeName = "date")]
    public DateTime FirstDay { get; set; }

    [Column("seed_end")]
    public DateTime SeedEnd { get; set; }

    [Column("written_through")]
    public DateTime WrittenThrough { get; set; }

    [Required]
    [MaxLength(100)]
    [Column("zone_id")]
    public string ZoneId { get; set; } = string.Empty;

    [Required]
    [MaxLength(100)]
    [Column("data_source")]
    public string DataSource { get; set; } = string.Empty;

    [MaxLength(100)]
    [Column("archetype_key")]
    public string? ArchetypeKey { get; set; }

    [Column("sys_created_at")]
    public DateTime SysCreatedAt { get; set; }

    [Column("sys_updated_at")]
    public DateTime SysUpdatedAt { get; set; }
}
