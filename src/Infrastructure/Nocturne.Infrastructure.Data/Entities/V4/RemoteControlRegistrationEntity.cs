using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// A data source's <see cref="Core.Models.V4.RemoteControlRegistration"/>: one live row per tenant and
/// data source, replaced in place by each write.
/// </summary>
/// <remarks>
/// <see cref="WriterGrantId"/> follows the credential of the last write rather than the first, as on
/// <see cref="IWriterStamped"/> rows, because a write replaces the whole registration: the row is the last
/// writer's, and deleting that writer's data removes it.
/// </remarks>
[Table("remote_control_registrations")]
public class RemoteControlRegistrationEntity : ITenantScoped, IIdentified, IEntityTimestamped, IWriterStamped, IAuditable
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Required]
    [Column("data_source")]
    [MaxLength(RecordColumnLengths.Provenance)]
    public string DataSource { get; set; } = string.Empty;

    [Column("device")]
    [MaxLength(RecordColumnLengths.Provenance)]
    public string? Device { get; set; }

    [Column("app")]
    [MaxLength(RecordColumnLengths.Provenance)]
    public string? App { get; set; }

    /// <summary>Redacted from the mutation audit: it addresses the person's phone.</summary>
    [AuditRedacted]
    [Required]
    [Column("device_token")]
    [MaxLength(ColumnLengths.RemoteControlRegistration.DeviceToken)]
    public string DeviceToken { get; set; } = string.Empty;

    [Required]
    [Column("bundle_identifier")]
    [MaxLength(ColumnLengths.RemoteControlRegistration.BundleIdentifier)]
    public string BundleIdentifier { get; set; } = string.Empty;

    [Column("is_apns_production")]
    public bool IsAPNSProduction { get; set; }

    [Column("team_id")]
    [MaxLength(ColumnLengths.RemoteControlRegistration.TeamId)]
    public string? TeamId { get; set; }

    [Column("expiration_date")]
    public DateTime? ExpirationDate { get; set; }

    [Column("remote_commands")]
    public List<string>? RemoteCommands { get; set; }

    [Column("override_presets", TypeName = "jsonb")]
    public string? OverridePresets { get; set; }

    [Column("profile_edit_limits", TypeName = "jsonb")]
    public string? ProfileEditLimits { get; set; }

    [Column("scheduled_switches", TypeName = "jsonb")]
    public string? ScheduledSwitches { get; set; }

    [Column("scheduled_switches_fingerprint")]
    [MaxLength(ColumnLengths.RemoteControlRegistration.ScheduledSwitchesFingerprint)]
    public string? ScheduledSwitchesFingerprint { get; set; }

    [Column("profile_fingerprints", TypeName = "jsonb")]
    public string? ProfileFingerprints { get; set; }

    /// <summary>Redacted from the mutation audit for the reason <see cref="DeviceToken"/> is: it may hold a watch's token.</summary>
    [AuditRedacted]
    [Column("extra_fields", TypeName = "jsonb")]
    public string? ExtraFields { get; set; }

    [Column("writer_grant_id")]
    public Guid? WriterGrantId { get; set; }

    [Column("created_at")]
    public DateTime CreatedAt { get; set; }

    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }
}
