using Nocturne.Core.Models.V4;

namespace Nocturne.API.Models.Requests.V4;

/// <summary>
/// Request body for creating a new insulin bolus record via the V4 API.
/// </summary>
/// <seealso cref="Validators.V4.CreateBolusRequestValidator"/>
/// <seealso cref="Nocturne.API.Controllers.V4.Treatments.BolusController"/>
public class CreateBolusRequest : IBulkUpsertRequest, IRepeatableCreateRequest
{
    /// <summary>
    /// Optional id for the new record, chosen by the sender, so that a create whose answer was lost can be sent again.
    /// Not accepted with a sync identifier or in a bulk create.
    /// </summary>
    public Guid? RecordId { get; set; }

    /// <summary>
    /// Set when a create with this <see cref="RecordId"/> was sent before: the stored record takes the values of this
    /// request. Without it, a record that is already stored stays as it is.
    /// </summary>
    public bool IsRepeat { get; set; }

    /// <summary>
    /// When the bolus was delivered.
    /// </summary>
    public DateTimeOffset Timestamp { get; set; }

    /// <summary>
    /// UTC offset in minutes at the time of the event, for local-time display.
    /// </summary>
    public int? UtcOffset { get; set; }

    /// <summary>
    /// Identifier of the device that delivered the bolus (e.g. pump serial number).
    /// </summary>
    public string? Device { get; set; }

    /// <summary>
    /// Optional reference to the registered <see cref="PatientDevice"/> that delivered the bolus.
    /// Must resolve to one of the caller's registered devices. When omitted, the server attempts
    /// attribution from <see cref="Device"/> and <see cref="DataSource"/>; a create that updates a stored
    /// bolus keeps its link when the server finds no single device. Send the empty GUID
    /// (<c>00000000-0000-0000-0000-000000000000</c>) to state that the bolus came from no registered
    /// device: the link is cleared and server-side attribution is skipped for this request.
    /// </summary>
    public Guid? PatientDeviceId { get; set; }

    /// <summary>
    /// Name of the application that submitted this record.
    /// </summary>
    public string? App { get; set; }

    /// <summary>
    /// Upstream data source identifier; required when <see cref="SyncIdentifier"/> is supplied.
    /// </summary>
    public string? DataSource { get; set; }

    /// <summary>
    /// Total insulin amount in units.
    /// </summary>
    public required double Insulin { get; set; }

    /// <summary>
    /// Programmed insulin amount in units (may differ from delivered for interrupted boluses).
    /// </summary>
    public double? Programmed { get; set; }

    /// <summary>
    /// Actually delivered insulin amount in units.
    /// </summary>
    public double? Delivered { get; set; }

    /// <summary>
    /// Bolus delivery pattern (normal, square wave, dual wave, etc.).
    /// </summary>
    public BolusType? BolusType { get; set; }

    /// <summary>
    /// Whether this bolus was manually entered or originated from a pump/loop system. A request with
    /// <see cref="Automatic"/> set is stored as <see cref="BolusKind.Algorithm"/> whatever this says.
    /// </summary>
    /// <value>Defaults to <see cref="BolusKind.Manual"/>.</value>
    public BolusKind Kind { get; set; } = BolusKind.Manual;

    /// <summary>
    /// Whether this bolus was delivered automatically by an APS/loop system.
    /// </summary>
    public bool Automatic { get; set; }

    /// <summary>
    /// How long the extended part of a square or dual bolus took to give, in minutes.
    /// </summary>
    public double? Duration { get; set; }

    /// <summary>
    /// For a dual bolus, the units of <see cref="Insulin"/> given at once; the rest is given evenly over
    /// <see cref="Duration"/>. Null when it is not known.
    /// </summary>
    public double? ImmediateInsulin { get; set; }

    /// <summary>
    /// Upstream sync identifier for deduplication, paired with <see cref="DataSource"/>.
    /// </summary>
    public string? SyncIdentifier { get; set; }

    /// <summary>
    /// Type or brand of insulin used (e.g. "Humalog", "NovoRapid").
    /// </summary>
    public string? InsulinType { get; set; }

    /// <summary>
    /// Optional reference to a <see cref="PatientInsulin"/>. When provided, the server
    /// resolves it to a <see cref="TreatmentInsulinContext"/> snapshot and overwrites
    /// <see cref="InsulinType"/> with the insulin's name. A create that is sent again for a stored bolus keeps the
    /// stored snapshot when it names the same insulin, or one that is not found.
    /// </summary>
    public Guid? PatientInsulinId { get; set; }

    /// <summary>
    /// Insulin on board (unabsorbed) at the time of the bolus, in units.
    /// </summary>
    public double? Unabsorbed { get; set; }

    /// <summary>
    /// Links this bolus to the bolus calculation that recommended it.
    /// </summary>
    public Guid? BolusCalculationId { get; set; }

    /// <summary>
    /// Links this bolus to the APS decision snapshot that triggered it.
    /// </summary>
    public Guid? ApsSnapshotId { get; set; }

    /// <summary>
    /// Correlation identifier for grouping related events (e.g. a meal bolus and carb intake).
    /// </summary>
    public Guid? CorrelationId { get; set; }

    /// <summary>
    /// Where on the body the injection went in. Not for a bolus that a loop gave.
    /// It is stored as a site placement of its own, and no response of this endpoint has it. A create that finds the
    /// record already stored gives it the site only when it has none.
    /// </summary>
    public SiteRequest? Site { get; set; }
}
