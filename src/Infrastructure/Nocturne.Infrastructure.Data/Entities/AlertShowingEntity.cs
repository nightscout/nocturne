using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Nocturne.Core.Models.ClientDevices;

namespace Nocturne.Infrastructure.Data.Entities;

/// <summary>
/// A record that an alert screen (<see cref="DeviceKinds.IsAlertScreen"/>) drew an alarm: one per screen
/// per excursion, reported by the screen after drawing it. It does not say that anyone saw it, unless
/// someone hid it there (<see cref="SeenAt"/>).
/// </summary>
/// <remarks>Not <see cref="IAuditable"/>: the row is itself the record.</remarks>
[Table("alert_showings")]
public class AlertShowingEntity : ITenantScoped
{
    [Key]
    public Guid Id { get; set; }

    [Column("tenant_id")]
    public Guid TenantId { get; set; }

    [Column("alert_excursion_id")]
    public Guid AlertExcursionId { get; set; }

    /// <summary>The device that showed it. Not a foreign key: the record outlives the device's removal.</summary>
    [Column("client_device_id")]
    public Guid ClientDeviceId { get; set; }

    /// <summary>The device's label as it was when it showed the alarm.</summary>
    [Column("device_label")]
    [MaxLength(255)]
    public string? DeviceLabel { get; set; }

    [Column("shown_at")]
    public DateTime ShownAt { get; set; }

    /// <summary>Whether the screen played a sound for the alarm at any time while it showed it.</summary>
    [Column("sound_played")]
    public bool SoundPlayed { get; set; }

    /// <summary>
    /// When someone hid the alarm on the screen; null when nobody did. Kept here and not as an
    /// <see cref="AlertExcursionReceiptEntity"/>, whose kinds an older version of Nocturne has to know.
    /// </summary>
    [Column("seen_at")]
    public DateTime? SeenAt { get; set; }

    public AlertExcursionEntity? AlertExcursion { get; set; }
}
