using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

using Nocturne.Core.Constants;

namespace Nocturne.Infrastructure.Data.Entities.V4;

/// <summary>
/// PostgreSQL entity for <see cref="Core.Models.V4.SitePlacement"/>. Its
/// <see cref="V4TimeSeriesEntityBase.Timestamp"/> is when it was placed, stored as <c>placed_at</c>.
/// </summary>
[Table("site_placements")]
public class SitePlacementEntity : V4TimeSeriesEntityBase
{
    [Column("kind")]
    [MaxLength(ColumnLengths.SitePlacement.Kind)]
    public string Kind { get; set; } = null!;

    [Column("removed_at")]
    public DateTime? RemovedAt { get; set; }

    [Column("body_site")]
    [MaxLength(ColumnLengths.SitePlacement.BodySite)]
    public string BodySite { get; set; } = null!;

    [Column("raw_body_site")]
    [MaxLength(ColumnLengths.SitePlacement.RawText)]
    [FitToColumn]
    public string? RawBodySite { get; set; }

    [Column("orientation")]
    [MaxLength(ColumnLengths.SitePlacement.Orientation)]
    public string? Orientation { get; set; }

    [Column("raw_orientation")]
    [MaxLength(ColumnLengths.SitePlacement.RawText)]
    [FitToColumn]
    public string? RawOrientation { get; set; }

    [Column("device_event_id")]
    public Guid? DeviceEventId { get; set; }

    /// <summary>
    /// Whether <see cref="DeviceEventId"/> is a change that took over a placement recorded with no event. A person's
    /// own record then outlives that change, and an earlier one that is imported later takes it instead.
    /// </summary>
    [Column("taken_over")]
    public bool TakenOver { get; set; }

    [Column("bolus_id")]
    public Guid? BolusId { get; set; }

    [Column("basal_injection_id")]
    public Guid? BasalInjectionId { get; set; }

    [Column("tracker_instance_id")]
    public Guid? TrackerInstanceId { get; set; }

    [Column("patient_device_id")]
    public Guid? PatientDeviceId { get; set; }

    [Column("placed_at_set_by_user")]
    public bool PlacedAtSetByUser { get; set; }

    [Column("removed_at_set_by_user")]
    public bool RemovedAtSetByUser { get; set; }

    [Column("edited_by_user")]
    public bool EditedByUser { get; set; }

    [Column("notes")]
    [MaxLength(ColumnLengths.SitePlacement.Notes)]
    public string? Notes { get; set; }

    [Column("closed_by_device_event_id")]
    public Guid? ClosedByDeviceEventId { get; set; }
}
