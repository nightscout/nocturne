using Nocturne.Core.Models.V4;

namespace Nocturne.API.Models.Requests.V4;

/// <summary>
/// Request body for updating an existing insulin bolus record via the V4 API.
/// The bolus is identified by the route-level ID parameter.
/// </summary>
/// <seealso cref="Validators.V4.UpdateBolusRequestValidator"/>
/// <seealso cref="Nocturne.API.Controllers.V4.Treatments.BolusController"/>
public class UpdateBolusRequest : IV4RecordHeader, IStatesUnchanged
{
    /// <summary>
    /// When the bolus was delivered.
    /// </summary>
    public DateTimeOffset Timestamp { get; set; }

    /// <summary>
    /// UTC offset in minutes at the time of the event, for local-time display.
    /// </summary>
    public int? UtcOffset { get; set; }

    /// <summary>
    /// Identifier of the device that delivered the bolus.
    /// </summary>
    public string? Device { get; set; }

    /// <summary>
    /// Optional reference to the registered <see cref="PatientDevice"/> that delivered the bolus.
    /// Must resolve to one of the caller's registered devices. When omitted, the existing link is
    /// preserved. Send the empty GUID (<c>00000000-0000-0000-0000-000000000000</c>) to state that the
    /// bolus came from no registered device: the link is cleared and server-side attribution is
    /// skipped for this request.
    /// </summary>
    public Guid? PatientDeviceId { get; set; }

    /// <summary>
    /// Name of the application that submitted this record.
    /// </summary>
    public string? App { get; set; }

    /// <summary>
    /// Upstream data source identifier.
    /// </summary>
    public string? DataSource { get; set; }

    /// <summary>
    /// Total insulin amount in units.
    /// </summary>
    public required double Insulin { get; set; }

    /// <summary>
    /// Programmed insulin amount in units.
    /// </summary>
    public double? Programmed { get; set; }

    /// <summary>
    /// Actually delivered insulin amount in units.
    /// </summary>
    public double? Delivered { get; set; }

    /// <summary>
    /// Whether this bolus was delivered automatically by an APS/loop system. <c>true</c> or <c>false</c> also sets
    /// <see cref="Bolus.Kind"/>. When omitted, the stored bolus stays as it is.
    /// </summary>
    public bool? Automatic { get; set; }

    /// <summary>
    /// How long the extended part of a square or dual bolus took to give, in minutes.
    /// </summary>
    public double? Duration { get; set; }

    /// <summary>
    /// For a stored dual bolus, the units of <see cref="Insulin"/> given at once; the rest is given evenly over
    /// <see cref="Duration"/>. When omitted, the stored value is kept. Not read for any other bolus.
    /// </summary>
    public double? ImmediateInsulin { get; set; }

    /// <summary>
    /// Type or brand of insulin used (e.g. "Humalog", "NovoRapid").
    /// </summary>
    public string? InsulinType { get; set; }

    /// <summary>
    /// Optional reference to a <see cref="PatientInsulin"/>. When provided, the server
    /// resolves it to a <see cref="TreatmentInsulinContext"/> snapshot and overwrites
    /// <see cref="InsulinType"/> with the insulin's name. When it is the id in the stored bolus's
    /// <see cref="Bolus.InsulinContext"/>, or the id of no insulin, the stored snapshot and the name of its insulin
    /// are kept, and <see cref="InsulinType"/> is read only when it is that name in another
    /// spelling, or neither the bolus nor the snapshot names one.
    /// When omitted, the snapshot is cleared.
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
    /// Correlation identifier for grouping related events.
    /// </summary>
    public Guid? CorrelationId { get; set; }

    /// <summary>
    /// The names of the fields you did not change, such as <c>insulin</c>. Each keeps what is stored now, so that a
    /// correction stored after you read the record stays. Send a value for every field all the same. When omitted, the
    /// request replaces the whole record.
    /// </summary>
    public IReadOnlyList<string>? Unchanged { get; set; }
}
