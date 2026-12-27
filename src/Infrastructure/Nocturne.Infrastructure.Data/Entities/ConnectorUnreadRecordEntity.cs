using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Models.Connectors;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A record a connector could not read and still has to (<see cref="StandingUnreadRecord"/>). It names the record and
/// holds none of its values. It goes with the configuration of its connector.
/// </summary>
[Table("connector_unread_records")]
public class ConnectorUnreadRecordEntity : ITenantScoped
{
    public const int NameLength = 200;

    [Key]
    [Column("id")]
    public Guid Id { get; set; } = Guid.CreateVersion7();

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("connector_configuration_id")]
    public Guid ConnectorConfigurationId { get; set; }

    public ConnectorConfigurationEntity? ConnectorConfiguration { get; set; }

    /// <summary><see cref="UnreadRecord.Key"/>.</summary>
    [Column("record_key")]
    [MaxLength(UnreadRecord.KeyMaxLength)]
    public string RecordKey { get; set; } = string.Empty;

    [Column("kind")]
    [MaxLength(20)]
    public UnreadRecordKind Kind { get; set; }

    [Column("recorded_at")]
    public DateTime? RecordedAt { get; set; }

    [Column("name")]
    [MaxLength(NameLength)]
    public string? Name { get; set; }

    [Column("keeps_earlier_version")]
    public bool KeepsEarlierVersion { get; set; }

    [Column("is_active")]
    public bool IsActive { get; set; }

    [Column("first_left_out_at")]
    public DateTime FirstLeftOutAt { get; set; }

    [Column("announced_at")]
    public DateTime? AnnouncedAt { get; set; }

    [Column("dismissed_at")]
    public DateTime? DismissedAt { get; set; }
}
