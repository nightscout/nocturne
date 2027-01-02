using Nocturne.Core.Models.V4;

namespace Nocturne.API.Models.Requests.V4;

/// <summary>
/// Request body for updating an existing basal insulin injection record via the V4 API.
/// The injection is identified by the route-level ID parameter.
/// </summary>
/// <seealso cref="Nocturne.API.Controllers.V4.Treatments.BasalInjectionController"/>
public class UpdateBasalInjectionRequest : IV4RecordHeader, IStatesUnchanged
{
    /// <summary>
    /// When the basal insulin was injected. Cannot be more than 5 minutes in the future.
    /// </summary>
    public DateTimeOffset Timestamp { get; set; }

    /// <summary>
    /// UTC offset in minutes at the time of the event. It gives the local day of the injection, which is
    /// compared with the active dates of the insulin.
    /// </summary>
    public int? UtcOffset { get; set; }

    /// <summary>
    /// Identifier of the device used to record the injection.
    /// </summary>
    public string? Device { get; set; }

    /// <summary>
    /// Name of the application that submitted this record.
    /// </summary>
    public string? App { get; set; }

    /// <summary>
    /// Upstream data source identifier.
    /// </summary>
    public string? DataSource { get; set; }

    /// <summary>
    /// Optional reference to the <see cref="PatientInsulin"/> used for this injection. When
    /// supplied, the referenced insulin must exist, carry role <c>Basal</c> or <c>Both</c>, and be
    /// active at <see cref="Timestamp"/>; the server resolves it to a
    /// <see cref="TreatmentInsulinContext"/> snapshot at write time and rejects the request with
    /// <c>400 Bad Request</c> otherwise. When it is the id in the stored injection's
    /// <see cref="BasalInjection.InsulinContext"/>, or the empty GUID, the stored snapshot is
    /// kept instead, and the request is refused only when it moves the injection to a time at which that insulin was
    /// not active. When omitted, no
    /// insulin is resolved and the record's
    /// <see cref="BasalInjection.InsulinContext"/> is cleared to <c>null</c> — the shape uploader
    /// clients produce when they know nothing about the patient's insulin catalog.
    /// The start and end dates of the insulin are local calendar days, and both are included. The day of the injection
    /// is found with <see cref="UtcOffset"/>, else with the offset in <see cref="Timestamp"/> when it is not zero, else
    /// with the time zone of the person.
    /// </summary>
    public Guid? PatientInsulinId { get; set; }

    /// <summary>
    /// Insulin units injected. Must be greater than zero.
    /// </summary>
    public required double Units { get; set; }

    /// <summary>
    /// Optional free-text user note.
    /// </summary>
    public string? Notes { get; set; }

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
