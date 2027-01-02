namespace Nocturne.API.Models.Requests.V4;

/// <summary>
/// Request body for updating an existing carbohydrate intake record via the V4 API.
/// The record is identified by the route-level ID parameter.
/// </summary>
/// <seealso cref="Validators.V4.UpdateCarbIntakeRequestValidator"/>
/// <seealso cref="Nocturne.API.Controllers.V4.Treatments.CarbIntakeController"/>
public class UpdateCarbIntakeRequest : IV4RecordHeader, IStatesUnchanged
{
    /// <summary>
    /// When the carbs were consumed.
    /// </summary>
    public DateTimeOffset Timestamp { get; set; }

    /// <summary>
    /// UTC offset in minutes at the time of the event, for local-time display.
    /// </summary>
    public int? UtcOffset { get; set; }

    /// <summary>
    /// Identifier of the device that recorded the intake.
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
    /// Amount of carbohydrates consumed in grams.
    /// </summary>
    public required double Carbs { get; set; }

    /// <summary>
    /// Minutes from bolus time to expected carb absorption start (pre-bolus offset).
    /// </summary>
    public double? CarbTime { get; set; }

    /// <summary>
    /// Expected carb absorption duration in minutes.
    /// </summary>
    public int? AbsorptionTime { get; set; }

    /// <summary>
    /// Fat consumed in grams, when the source reports macros.
    /// </summary>
    public double? FatGrams { get; set; }

    /// <summary>
    /// Protein consumed in grams, when the source reports macros.
    /// </summary>
    public double? ProteinGrams { get; set; }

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
